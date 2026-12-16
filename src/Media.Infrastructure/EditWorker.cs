using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Media.Application;
using Media.Domain;

namespace Media.Infrastructure;

public sealed class EditWorker(IServiceScopeFactory scopes, IObjectStorage storage, IOptions<EditOptions> options, IOptions<ProcessingOptions> processing, ILogger<EditWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
                foreach (var job in await ClaimAsync(db, stoppingToken)) await RenderAsync(db, job, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogError(ex, "Edit worker loop failed"); }
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
        }
    }

    private static async Task<List<EditJob>> ClaimAsync(MediaDb db, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var jobs = await db.EditJobs.FromSqlInterpolated($"SELECT * FROM \"EditJobs\" WHERE (\"Status\" = {(int)EditJobStatus.Pending} OR (\"Status\" = {(int)EditJobStatus.Running} AND \"LockedUntil\" < {now})) AND \"ResultMediaId\" IS NULL ORDER BY \"CreatedAt\" LIMIT 2 FOR UPDATE SKIP LOCKED").Include(x => x.SourceMedia).ToListAsync(ct);
        foreach (var job in jobs)
        {
            job.Status = EditJobStatus.Running;
            job.StartedAt ??= now;
            job.LockedUntil = now.AddMinutes(10);
            job.ProgressPercent = 5;
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return jobs;
    }

    private async Task RenderAsync(MediaDb db, EditJob job, CancellationToken ct)
    {
        if (job.Status == EditJobStatus.Cancelled)
        {
            if (job.QuotaReserved) { await ReleaseQuotaAsync(db, job, ct); await db.SaveChangesAsync(ct); }
            return;
        }

        var source = job.SourceMedia!;
        var dir = Path.Combine(Path.GetTempPath(), "mabiz-edit", job.Id.ToString("N"));
        Directory.CreateDirectory(dir);
        var input = Path.Combine(dir, "input.mp4");
        var output = Path.Combine(dir, "output.mp4");
        try
        {
            await using (var read = await storage.OpenReadAsync(source.OriginalStorageKey, ct))
            await using (var write = File.Create(input)) await read.CopyToAsync(write, ct);

            using var document = JsonDocument.Parse(job.EditJson);
            var root = document.RootElement;
            var args = new List<string> { "-y" };
            var trimStart = 0d;
            var duration = source.DurationSeconds ?? 0d;
            if (root.TryGetProperty("trim", out var trim))
            {
                trimStart = Number(trim, "startSeconds", 0);
                duration = Number(trim, "durationSeconds", duration);
            }
            if (trimStart < 0 || duration <= 0 || trimStart + duration > (source.DurationSeconds ?? double.MaxValue) + .01) throw new MediaValidationException("invalid_trim");
            duration = job.Preview ? Math.Min(duration, 10) : duration;
            args.AddRange(["-ss", F(trimStart), "-t", F(duration), "-i", input]);

            var videoFilters = new List<string>();
            AddCrop(root, videoFilters);
            AddFlip(root, videoFilters);
            AddRotation(root, videoFilters);
            AddAdjust(root, videoFilters);
            AddFade(root, videoFilters);
            AddSpeed(root, videoFilters);
            if (job.Preview) videoFilters.Add("scale=-2:360");
            AddTextOverlays(root, videoFilters, dir);

            var imageInputs = await PrepareImageInputsAsync(db, root, job, dir, args, duration, ct);
            var audioInputs = await PrepareAudioInputsAsync(db, root, job, dir, args, imageInputs.Count, ct);
            var graph = BuildFilterGraph(root, videoFilters, imageInputs, audioInputs, duration, job.Preview, options.Value.DuckMusicUnderVoiceover, source.HasAudio || audioInputs.Count > 0);
            args.AddRange(["-filter_complex", graph]);
            args.AddRange(["-map", "[vout]"]);
            if (!job.Preview && (source.HasAudio || audioInputs.Count > 0) && HasAudioOutput(root)) args.AddRange(["-map", "[aout]"]);
            else if (!job.Preview && KeepOriginal(root) && audioInputs.Count == 0) args.AddRange(["-map", "0:a?"]);
            else args.Add("-an");
            args.AddRange(["-c:v", "libx264", "-preset", "veryfast"]);
            if (!job.Preview && HasAudioOutput(root)) args.AddRange(["-c:a", "aac"]);
            args.AddRange(["-movflags", "+faststart", output]);
            await RunAsync(processing.Value.FfmpegPath, args, dir, ct);

            if (await db.EditJobs.AsNoTracking().AnyAsync(x => x.Id == job.Id && x.Status == EditJobStatus.Cancelled, ct))
            {
                if (job.QuotaReserved) { await ReleaseQuotaAsync(db, job, ct); await db.SaveChangesAsync(ct); }
                return;
            }

            var result = new MediaAsset
            {
                OriginalFileName = source.OriginalFileName,
                DetectedMimeType = "video/mp4",
                Extension = ".mp4",
                FileSize = new FileInfo(output).Length,
                MediaType = MediaType.Video,
                OwnerId = job.OwnerId,
                TenantId = job.TenantId,
                StorageProvider = storage.ProviderName,
                OriginalStorageKey = $"originals/{Guid.NewGuid():N}.mp4",
                ProcessingStatus = ProcessingStatus.Pending,
                ModerationState = source.ModerationState,
                DerivedFromMediaId = source.Id,
                ExpiresAt = job.Preview ? DateTimeOffset.UtcNow.AddHours(options.Value.PreviewRetentionHours) : null
            };
            await using (var rendered = File.OpenRead(output)) await storage.PutAsync(result.OriginalStorageKey, rendered, "video/mp4", ct);
            db.MediaAssets.Add(result);
            db.MediaProcessingJobs.Add(new MediaProcessingJob { MediaAsset = result });
            job.ResultMedia = result;
            job.Status = EditJobStatus.Completed;
            job.ProgressPercent = 100;
            job.CompletedAt = DateTimeOffset.UtcNow;
            job.LockedUntil = null;
            db.OutboxEvents.Add(new OutboxEvent { EventType = "edit-completed", TenantId = job.TenantId, PayloadJson = $"{{\"id\":\"{job.Id}\",\"mediaId\":\"{result.Id}\"}}" });
            db.MediaAuditLogs.Add(new MediaAuditLog { TenantId = job.TenantId, OwnerId = job.OwnerId, Action = "edit_completed", MediaAssetId = result.Id, DetailsJson = job.EditJson });
            await db.SaveChangesAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            job.Status = EditJobStatus.Failed;
            job.ErrorCode = ex is MediaValidationException m ? m.Code : "render_failed";
            job.LockedUntil = null;
            job.CompletedAt = DateTimeOffset.UtcNow;
            if (job.QuotaReserved) await ReleaseQuotaAsync(db, job, ct);
            var payload = $"{{\"id\":\"{job.Id}\",\"errorCode\":\"{job.ErrorCode}\"}}";
            if (!await db.OutboxEvents.AnyAsync(x => x.EventType == "edit-failed" && x.PayloadJson == payload, ct)) db.OutboxEvents.Add(new OutboxEvent { EventType = "edit-failed", TenantId = job.TenantId, PayloadJson = payload });
            await db.SaveChangesAsync(ct);
            log.LogWarning(ex, "Edit job {Id} failed", job.Id);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    private async Task<List<ImageInput>> PrepareImageInputsAsync(MediaDb db, JsonElement root, EditJob job, string dir, List<string> args, double duration, CancellationToken ct)
    {
        var result = new List<ImageInput>();
        if (!root.TryGetProperty("overlays", out var overlays) || overlays.ValueKind != JsonValueKind.Array) return result;
        foreach (var overlay in overlays.EnumerateArray())
        {
            if (!overlay.TryGetProperty("type", out var type) || !string.Equals(type.GetString(), "image", StringComparison.OrdinalIgnoreCase)) continue;
            var id = overlay.GetProperty("mediaId").GetGuid();
            var asset = await db.MediaAssets.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.TenantId == job.TenantId && !x.IsDeleted && (x.ExpiresAt == null || x.ExpiresAt > DateTimeOffset.UtcNow) && x.MediaType == MediaType.Image && x.ProcessingStatus == ProcessingStatus.Completed && x.ModerationState == ModerationState.Approved, ct) ?? throw new MediaValidationException("referenced_media_not_allowed");
            var path = Path.Combine(dir, $"sticker-{result.Count}.img");
            await using var read = await storage.OpenReadAsync(asset.OriginalStorageKey, ct);
            await using var write = File.Create(path);
            await read.CopyToAsync(write, ct);
            args.AddRange(["-loop", "1", "-t", F(duration), "-i", path]);
            result.Add(new ImageInput(result.Count + 1, Number(overlay, "x", 0), Number(overlay, "y", 0), Number(overlay, "scale", .2), Number(overlay, "rotation", 0), Number(overlay, "startMs", 0) / 1000, Number(overlay, "endMs", double.MaxValue) / 1000));
        }
        return result;
    }

    private async Task<List<AudioInput>> PrepareAudioInputsAsync(MediaDb db, JsonElement root, EditJob job, string dir, List<string> args, int imageCount, CancellationToken ct)
    {
        var result = new List<AudioInput>();
        if (!root.TryGetProperty("audio", out var audio) || audio.ValueKind != JsonValueKind.Object || !audio.TryGetProperty("tracks", out var tracks) || tracks.ValueKind != JsonValueKind.Array) return result;
        foreach (var track in tracks.EnumerateArray())
        {
            var id = track.GetProperty("mediaId").GetGuid();
            var asset = await db.MediaAssets.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.TenantId == job.TenantId && !x.IsDeleted && (x.ExpiresAt == null || x.ExpiresAt > DateTimeOffset.UtcNow) && x.MediaType == MediaType.Audio && x.ProcessingStatus == ProcessingStatus.Completed && x.ModerationState == ModerationState.Approved, ct) ?? throw new MediaValidationException("referenced_media_not_allowed");
            var path = Path.Combine(dir, $"audio-{result.Count}.track");
            await using var read = await storage.OpenReadAsync(asset.OriginalStorageKey, ct);
            await using var write = File.Create(path);
            await read.CopyToAsync(write, ct);
            args.AddRange(["-i", path]);
            result.Add(new AudioInput(imageCount + result.Count + 1, string.Equals(track.GetProperty("role").GetString(), "voiceover", StringComparison.OrdinalIgnoreCase), Number(track, "startOffsetMs", 0), Number(track, "trimStartMs", 0), Number(track, "trimEndMs", double.MaxValue), Number(track, "volume", 1), Number(track, "fadeInMs", 0), Number(track, "fadeOutMs", 0)));
        }
        return result;
    }

    private static string BuildFilterGraph(JsonElement root, List<string> videoFilters, List<ImageInput> images, List<AudioInput> audios, double duration, bool preview, bool duck, bool includeAudio)
    {
        var video = videoFilters.Count == 0 ? "null" : string.Join(',', videoFilters);
        var graph = $"[0:v]{video}[vbase]";
        var current = "vbase";
        for (var i = 0; i < images.Count; i++)
        {
            var item = images[i];
            var sticker = $"sticker{i}";
            var stickerScaled = $"sticker{i}s";
            var stickerReference = $"sticker{i}ref";
            var next = $"video{i}";
            graph += $";[{item.InputIndex}:v]format=rgba,rotate={F(item.Rotation * Math.PI / 180)}:c=none:ow=rotw(iw):oh=roth(ih)[{sticker}];[{sticker}][{current}]scale2ref=w=main_w*{F(item.Scale)}:h=-1[{stickerScaled}][{stickerReference}];[{stickerReference}][{stickerScaled}]overlay=x=main_w*{F(item.X)}:y=main_h*{F(item.Y)}:enable='between(t,{F(item.StartSeconds)},{F(item.EndSeconds)})'[{next}]";
            current = next;
        }
        graph += $";[{current}]null[vout]";
        if (!preview && HasAudioOutput(root) && includeAudio) graph += BuildAudioGraph(root, audios, duration, duck);
        return graph;
    }

    private static string BuildAudioGraph(JsonElement root, List<AudioInput> tracks, double duration, bool duck)
    {
        var labels = new List<(string Label, bool Voice)>();
        var graph = new List<string>();
        var audio = root.TryGetProperty("audio", out var value) && value.ValueKind == JsonValueKind.Object ? value : default;
        var keepOriginal = audio.ValueKind == JsonValueKind.Object && (!audio.TryGetProperty("keepOriginal", out var keep) || keep.GetBoolean());
        if (keepOriginal)
        {
            var volume = audio.TryGetProperty("originalVolume", out var originalVolume) ? originalVolume.GetDouble() : 1;
            labels.Add(("original", false));
            tracks.Insert(0, new AudioInput(0, false, 0, 0, double.MaxValue, volume, 0, 0));
        }
        for (var i = 0; i < tracks.Count; i++)
        {
            var item = tracks[i];
            var label = $"track{i}";
            var end = double.IsPositiveInfinity(item.TrimEndMs) || item.TrimEndMs > 2147480000 ? null : F(item.TrimEndMs / 1000);
            var source = item.InputIndex == 0 ? "0:a" : $"{item.InputIndex}:a";
            var delay = Math.Max(0, item.StartOffsetMs);
            var trim = end is null ? $"atrim=start={F(item.TrimStartMs / 1000)}" : $"atrim=start={F(item.TrimStartMs / 1000)}:end={end}";
            var filter = $"[{source}]{trim},asetpts=PTS-STARTPTS,adelay={F(delay)}|{F(delay)},volume={F(item.Volume)}";
            if (item.FadeInMs > 0) filter += $",afade=t=in:st=0:d={F(item.FadeInMs / 1000)}";
            if (item.FadeOutMs > 0 && !double.IsPositiveInfinity(item.TrimEndMs)) filter += $",afade=t=out:st={F(Math.Max(0, item.TrimEndMs - item.FadeOutMs) / 1000)}:d={F(item.FadeOutMs / 1000)}";
            filter += $",atrim=duration={F(duration)}[{label}]";
            labels.Add((label, item.Voice));
            tracks[i] = item;
            graph.Add(filter);
        }
        var music = labels.Where(x => !x.Voice).Select(x => $"[{x.Label}]").ToArray();
        var voice = labels.Where(x => x.Voice).Select(x => $"[{x.Label}]").ToArray();
        var musicLabel = Mix(graph, music, "music");
        var voiceLabel = Mix(graph, voice, "voice");
        if (musicLabel is not null && voiceLabel is not null && duck)
        {
            graph.Add($"[{voiceLabel}]asplit=2[{voiceLabel}duck][{voiceLabel}mix]");
            graph.Add($"[{musicLabel}][{voiceLabel}duck]sidechaincompress=threshold=0.02:ratio=8:attack=20:release=250[{musicLabel}duck]");
            graph.Add($"[{musicLabel}duck][{voiceLabel}mix]amix=inputs=2:duration=longest:dropout_transition=0,loudnorm=I=-14:LRA=7:TP=-2[aout]");
        }
        else
        {
            var all = new[] { musicLabel, voiceLabel }.Where(x => x is not null).Select(x => $"[{x}]").ToArray();
            graph.Add($"{string.Concat(all)}amix=inputs={all.Length}:duration=longest:dropout_transition=0,loudnorm=I=-14:LRA=7:TP=-2[aout]");
        }
        return ";" + string.Join(';', graph);
    }

    private static string? Mix(List<string> graph, string[] inputs, string name)
    {
        if (inputs.Length == 0) return null;
        var label = name + "mix";
        graph.Add(inputs.Length == 1 ? $"{inputs[0]}anull[{label}]" : $"{string.Concat(inputs)}amix=inputs={inputs.Length}:duration=longest:dropout_transition=0[{label}]");
        return label;
    }

    private static bool HasAudioOutput(JsonElement root)
    {
        if (!root.TryGetProperty("audio", out var audio) || audio.ValueKind != JsonValueKind.Object) return true;
        var keep = !audio.TryGetProperty("keepOriginal", out var value) || value.GetBoolean();
        return keep || (audio.TryGetProperty("tracks", out var tracks) && tracks.ValueKind == JsonValueKind.Array && tracks.GetArrayLength() > 0);
    }

    private static bool KeepOriginal(JsonElement root) => !root.TryGetProperty("audio", out var audio) || audio.ValueKind != JsonValueKind.Object || !audio.TryGetProperty("keepOriginal", out var keep) || keep.GetBoolean();
    private static async Task ReleaseQuotaAsync(MediaDb db, EditJob job, CancellationToken ct) { var quota = await db.StoreQuotas.SingleOrDefaultAsync(x => x.TenantId == job.TenantId, ct); if (quota is not null) { quota.UsedBytes = Math.Max(0, quota.UsedBytes - job.ReservedBytes); quota.UsedFiles = Math.Max(0, quota.UsedFiles - 1); quota.UpdatedAt = DateTimeOffset.UtcNow; } job.QuotaReserved = false; }
    private static double Number(JsonElement e, string name, double fallback) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : fallback;
    private static string F(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);
    private static void AddCrop(JsonElement r, List<string> f) { if (!r.TryGetProperty("crop", out var c)) return; if (c.TryGetProperty("width", out var w)) f.Add($"crop=iw*{F(w.GetDouble())}:ih*{F(c.GetProperty("height").GetDouble())}:iw*{F(c.GetProperty("x").GetDouble())}:ih*{F(c.GetProperty("y").GetDouble())}"); else if (c.TryGetProperty("aspect", out var a)) { var ratio = a.GetString() switch { "16:9" => "16/9", "9:16" => "9/16", "1:1" => "1", _ => throw new MediaValidationException("invalid_crop") }; f.Add($"crop='if(gt(iw/ih,{ratio}),ih*{ratio},iw)':'if(gt(iw/ih,{ratio}),ih,iw/{ratio})':(iw-out_w)/2:(ih-out_h)/2"); } }
    private static void AddFlip(JsonElement r, List<string> f) { if (r.TryGetProperty("flip", out var x) && x.ValueKind == JsonValueKind.String) f.Add(x.GetString() switch { "horizontal" => "hflip", "vertical" => "vflip", _ => throw new MediaValidationException("invalid_flip") }); }
    private static void AddRotation(JsonElement r, List<string> f) { if (r.TryGetProperty("rotate", out var x) && x.ValueKind == JsonValueKind.Number) f.Add(x.GetInt32() switch { 90 => "transpose=1", 180 => "hflip,vflip", 270 => "transpose=2", _ => throw new MediaValidationException("invalid_rotate") }); }
    private static void AddAdjust(JsonElement r, List<string> f) { if (!r.TryGetProperty("adjust", out var x)) return; var b = Number(x, "brightness", 0); var c = Number(x, "contrast", 1); var s = Number(x, "saturation", 1); if (b < -1 || b > 1 || c < 0 || c > 4 || s < 0 || s > 4) throw new MediaValidationException("invalid_adjust"); if (b != 0 || c != 1 || s != 1) f.Add($"eq=brightness={F(b)}:contrast={F(c)}:saturation={F(s)}"); }
    private static void AddFade(JsonElement r, List<string> f) { if (!r.TryGetProperty("fade", out var x)) return; var start = Number(x, "startSeconds", 0); var duration = Number(x, "durationSeconds", 0); if (start < 0 || duration <= 0) throw new MediaValidationException("invalid_fade"); f.Add($"fade=t=in:st={F(start)}:d={F(duration)}"); }
    private static void AddSpeed(JsonElement r, List<string> f) { if (!r.TryGetProperty("speed", out var x)) return; var speed = x.ValueKind == JsonValueKind.Number ? x.GetDouble() : 1; if (speed < .25 || speed > 4) throw new MediaValidationException("invalid_speed"); if (speed != 1) f.Add($"setpts={F(1 / speed)}*PTS"); }
    private static void AddTextOverlays(JsonElement r, List<string> f, string dir) { if (!r.TryGetProperty("overlays", out var x) || x.ValueKind != JsonValueKind.Array) return; var i = 0; foreach (var o in x.EnumerateArray()) if (o.TryGetProperty("type", out var type) && type.GetString() == "text" && o.TryGetProperty("text", out var text)) { var path = Path.Combine(dir, $"overlay-{i++}.txt"); File.WriteAllText(path, text.GetString() ?? "", new System.Text.UTF8Encoding(false)); f.Add($"drawtext=fontfile=/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf:textfile={path}:x={F(Number(o, "x", 0))}*w:y={F(Number(o, "y", 0))}*h:fontsize=36:fontcolor=white"); } }
    private async Task RunAsync(string executable, IReadOnlyList<string> args, string cwd, CancellationToken ct) { using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, options.Value.TimeoutSeconds))); using var p = new Process { StartInfo = new ProcessStartInfo { FileName = executable, WorkingDirectory = cwd, RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true } }; foreach (var arg in args) p.StartInfo.ArgumentList.Add(arg); if (!p.Start()) throw new InvalidOperationException("ffmpeg_start_failed"); var stderrTask = p.StandardError.ReadToEndAsync(); var stdoutTask = p.StandardOutput.ReadToEndAsync(); try { await p.WaitForExitAsync(timeout.Token); } catch (OperationCanceledException) when (!ct.IsCancellationRequested) { try { p.Kill(true); } catch { } throw new MediaValidationException("timeout"); } var stderr = await stderrTask; await stdoutTask; if (p.ExitCode != 0) throw new InvalidOperationException($"ffmpeg_failed: {stderr.Trim()}"); }
    private sealed record ImageInput(int InputIndex, double X, double Y, double Scale, double Rotation, double StartSeconds, double EndSeconds);
    private sealed record AudioInput(int InputIndex, bool Voice, double StartOffsetMs, double TrimStartMs, double TrimEndMs, double Volume, double FadeInMs, double FadeOutMs);
}
