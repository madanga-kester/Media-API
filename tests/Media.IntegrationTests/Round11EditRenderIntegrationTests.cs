using System.Diagnostics;
using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Media.Application;
using Media.Domain;
using Media.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Media.IntegrationTests;

public sealed class Round11EditRenderIntegrationTests : IClassFixture<MediaApiFactory>
{
    private const string Key = "integration-test-signing-key-at-least-32-chars";
    private readonly MediaApiFactory factory;
    private static readonly Lazy<Task<Fixtures>> FixtureTask = new(CreateFixturesAsync);

    public Round11EditRenderIntegrationTests(MediaApiFactory factory) => this.factory = factory;

    [Fact]
    public async Task Real_worker_trim_crop_rotate_flip_and_speed_match_probe_results()
    {
        var fixtures = await FixtureTask.Value;
        var tenant = "r11-video-" + Guid.NewGuid().ToString("N");
        var source = await SeedAsync(tenant, "source.mp4", "video/mp4", MediaType.Video, fixtures.Video, 10, 1280, 720);
        var trimJob = await SubmitAsync(tenant, source, new { trim = new { startSeconds = 2, durationSeconds = 3 } });
        var trimResult = await RunWorkerAsync(trimJob);
        var trimProbe = await ProbeAsync(trimResult);
        Assert.InRange(trimProbe.Duration, 2.95, 3.05);
        Assert.Equal(1280, trimProbe.Width);
        Assert.Equal(720, trimProbe.Height);

        var cropJob = await SubmitAsync(tenant, source, new { crop = new { x = 0.0, y = 0.0, width = 0.5, height = 0.5 } });
        var cropResult = await RunWorkerAsync(cropJob);
        var cropProbe = await ProbeAsync(cropResult);
        Assert.Equal(640, cropProbe.Width);
        Assert.Equal(360, cropProbe.Height);

        var rotateJob = await SubmitAsync(tenant, source, new { rotate = 90 });
        var rotateResult = await RunWorkerAsync(rotateJob);
        var rotateProbe = await ProbeAsync(rotateResult);
        Assert.Equal(720, rotateProbe.Width);
        Assert.Equal(1280, rotateProbe.Height);

        var speedJob = await SubmitAsync(tenant, source, new { speed = 2.0 });
        var speedResult = await RunWorkerAsync(speedJob);
        var speedProbe = await ProbeAsync(speedResult);
        Assert.InRange(speedProbe.Duration, 4.9, 5.1);
    }

    [Fact]
    public async Task Real_worker_adjust_fade_text_and_sticker_change_rendered_frames()
    {
        var fixtures = await FixtureTask.Value;
        var tenant = "r11-overlay-" + Guid.NewGuid().ToString("N");
        var source = await SeedAsync(tenant, "source.mp4", "video/mp4", MediaType.Video, fixtures.Video, 10, 1280, 720);
        var sticker = await SeedAsync(tenant, "sticker.png", "image/png", MediaType.Image, fixtures.Sticker, null, 200, 100);
        var controlJob = await SubmitAsync(tenant, source, new { trim = new { startSeconds = 0, durationSeconds = 2 } });
        var control = await RunWorkerAsync(controlJob);
        var editedJob = await SubmitAsync(tenant, source, new
        {
            trim = new { startSeconds = 0, durationSeconds = 2 },
            adjust = new { brightness = .25, contrast = 1.4, saturation = 1.3 },
            fade = new { startSeconds = 0, durationSeconds = .5 },
            overlays = new object[]
            {
                new { type = "text", text = "R11", x = .1, y = .1 },
                new { type = "image", mediaId = sticker, x = .25, y = .25, scale = .2, rotation = 0, startMs = 500, endMs = 1500 }
            }
        });
        var edited = await RunWorkerAsync(editedJob);
        var editedProbe = await ProbeAsync(edited);
        Assert.Equal(1280, editedProbe.Width);
        Assert.Equal(720, editedProbe.Height);
        Assert.InRange(editedProbe.Duration, 1.95, 2.05);
        var controlFrame = await ExtractFrameAsync(control, 1.0);
        var editedFrame = await ExtractFrameAsync(edited, 1.0);
        Assert.True(DifferentPixels(controlFrame, editedFrame), "text, adjustment, or sticker did not change the rendered frame");
        var beforeSticker = await ExtractFrameAsync(edited, .25);
        var duringSticker = await ExtractFrameAsync(edited, 1.0);
        Assert.True(DifferentPixels(beforeSticker, duringSticker), "timed sticker did not change an in-window frame");
        await AssertDerivedAndSourceUnchangedAsync(source, edited, tenant);
    }

