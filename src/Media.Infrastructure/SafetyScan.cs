using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Media.Application;
using Media.Domain;

namespace Media.Infrastructure;

public sealed class FfmpegConcurrencyGate(IOptions<ProcessingOptions> options)
{
    public SemaphoreSlim Semaphore { get; } = new(Math.Max(1, options.Value.MaxConcurrentFfmpegProcesses));
}

public sealed record SampledFrame(string Label, byte[] Content, string ContentType);

public sealed class VideoFrameSampler(IOptions<ProcessingOptions> processing, IOptions<ModerationOptions> moderation, FfmpegConcurrencyGate gate)
{
    public async Task<IReadOnlyList<SampledFrame>> SampleAsync(Stream source, string extension, CancellationToken ct)
    {
        var options = moderation.Value;
        var interval = Math.Max(1, options.VideoFrameIntervalSeconds);
        var maximum = Math.Clamp(options.VideoMaxSampledFrames, 0, 60);
        if (maximum == 0) return [];
        var directory = Path.Combine(Path.GetTempPath(), "mabiz-moderation-frames", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var input = Path.Combine(directory, "input" + extension);
            await using (var file = File.Create(input)) await source.CopyToAsync(file, ct);
            var rate = "fps=1/" + interval.ToString(CultureInfo.InvariantCulture) + ",scale='min(720,iw)':-2";
            await gate.Semaphore.WaitAsync(ct);
            try
            {
                await FfmpegProcess.RunAsync(processing.Value.FfmpegPath, ["-y", "-v", "error", "-i", input, "-vf", rate, "-frames:v", maximum.ToString(CultureInfo.InvariantCulture), "-q:v", "3", Path.Combine(directory, "frame-%03d.jpg")], directory, processing.Value.TimeoutSeconds, ct);
            }
            finally { gate.Semaphore.Release(); }
            var frames = new List<SampledFrame>();
            foreach (var file in Directory.EnumerateFiles(directory, "frame-*.jpg").OrderBy(x => x, StringComparer.Ordinal))
            {
                var number = Path.GetFileNameWithoutExtension(file).Split('-').Last();
                frames.Add(new SampledFrame("frame-" + number, await File.ReadAllBytesAsync(file, ct), "image/jpeg"));
            }
            return frames;
        }
        finally { try { Directory.Delete(directory, true); } catch { } }
    }
}

internal static class FfmpegProcess
{
    public static async Task<string> RunAsync(string executable, IReadOnlyList<string> arguments, string workingDirectory, int timeoutSeconds, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)));
        using var process = new Process { StartInfo = new ProcessStartInfo { FileName = executable, WorkingDirectory = workingDirectory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true } };
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(linked.Token); }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(true); } catch { }
            try { await process.WaitForExitAsync(CancellationToken.None); } catch { }
            if (ct.IsCancellationRequested) throw;
            throw new TimeoutException("Media processing timed out.");
        }
        var output = await stdout;
        var error = await stderr;
        if (process.ExitCode != 0) throw new InvalidOperationException($"Media processing failed: {error}");
        return output;
    }
}

public sealed record SafetyScanOutcome(bool Skipped, bool Owned, bool Risky, string? Verdict, int Sources, int ScoreCount, string? Error);

public sealed class SafetyScanService(IContentSafetyScanner scanner, IObjectStorage storage, VideoFrameSampler sampler, IOptions<ModerationOptions> settings, ILogger<SafetyScanService> log)
{
    public const string StepName = "safety-scan";