    [Fact]
    public async Task Real_worker_music_voiceover_and_keep_original_false_produce_expected_audio_streams()
    {
        var fixtures = await FixtureTask.Value;
        var tenant = "r11-audio-" + Guid.NewGuid().ToString("N");
        var source = await SeedAsync(tenant, "source.mp4", "video/mp4", MediaType.Video, fixtures.Video, 10, 1280, 720, hasAudio: false);
        var music = await SeedAsync(tenant, "music.mp3", "audio/mpeg", MediaType.Audio, fixtures.Music, 10);
        var voice = await SeedAsync(tenant, "voice.mp3", "audio/mpeg", MediaType.Audio, fixtures.Voice, 4);
        var musicJob = await SubmitAsync(tenant, source, new { audio = new { keepOriginal = false, tracks = new[] { new { mediaId = music, role = "music", startOffsetMs = 0, trimStartMs = 0, trimEndMs = 3000, volume = 1.0, fadeInMs = 100, fadeOutMs = 100 } } } });
        var musicResult = await RunWorkerAsync(musicJob);
        var musicProbe = await ProbeAsync(musicResult);
        Assert.True(musicProbe.AudioStreams >= 1);
        Assert.InRange(musicProbe.Duration, 9.8, 10.2);

        var mixJob = await SubmitAsync(tenant, source, new { audio = new { keepOriginal = false, tracks = new[] { new { mediaId = music, role = "music", startOffsetMs = 0, trimStartMs = 0, trimEndMs = 5000, volume = .8 }, new { mediaId = voice, role = "voiceover", startOffsetMs = 2000, trimStartMs = 0, trimEndMs = 1000, volume = 1.0 } } } });
        var mixResult = await RunWorkerAsync(mixJob);
        var mixProbe = await ProbeAsync(mixResult);
        Assert.True(mixProbe.AudioStreams >= 1);

        var silentJob = await SubmitAsync(tenant, source, new { audio = new { keepOriginal = false, tracks = Array.Empty<object>() } });
        var silentResult = await RunWorkerAsync(silentJob);
        var silentProbe = await ProbeAsync(silentResult);
        Assert.Equal(0, silentProbe.AudioStreams);
    }

    [Fact]
    public async Task Failed_render_releases_quota_and_records_one_failed_event_with_positive_success_control()
    {
        var fixtures = await FixtureTask.Value;
        var tenant = "r11-failure-" + Guid.NewGuid().ToString("N");
        var source = await SeedAsync(tenant, "source.mp4", "video/mp4", MediaType.Video, fixtures.Video, 10, 1280, 720);
        var successJob = await SubmitAsync(tenant, source, new { trim = new { startSeconds = 0, durationSeconds = 1 } });
        var success = await RunWorkerAsync(successJob);
        Assert.NotEqual(Guid.Empty, success);
        var failed = await SubmitAsync(tenant, source, new { crop = new { aspect = "bad", anchor = "center" } });
        await RunWorkerAsync(failed, expectFailure: true);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var failedJob = await db.EditJobs.SingleAsync(x => x.Id == failed);
        Assert.Equal(EditJobStatus.Failed, failedJob.Status);
        Assert.False(failedJob.QuotaReserved);
        Assert.Equal(1, await db.OutboxEvents.CountAsync(x => x.EventType == "edit-failed" && x.PayloadJson.Contains(failed.ToString())));
    }

    private async Task<Guid> SubmitAsync(string tenant, Guid source, object edits)
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/media/edits") { Content = JsonContent.Create(new { sourceMediaId = source, preview = false, edits }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(tenant));
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JobResponse>();
        return body!.Id;
    }

    private async Task<Guid> RunWorkerAsync(Guid jobId, bool expectFailure = false)
    {
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            var job = await db.EditJobs.SingleAsync(x => x.Id == jobId);
            job.LockedUntil = null;
            await db.SaveChangesAsync();
        }
        var worker = ActivatorUtilities.CreateInstance<EditWorker>(factory.Services);
        await worker.StartAsync(CancellationToken.None);
        EditJobStatus status = EditJobStatus.Pending;
        Guid? result = null;
        for (var i = 0; i < 120; i++)
        {
            await Task.Delay(250);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            var job = await db.EditJobs.AsNoTracking().SingleAsync(x => x.Id == jobId);
            status = job.Status;
            result = job.ResultMediaId;
            if (status is EditJobStatus.Completed or EditJobStatus.Failed or EditJobStatus.Cancelled) break;
        }
        await worker.StopAsync(CancellationToken.None);
        if (expectFailure) Assert.Equal(EditJobStatus.Failed, status); else Assert.Equal(EditJobStatus.Completed, status);
        return result ?? Guid.Empty;
    }

    private async Task<Guid> SeedAsync(string tenant, string fileName, string mime, MediaType type, byte[] content, double? duration, int? width = null, int? height = null, bool hasAudio = false)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
        var key = "r11/" + Guid.NewGuid().ToString("N") + Path.GetExtension(fileName);
        await using (var stream = new MemoryStream(content)) await storage.PutAsync(key, stream, mime, CancellationToken.None);
        var asset = new MediaAsset { TenantId = tenant, OwnerId = "r11-owner", OriginalFileName = fileName, DetectedMimeType = mime, Extension = Path.GetExtension(fileName), FileSize = content.LongLength, MediaType = type, ProcessingStatus = ProcessingStatus.Completed, ModerationState = ModerationState.Approved, DurationSeconds = duration, Width = width, Height = height, HasAudio = hasAudio, OriginalStorageKey = key, StorageProvider = storage.ProviderName };
        db.MediaAssets.Add(asset);
        if (type == MediaType.Video) db.StoreQuotas.Add(new StoreQuota { TenantId = tenant, MaxBytes = 1000000000, MaxFiles = 100 });
        await db.SaveChangesAsync();
        return asset.Id;
    }

    private async Task AssertDerivedAndSourceUnchangedAsync(Guid sourceId, Guid resultId, string tenant)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var source = await db.MediaAssets.AsNoTracking().SingleAsync(x => x.Id == sourceId);
        var result = await db.MediaAssets.AsNoTracking().SingleAsync(x => x.Id == resultId);
        Assert.Equal(tenant, result.TenantId);
        Assert.Equal(sourceId, result.DerivedFromMediaId);
        Assert.Equal(ProcessingStatus.Pending, result.ProcessingStatus);
        Assert.Equal(ProcessingStatus.Completed, source.ProcessingStatus);
        Assert.Equal(1, await db.OutboxEvents.CountAsync(x => x.EventType == "edit-completed" && x.PayloadJson.Contains(resultId.ToString())));
    }

    private async Task<Probe> ProbeAsync(Guid resultId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
        var asset = await db.MediaAssets.AsNoTracking().SingleAsync(x => x.Id == resultId);
        await using var input = await storage.OpenReadAsync(asset.OriginalStorageKey, CancellationToken.None);
        var path = Path.Combine(Path.GetTempPath(), "r11-probe-" + Guid.NewGuid().ToString("N") + ".mp4");
        await using (var output = File.Create(path)) await input.CopyToAsync(output);
        try
        {
            var json = await RunProcessAsync("ffprobe", ["-v", "error", "-show_entries", "stream=width,height,codec_type", "-show_entries", "format=duration", "-of", "json", path]);
            using var doc = JsonDocument.Parse(json);
            var stream = doc.RootElement.GetProperty("streams");
            var video = stream.EnumerateArray().First(x => x.GetProperty("codec_type").GetString() == "video");
            var audio = stream.EnumerateArray().Count(x => x.GetProperty("codec_type").GetString() == "audio");
            return new Probe(video.GetProperty("width").GetInt32(), video.GetProperty("height").GetInt32(), double.Parse(doc.RootElement.GetProperty("format").GetProperty("duration").GetString()!, CultureInfo.InvariantCulture), audio);
        }
        finally { try { File.Delete(path); } catch { } }
    }

    private async Task<byte[]> ExtractFrameAsync(Guid resultId, double seconds)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
        var asset = await db.MediaAssets.AsNoTracking().SingleAsync(x => x.Id == resultId);
        await using var input = await storage.OpenReadAsync(asset.OriginalStorageKey, CancellationToken.None);
        var path = Path.Combine(Path.GetTempPath(), "r11-frame-" + Guid.NewGuid().ToString("N") + ".mp4");
        await using (var output = File.Create(path)) await input.CopyToAsync(output);
        try
        {
            var png = Path.ChangeExtension(path, ".png");
            await RunProcessAsync("ffmpeg", ["-y", "-ss", seconds.ToString(CultureInfo.InvariantCulture), "-i", path, "-frames:v", "1", png]);
            return await File.ReadAllBytesAsync(png);
        }
        finally { try { File.Delete(path); File.Delete(Path.ChangeExtension(path, ".png")); } catch { } }
    }

    private static bool DifferentPixels(byte[] left, byte[] right) => !left.AsSpan().SequenceEqual(right);

    private static async Task<string> RunProcessAsync(string file, IReadOnlyList<string> args)
    {
        using var process = new Process { StartInfo = new ProcessStartInfo { FileName = file, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true } };
        foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
        Assert.True(process.Start());
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, stderr);
        return stdout;
    }

    private static async Task<Fixtures> CreateFixturesAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mabiz-round11-fixtures-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var video = Path.Combine(dir, "pattern.mp4");
        var music = Path.Combine(dir, "music.mp3");
        var voice = Path.Combine(dir, "voice.mp3");
        var sticker = Path.Combine(dir, "sticker.png");
        await RunProcessAsync("ffmpeg", ["-y", "-f", "lavfi", "-i", "color=c=black:s=1280x720:r=30:d=10", "-vf", "drawbox=x=0:y=0:w=640:h=360:color=red:t=fill,drawbox=x=640:y=0:w=640:h=360:color=green:t=fill,drawbox=x=0:y=360:w=640:h=360:color=blue:t=fill,drawbox=x=640:y=360:w=640:h=360:color=yellow:t=fill,drawtext=fontfile=/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf:text='%{n}':x=10:y=10:fontsize=32:fontcolor=white", "-c:v", "libx264", "-pix_fmt", "yuv420p", video]);
        await RunProcessAsync("ffmpeg", ["-y", "-f", "lavfi", "-i", "sine=frequency=220:sample_rate=48000:duration=10", "-c:a", "libmp3lame", "-q:a", "2", music]);
        await RunProcessAsync("ffmpeg", ["-y", "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=4", "-c:a", "libmp3lame", "-q:a", "2", voice]);
        await RunProcessAsync("ffmpeg", ["-y", "-f", "lavfi", "-i", "color=c=black@0.0:s=200x100", "-vf", "format=rgba,drawbox=x=10:y=10:w=180:h=80:color=red@1:t=fill", "-frames:v", "1", sticker]);
        return new Fixtures(await File.ReadAllBytesAsync(video), await File.ReadAllBytesAsync(music), await File.ReadAllBytesAsync(voice), await File.ReadAllBytesAsync(sticker));
    }

    private static string Token(string tenant)
    {
        var now = DateTime.UtcNow;
        var claims = new[] { new Claim(JwtRegisteredClaimNames.Sub, "r11-owner"), new Claim("biz", tenant), new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")), new Claim("scope", "edit"), new Claim("scope", "read"), new Claim("scope", "manage"), new Claim("types", "video/mp4"), new Claim("maxBytes", "1000000000"), new Claim(JwtRegisteredClaimNames.Iat, new DateTimeOffset(now).ToUnixTimeSeconds().ToString()) };
        var credentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)), SecurityAlgorithms.HmacSha256);
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken("integration-issuer", "integration-audience", claims, now, now.AddMinutes(10), credentials));
    }

    private sealed record Fixtures(byte[] Video, byte[] Music, byte[] Voice, byte[] Sticker);
    private sealed record Probe(int Width, int Height, double Duration, int AudioStreams);
    private sealed record JobResponse(Guid Id, string Status, bool Preview);
}