    public async Task<SafetyScanOutcome> RunAsync(MediaDb db, MediaAsset asset, IReadOnlyList<MediaVariant> generated, int attempt, CancellationToken ct)
    {
        var options = settings.Value;
        var existing = await db.MediaProcessingSteps.AsNoTracking().Where(x => x.MediaAssetId == asset.Id && x.Step == StepName).Select(x => new { x.Status, x.OutputsJson }).SingleOrDefaultAsync(ct);
        if (existing is null)
        {
            db.MediaProcessingSteps.Add(new MediaProcessingStep { MediaAssetId = asset.Id, Step = StepName });
            await db.SaveChangesAsync(ct);
            existing = new { Status = ProcessingStepStatus.Pending, OutputsJson = (string?)null };
        }
        if (!options.ScanEnabled)
        {
            if (existing.Status != ProcessingStepStatus.Completed)
            {
                var skippedOutputs = "{\"skipped\":\"mode_off\"}";
                await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"MediaProcessingSteps\" SET \"Status\" = {(int)ProcessingStepStatus.Completed}, \"CompletedAt\" = {DateTimeOffset.UtcNow}, \"LockedUntil\" = NULL, \"OutputsJson\" = {skippedOutputs}::jsonb WHERE \"MediaAssetId\" = {asset.Id} AND \"Step\" = {StepName}", ct);
            }
            return new SafetyScanOutcome(true, true, false, null, 0, 0, null);
        }
        if (existing.Status == ProcessingStepStatus.Completed && !string.IsNullOrWhiteSpace(existing.OutputsJson))
        {
            var saved = ParseOutputs(existing.OutputsJson);
            if (saved is not null) return saved;
        }
        var now = DateTimeOffset.UtcNow;
        var claimedRows = await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"MediaProcessingSteps\" SET \"Status\" = {(int)ProcessingStepStatus.Running}, \"Attempts\" = \"Attempts\" + 1, \"StartedAt\" = {now}, \"LockedUntil\" = {now.AddMinutes(15)}, \"LastError\" = NULL WHERE \"MediaAssetId\" = {asset.Id} AND \"Step\" = {StepName} AND (\"Status\" <> {(int)ProcessingStepStatus.Running} OR \"LockedUntil\" IS NULL OR \"LockedUntil\" < {now})", ct);
        if (claimedRows == 0)
        {
            log.LogInformation("Safety scan for asset {MediaAssetId} is already owned by another worker", asset.Id);
            return new SafetyScanOutcome(false, false, false, null, 0, 0, null);
        }
        var claimed = await db.MediaProcessingSteps.SingleAsync(x => x.MediaAssetId == asset.Id && x.Step == StepName, ct);
        try
        {
            var sources = new List<(string Label, Func<CancellationToken, Task<Stream>> Open, string MediaType)>
            {
                ("original", token => storage.OpenReadAsync(asset.OriginalStorageKey, token), asset.DetectedMimeType)
            };
            foreach (var poster in generated.Where(x => asset.MediaType == MediaType.Video && x.Name.StartsWith("poster-", StringComparison.OrdinalIgnoreCase)).OrderBy(x => x.Name, StringComparer.Ordinal))
            {
                var key = poster.StorageKey;
                sources.Add((poster.Name, token => storage.OpenReadAsync(key, token), poster.ContentType));
            }
            var frames = new List<SampledFrame>();
            if (asset.MediaType == MediaType.Video)
            {
                await using var video = await storage.OpenReadAsync(asset.OriginalStorageKey, ct);
                frames = [.. await sampler.SampleAsync(video, asset.Extension, ct)];
                sources.AddRange(frames.Select(frame => (frame.Label, (Func<CancellationToken, Task<Stream>>)(_ => Task.FromResult<Stream>(new MemoryStream(frame.Content, false))), frame.ContentType)));
            }
            var rows = new List<MediaModerationScore>();
            var risky = false;
            var scanned = DateTimeOffset.UtcNow;
            foreach (var source in sources)
            {
                await using var content = await source.Open(ct);
                var result = await scanner.ScanAsync(content, source.MediaType, ct);
                foreach (var score in result.Scores)
                {
                    var exceeds = options.Thresholds.TryGetValue(score.Category, out var threshold) && score.Score >= threshold;
                    rows.Add(new MediaModerationScore { MediaAssetId = asset.Id, Source = source.Label, Category = score.Category, Score = Math.Clamp(score.Score, 0, 1), Risky = exceeds, ScannedAt = scanned });
                    risky |= exceeds;
                }
                risky |= result.Risky;
            }
            var previous = await db.MediaModerationScores.Where(x => x.MediaAssetId == asset.Id).ToListAsync(ct);
            db.MediaModerationScores.RemoveRange(previous);
            db.MediaModerationScores.AddRange(rows);
            asset.ModerationScanVerdict = risky ? "risky" : "clean";
            asset.ModerationScannedAt = scanned;
            asset.UpdatedAt = DateTimeOffset.UtcNow;
            if (risky && options.HoldEnabled) await HoldAsync(db, asset, "safety_threshold", ct);
            var categories = rows.GroupBy(x => x.Category, StringComparer.OrdinalIgnoreCase).ToDictionary(x => x.Key, x => x.Max(score => score.Score));
            claimed.Status = ProcessingStepStatus.Completed;
            claimed.CompletedAt = DateTimeOffset.UtcNow;
            claimed.LockedUntil = null;
            claimed.LastError = null;
            claimed.OutputsJson = JsonSerializer.Serialize(new { verdict = asset.ModerationScanVerdict, risky, sources = sources.Select(x => x.Label).ToArray(), frames = frames.Select(x => x.Label).ToArray(), scoreCount = rows.Count, categories, scannedAt = scanned });
            await db.SaveChangesAsync(ct);
            return new SafetyScanOutcome(false, true, risky, asset.ModerationScanVerdict, sources.Count, rows.Count, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Safety scan failed for asset {MediaAssetId} at attempt {Attempts}", asset.Id, attempt);
            if (attempt < Math.Clamp(options.ScanMaxAttempts, 1, 5))
            {
                claimed.Status = ProcessingStepStatus.Pending;
                claimed.LockedUntil = null;
                claimed.LastError = ex.GetType().Name;
                await db.SaveChangesAsync(CancellationToken.None);
                throw;
            }
            asset.ModerationScanVerdict = "provider_error";
            asset.ModerationScannedAt = DateTimeOffset.UtcNow;
            if (!options.AllowOnFailure) await HoldAsync(db, asset, "safety_provider_failure", CancellationToken.None);
            claimed.Status = ProcessingStepStatus.Completed;
            claimed.CompletedAt = DateTimeOffset.UtcNow;
            claimed.LockedUntil = null;
            claimed.LastError = ex.GetType().Name;
            claimed.OutputsJson = JsonSerializer.Serialize(new { verdict = asset.ModerationScanVerdict, error = ex.GetType().Name, action = options.AllowOnFailure ? "allow" : "hold", scannedAt = asset.ModerationScannedAt });
            await db.SaveChangesAsync(CancellationToken.None);
            return new SafetyScanOutcome(false, true, false, asset.ModerationScanVerdict, 0, 0, ex.GetType().Name);
        }
    }

    public static async Task HoldAsync(MediaDb db, MediaAsset asset, string reasonCode, CancellationToken ct)
    {
        if (asset.ModerationState != ModerationState.Approved) return;
        asset.ModerationState = ModerationState.PendingReview;
        asset.ModerationReason = reasonCode;
        asset.ModeratedAt = DateTimeOffset.UtcNow;
        asset.ModeratedBy = "scanner";
        asset.UpdatedAt = DateTimeOffset.UtcNow;
        db.MediaModerationEvents.Add(new MediaModerationEvent { MediaAssetId = asset.Id, TenantId = asset.TenantId ?? "", FromState = ModerationState.Approved, ToState = ModerationState.PendingReview, ReasonCode = reasonCode, Actor = "scanner", Source = "scanner" });
        db.MediaAuditLogs.Add(new MediaAuditLog { OwnerId = asset.OwnerId, TenantId = asset.TenantId, Action = "moderation_pendingreview", MediaAssetId = asset.Id, DetailsJson = JsonSerializer.Serialize(new { source = "scanner", reasonCode }) });
        var payload = $"{{\"id\":\"{asset.Id}\",\"reasonCode\":\"{reasonCode}\"}}";
        if (!await db.OutboxEvents.AnyAsync(x => x.EventType == "media-held" && x.PayloadJson == payload, ct)) db.OutboxEvents.Add(new OutboxEvent { EventType = "media-held", TenantId = asset.TenantId, PayloadJson = payload });
        CdnPurge.Enqueue(db, asset.TenantId, asset.Id);
    }

    private static SafetyScanOutcome? ParseOutputs(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.TryGetProperty("skipped", out _)) return new SafetyScanOutcome(true, true, false, null, 0, 0, null);
            var verdict = root.TryGetProperty("verdict", out var verdictElement) ? verdictElement.GetString() : null;
            var risky = root.TryGetProperty("risky", out var riskyElement) && riskyElement.ValueKind == JsonValueKind.True;
            var sources = root.TryGetProperty("sources", out var sourcesElement) && sourcesElement.ValueKind == JsonValueKind.Array ? sourcesElement.GetArrayLength() : 0;
            var scores = root.TryGetProperty("scoreCount", out var scoreElement) && scoreElement.TryGetInt32(out var count) ? count : 0;
            var error = root.TryGetProperty("error", out var errorElement) ? errorElement.GetString() : null;
            return new SafetyScanOutcome(false, true, risky, verdict, sources, scores, error);
        }
        catch (JsonException) { return null; }
    }
}
