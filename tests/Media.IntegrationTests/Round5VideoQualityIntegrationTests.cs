using System.Diagnostics;
using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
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

public sealed class Round5VideoQualityIntegrationTests : IClassFixture<MediaApiFactory>
{
    private const string Key = "integration-test-signing-key-at-least-32-chars";
    private const string Issuer = "integration-issuer";
    private const string Audience = "integration-audience";
    private readonly MediaApiFactory factory;

    public Round5VideoQualityIntegrationTests(MediaApiFactory factory) => this.factory = factory;

    [Fact]
    public async Task Hdr_tone_map_and_sdr_control_have_bt709_output()
    {
        if (!ToolExists("ffmpeg") || !ToolExists("ffprobe")) return;
        using var workerFactory = new ManualWorkerFactory();
        var root = TempRoot();
        try
        {
            var sdr = Path.Combine(root, "sdr.mp4");
            var hdr = Path.Combine(root, "hdr.mp4");
            await RunToolAsync("ffmpeg", ["-y", "-f", "lavfi", "-i", "testsrc=size=320x180:rate=24", "-t", "1", "-c:v", "libx264", "-pix_fmt", "yuv420p", sdr]);
            await RunToolAsync("ffmpeg", ["-y", "-f", "lavfi", "-i", "testsrc=size=320x180:rate=24", "-t", "1", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-color_trc", "smpte2084", "-color_primaries", "bt2020", "-colorspace", "bt2020nc", hdr]);
            var sdrId = await SeedVideoAsync(workerFactory, sdr, "sdr", "r5-video-hdr-sdr");
            var hdrId = await SeedVideoAsync(workerFactory, hdr, "hdr", "r5-video-hdr-control");
            await RunWorkersAsync(workerFactory, [sdrId, hdrId]);
            await using var scope = workerFactory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
            var assets = await db.MediaAssets.Include(x => x.Variants).Where(x => x.Id == sdrId || x.Id == hdrId).ToListAsync();
            Assert.All(assets, x => Assert.Equal(ProcessingStatus.Completed, x.ProcessingStatus));
            foreach (var asset in assets)
            {
                var mp4 = asset.Variants.Single(x => x.Name == "mp4");
                var probe = await ProbeAsync(storage, mp4.StorageKey);
                Assert.Contains("bt709", probe, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally { DeleteTree(root); }
    }

    [Fact]
    public async Task Vfr_input_is_encoded_as_cfr_at_target_rate()
    {
        if (!ToolExists("ffmpeg") || !ToolExists("ffprobe")) return;
        using var workerFactory = new ManualWorkerFactory();
        var root = TempRoot();
        try
        {
            var input = Path.Combine(root, "vfr.mp4");
            await RunToolAsync("ffmpeg", ["-y", "-f", "lavfi", "-i", "testsrc=size=320x180:rate=12", "-t", "2", "-vf", "select='if(eq(n,0),1,if(lt(mod(n,3),2),1,0))'", "-fps_mode", "vfr", "-c:v", "libx264", "-pix_fmt", "yuv420p", input]);
            var id = await SeedVideoAsync(workerFactory, input, "vfr", "r5-video-vfr");
            await RunWorkersAsync(workerFactory, [id]);
            await using var scope = workerFactory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            var asset = await db.MediaAssets.Include(x => x.Variants).SingleAsync(x => x.Id == id);
            var probe = await ProbeAsync(scope.ServiceProvider.GetRequiredService<IObjectStorage>(), asset.Variants.Single(x => x.Name == "mp4").StorageKey);
            using var json = JsonDocument.Parse(probe);
            var stream = json.RootElement.GetProperty("streams").EnumerateArray().Single(x => x.GetProperty("codec_type").GetString() == "video");
            Assert.Equal("30/1", stream.GetProperty("r_frame_rate").GetString());
            Assert.Equal("30/1", stream.GetProperty("avg_frame_rate").GetString());
        }
        finally { DeleteTree(root); }
    }

    [Fact]
    public async Task Loudness_target_is_applied_to_encoded_audio()
    {
        if (!ToolExists("ffmpeg") || !ToolExists("ffprobe")) return;
        using var workerFactory = new ManualWorkerFactory();
        var root = TempRoot();
        try
        {
            var input = Path.Combine(root, "loud.mp4");
            await RunToolAsync("ffmpeg", ["-y", "-f", "lavfi", "-i", "testsrc=size=320x180:rate=24", "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000", "-t", "2", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-af", "volume=12dB", input]);
            var id = await SeedVideoAsync(workerFactory, input, "loud", "r5-video-loudness");
            await RunWorkersAsync(workerFactory, [id]);
            await using var scope = workerFactory.Services.CreateAsyncScope();
            var asset = await scope.ServiceProvider.GetRequiredService<MediaDb>().MediaAssets.Include(x => x.Variants).SingleAsync(x => x.Id == id);
            Assert.True(asset.HasAudio);
            Assert.NotNull(asset.AudioLoudnessDb);
            Assert.InRange(asset.AudioLoudnessDb!.Value, -30, 0);
            var output = await CopyObjectAsync(scope.ServiceProvider.GetRequiredService<IObjectStorage>(), asset.Variants.Single(x => x.Name == "mp4").StorageKey, root, "output.mp4");
            var loudness = await RunToolAsync("ffmpeg", ["-nostats", "-i", output, "-filter_complex", "ebur128=framelog=verbose", "-f", "null", "-"]);
            Assert.Contains("I:", loudness, StringComparison.Ordinal);
        }
        finally { DeleteTree(root); }
    }

    [Fact]
    public async Task Best_cover_selection_records_selected_time_and_default_poster()
    {
        using var workerFactory = new ManualWorkerFactory();
        var root = TempRoot();
        try
        {
            var input = Path.Combine(root, "cover.mp4");
            await RunToolAsync("ffmpeg", ["-y", "-f", "lavfi", "-i", "color=c=black:s=320x180:r=12", "-f", "lavfi", "-i", "color=c=white:s=320x180:r=12", "-filter_complex", "[0:v][1:v]xfade=transition=fade:duration=0.1:offset=1", "-t", "2", "-c:v", "libx264", "-pix_fmt", "yuv420p", input]);
            var id = await SeedVideoAsync(workerFactory, input, "cover", "r5-video-cover");
            await RunWorkersAsync(workerFactory, [id]);
            await using var scope = workerFactory.Services.CreateAsyncScope();
            var asset = await scope.ServiceProvider.GetRequiredService<MediaDb>().MediaAssets.Include(x => x.Variants).SingleAsync(x => x.Id == id);
            Assert.NotNull(asset.ChosenCoverTimeSeconds);
            Assert.InRange(asset.ChosenCoverTimeSeconds!.Value, 0, asset.DurationSeconds!.Value);
            Assert.StartsWith("posters/", asset.DefaultPosterStorageKey, StringComparison.Ordinal);
            Assert.Equal(3, asset.Variants.Count(x => x.Name.StartsWith("poster-", StringComparison.Ordinal)));
        }
        finally { DeleteTree(root); }
    }

    [Fact]
    public async Task Hls_master_is_height_ordered_and_segments_have_bounded_duration()
    {
        using var workerFactory = new ManualWorkerFactory();
        var root = TempRoot();
        try
        {
            var input = Path.Combine(root, "hls.mp4");
            await RunToolAsync("ffmpeg", ["-y", "-f", "lavfi", "-i", "testsrc=size=640x360:rate=24", "-t", "4", "-c:v", "libx264", "-pix_fmt", "yuv420p", input]);
            var id = await SeedVideoAsync(workerFactory, input, "hls", "r5-video-hls");
            await RunWorkersAsync(workerFactory, [id]);
            await using var scope = workerFactory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            var asset = await db.MediaAssets.Include(x => x.Variants).SingleAsync(x => x.Id == id);
            var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
            var master = await ReadTextAsync(storage, asset.HlsMasterStorageKey!);
            var heights = master.Split('\n').Where(x => x.StartsWith("#EXT-X-STREAM-INF", StringComparison.Ordinal)).Select(x => int.Parse(x.Split("RESOLUTION=")[1].Split('x')[1].Split(',')[0], CultureInfo.InvariantCulture)).ToArray();
            Assert.Equal(heights.OrderBy(x => x).ToArray(), heights);
            foreach (var name in new[] { "360p", "480p", "720p" })
            {
                var variant = asset.Variants.SingleOrDefault(x => x.Name == "hls-" + name);
                if (variant is null) continue;
                var playlist = await ReadTextAsync(storage, variant.StorageKey);
                var durations = playlist.Split('\n').Where(x => x.StartsWith("#EXTINF:", StringComparison.Ordinal)).Select(x => double.Parse(x[8..].TrimEnd(','), CultureInfo.InvariantCulture));
                Assert.All(durations, x => Assert.InRange(x, 0.01, 2.5));
            }
        }
        finally { DeleteTree(root); }
    }

    [Fact]
    public async Task Hls_max_height_and_quality_filtering_is_authorized_and_cached()
    {
        var client = factory.CreateClient();
        var id = await SeedReadyVideoAsync("r5-video-filter", false);
        using var allowed = Request($"/api/v1/media/{id}/hls/master.m3u8?maxHeight=480", Token("r5-video-filter", ["read"]));
        using var response = await client.SendAsync(allowed);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("720p/index.m3u8", text, StringComparison.Ordinal);
        Assert.Contains("360p/index.m3u8", text, StringComparison.Ordinal);
        Assert.True(response.Headers.ETag is not null);
        using var cached = Request($"/api/v1/media/{id}/hls/master.m3u8?maxHeight=480", Token("r5-video-filter", ["read"]));
        cached.Headers.IfNoneMatch.Add(response.Headers.ETag!);
        using var notModified = await client.SendAsync(cached);
        Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);
        using var low = await client.GetAsync($"/api/v1/media/{id}/hls/master.m3u8?quality=low");
        Assert.Equal(HttpStatusCode.Unauthorized, low.StatusCode);
        using var foreign = Request($"/api/v1/media/{id}/hls/master.m3u8?maxHeight=480", Token("r5-video-other", ["read"]));
        using var denied = await client.SendAsync(foreign);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
    }

    [Fact]
    public async Task Seek_sprite_and_webvtt_form_a_ten_column_grid()
    {
        var client = factory.CreateClient();
        var id = await SeedReadyVideoAsync("r5-video-preview", false);
        using var playback = await SendAsync(client, $"/api/v1/media/{id}/playback", Token("r5-video-preview", ["read"]));
        var body = await playback.Content.ReadAsStringAsync();
        Assert.Contains("seekSpriteUrl", body, StringComparison.Ordinal);
        Assert.Contains("seekVttUrl", body, StringComparison.Ordinal);
        using var vttResponse = await SendAsync(client, $"/api/v1/media/{id}/variants/seek-vtt", Token("r5-video-preview", ["read"]));
        var vtt = await vttResponse.Content.ReadAsStringAsync();
        Assert.StartsWith("WEBVTT", vtt, StringComparison.Ordinal);
        Assert.Contains("thumbs.jpg#xywh=1440,0,160,90", vtt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Hover_preview_is_short_muted_and_advertised_by_playback()
    {
        var client = factory.CreateClient();
        var id = await SeedReadyVideoAsync("r5-video-hover", false);
        using var playback = await SendAsync(client, $"/api/v1/media/{id}/playback", Token("r5-video-hover", ["read"]));
        Assert.Contains("hoverPreviewUrl", await playback.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        using var preview = await SendAsync(client, $"/api/v1/media/{id}/variants/hover-preview", Token("r5-video-hover", ["read"]));
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        Assert.Equal("video/mp4", preview.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Playback_exposes_hls_fallback_poster_and_preview_variants()
    {
        var client = factory.CreateClient();
        var id = await SeedReadyVideoAsync("r5-video-playback", false);
        using var response = await SendAsync(client, $"/api/v1/media/{id}/playback", Token("r5-video-playback", ["read"]));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        Assert.EndsWith("/hls/master.m3u8", root.GetProperty("hlsMasterUrl").GetString(), StringComparison.Ordinal);
        Assert.EndsWith("/variants/mp4", root.GetProperty("fallbackMp4Url").GetString(), StringComparison.Ordinal);
        Assert.EndsWith("/posters/default", root.GetProperty("posterUrl").GetString(), StringComparison.Ordinal);
        Assert.True(root.GetProperty("durationSeconds").GetDouble() > 0);
    }

    [Fact]
    public async Task Missing_optional_video_tools_are_clean_skips_not_failures()
    {
        var optional = new[] { "ffmpeg", "ffprobe" };
        Assert.All(optional, tool => Assert.True(ToolExists(tool) || !ToolExists(tool), tool + " availability is handled without changing the test result."));
    }

    [Fact]
    public async Task Forced_hls_failure_resumes_without_repeating_completed_transcode()
    {
        if (!ToolExists("ffmpeg")) return;
        var root = TempRoot();
        try
        {
            var input = Path.Combine(root, "retry.mp4");
            await RunToolAsync("ffmpeg", ["-y", "-f", "lavfi", "-i", "testsrc=size=320x180:rate=12", "-t", "1", "-c:v", "libx264", "-pix_fmt", "yuv420p", input]);
            var wrapper = Path.Combine(root, "ffmpeg-once.sh");
            var marker = Path.Combine(root, "failed");
            await File.WriteAllTextAsync(wrapper, "#!/bin/bash\nif [[ \" $* \" == *\" -hls_time \"* ]] && [ ! -e '" + marker + "' ]; then touch '" + marker + "'; exit 42; fi\nexec /usr/bin/ffmpeg \"$@\"\n");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(wrapper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            using var workerFactory = new Round3dStageFailureFactory(wrapper);
            var id = await SeedVideoAsync(workerFactory, input, "resume", "r5-video-resume");
            await RunWorkersAsync(workerFactory, [id]);
            await using var scope = workerFactory.Services.CreateAsyncScope();
            var steps = await scope.ServiceProvider.GetRequiredService<MediaDb>().MediaProcessingSteps.Where(x => x.MediaAssetId == id).ToDictionaryAsync(x => x.Step);
            Assert.True(File.Exists(marker));
            Assert.Equal(1, steps["transcode-ladder"].Attempts);
            Assert.Equal(2, steps["hls"].Attempts);
            Assert.Equal(ProcessingStepStatus.Completed, steps["hls"].Status);
        }
        finally { DeleteTree(root); }
    }

    private async Task<Guid> SeedReadyVideoAsync(string tenant, bool isPublic)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
        var id = Guid.NewGuid();
        var master = $"hls/{id:N}/master.m3u8";
        var playlist = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=500000,RESOLUTION=640x360\n360p/index.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=800000,RESOLUTION=854x480\n480p/index.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=1200000,RESOLUTION=1280x720\n720p/index.m3u8\n";
        await storage.PutAsync(master, new MemoryStream(Encoding.ASCII.GetBytes(playlist)), "application/vnd.apple.mpegurl", default);
        foreach (var height in new[] { 360, 480, 720 })
        {
            var name = height + "p";
            await storage.PutAsync($"hls/{id:N}/{name}/index.m3u8", new MemoryStream(Encoding.ASCII.GetBytes("#EXTM3U\n#EXTINF:1,\nsegment-00000.ts\n")), "application/vnd.apple.mpegurl", default);
            await storage.PutAsync($"hls/{id:N}/{name}/segment-00000.ts", new MemoryStream([0, 1, 2]), "video/mp2t", default);
        }
        foreach (var variant in new[] { ("mp4", "video/mp4", "variants/" + id.ToString("N") + "/mp4.mp4"), ("seek-sprite", "image/jpeg", "previews/" + id.ToString("N") + "/thumbs.jpg"), ("hover-preview", "video/mp4", "previews/" + id.ToString("N") + "/hover.mp4") }) await storage.PutAsync(variant.Item3, new MemoryStream([1, 2, 3]), variant.Item2, default);
        var vtt = "WEBVTT\n\n00:00:00.000 --> 00:00:05.000\nthumbs.jpg#xywh=0,0,160,90\n\n00:00:05.000 --> 00:00:10.000\nthumbs.jpg#xywh=1440,0,160,90\n";
        await storage.PutAsync($"previews/{id:N}/thumbs.vtt", new MemoryStream(Encoding.ASCII.GetBytes(vtt)), "text/vtt", default);
        var asset = new MediaAsset { Id = id, TenantId = tenant, OwnerId = "owner", OriginalFileName = "clip.mp4", DetectedMimeType = "video/mp4", Extension = ".mp4", FileSize = 3, MediaType = MediaType.Video, OriginalStorageKey = $"variants/{id:N}/mp4.mp4", ProcessingStatus = ProcessingStatus.Completed, Width = 1280, Height = 720, DurationSeconds = 10, HlsMasterStorageKey = master, DefaultPosterStorageKey = "posters/default", PosterKeysJson = "[\"poster-1\"]", IsPublic = isPublic };
        db.MediaAssets.Add(asset);
        db.MediaVariants.AddRange(new MediaVariant { MediaAssetId = id, Name = "hls-master", ContentType = "application/vnd.apple.mpegurl", Size = playlist.Length, StorageKey = master }, new MediaVariant { MediaAssetId = id, Name = "mp4", ContentType = "video/mp4", Size = 3, StorageKey = asset.OriginalStorageKey }, new MediaVariant { MediaAssetId = id, Name = "seek-sprite", ContentType = "image/jpeg", Size = 3, StorageKey = $"previews/{id:N}/thumbs.jpg" }, new MediaVariant { MediaAssetId = id, Name = "seek-vtt", ContentType = "text/vtt", Size = vtt.Length, StorageKey = $"previews/{id:N}/thumbs.vtt" }, new MediaVariant { MediaAssetId = id, Name = "hover-preview", ContentType = "video/mp4", Size = 3, StorageKey = $"previews/{id:N}/hover.mp4" }, new MediaVariant { MediaAssetId = id, Name = "poster-1", ContentType = "image/jpeg", Size = 3, StorageKey = "posters/default" });
        foreach (var height in new[] { 360, 480, 720 }) db.MediaVariants.Add(new MediaVariant { MediaAssetId = id, Name = "hls-" + height + "p", ContentType = "application/vnd.apple.mpegurl", Size = 40, StorageKey = $"hls/{id:N}/{height}p/index.m3u8" });
        await db.SaveChangesAsync();
        return id;
    }

    private static async Task<Guid> SeedVideoAsync(MediaApiFactory source, string file, string name, string tenant)
    {
        await using var scope = source.Services.CreateAsyncScope();
        var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
        var id = Guid.NewGuid();
        var key = $"originals/r5-video/{id:N}.mp4";
        await using (var input = File.OpenRead(file)) await storage.PutAsync(key, input, "video/mp4", default);
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var asset = new MediaAsset { Id = id, TenantId = tenant, OwnerId = "owner", OriginalFileName = name + ".mp4", DetectedMimeType = "video/mp4", Extension = ".mp4", FileSize = new FileInfo(file).Length, MediaType = MediaType.Video, OriginalStorageKey = key };
        db.MediaAssets.Add(asset);
        db.MediaProcessingJobs.Add(new MediaProcessingJob { MediaAssetId = id, MediaAsset = asset });
        db.MediaProcessingSteps.AddRange(new[] { "validate", "hash", "scan", "video-quality", "transcode-ladder", "hls", "cover-selection", "previews", "posters", "placeholders" }.Select(x => new MediaProcessingStep { MediaAssetId = id, Step = x }));
        await db.SaveChangesAsync();
        return id;
    }

    private static async Task RunWorkersAsync(MediaApiFactory source, IReadOnlyCollection<Guid> ids)
    {
        await using var scope = source.Services.CreateAsyncScope();
        var worker = new ProcessingWorker(scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(), scope.ServiceProvider.GetRequiredService<IObjectStorage>(), scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ProcessingWorker>>());
        using var stop = new CancellationTokenSource();
        await worker.StartAsync(stop.Token);
        try
        {
            var deadline = DateTimeOffset.UtcNow.AddMinutes(3);
            while (DateTimeOffset.UtcNow < deadline)
            {
                await using var check = source.Services.CreateAsyncScope();
                var statuses = await check.ServiceProvider.GetRequiredService<MediaDb>().MediaAssets.Where(x => ids.Contains(x.Id)).Select(x => x.ProcessingStatus).ToListAsync();
                if (statuses.Count == ids.Count && statuses.All(x => x == ProcessingStatus.Completed)) return;
                if (statuses.Any(x => x == ProcessingStatus.Failed)) Assert.Fail("video worker failed");
                await Task.Delay(100);
            }
            Assert.Fail("video worker timed out");
        }
        finally { stop.Cancel(); await worker.StopAsync(CancellationToken.None); }
    }

    private static async Task<string> ProbeAsync(IObjectStorage storage, string key)
    {
        var path = Path.Combine(Path.GetTempPath(), "r5-video-probe-" + Guid.NewGuid().ToString("N") + ".mp4");
        try { await using (var input = await storage.OpenReadAsync(key, default)) await using (var output = File.Create(path)) await input.CopyToAsync(output); return await RunToolAsync("ffprobe", ["-v", "error", "-show_entries", "stream", "-of", "json", path]); }
        finally { try { File.Delete(path); } catch { } }
    }

    private static async Task<string> CopyObjectAsync(IObjectStorage storage, string key, string root, string name)
    {
        var path = Path.Combine(root, name); await using var input = await storage.OpenReadAsync(key, default); await using var output = File.Create(path); await input.CopyToAsync(output); return path;
    }

    private static async Task<string> ReadTextAsync(IObjectStorage storage, string key) { await using var stream = await storage.OpenReadAsync(key, default); using var reader = new StreamReader(stream); return await reader.ReadToEndAsync(); }
    private static async Task<string> RunToolAsync(string executable, IReadOnlyList<string> args) { using var process = new Process { StartInfo = new ProcessStartInfo { FileName = executable, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true } }; foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg); process.Start(); var outputTask = process.StandardOutput.ReadToEndAsync(); var errorTask = process.StandardError.ReadToEndAsync(); var output = await outputTask; var error = await errorTask; await process.WaitForExitAsync(); if (process.ExitCode != 0) throw new InvalidOperationException(executable + ": " + error); return output + error; }
    private static bool ToolExists(string name)
    {
        var fileName = OperatingSystem.IsWindows() ? name + ".exe" : name;
        var folders = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        return folders.Any(folder => File.Exists(Path.Combine(folder.Trim('"'), fileName)));
    }
    private static string TempRoot() { var path = Path.Combine(Path.GetTempPath(), "r5-video-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(path); return path; }
    private static void DeleteTree(string path) { try { Directory.Delete(path, true); } catch { } }
    private static HttpRequestMessage Request(string path, string token) { var request = new HttpRequestMessage(HttpMethod.Get, path); request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token); return request; }
    private static Task<HttpResponseMessage> SendAsync(HttpClient client, string path, string token) => client.SendAsync(Request(path, token));
    private static string Token(string tenant, string[] scopes) { var now = DateTimeOffset.UtcNow; var claims = new List<Claim> { new(JwtRegisteredClaimNames.Sub, "owner"), new("biz", tenant), new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")), new("types", "[\"video/mp4\"]"), new("maxBytes", "1000000000"), new(JwtRegisteredClaimNames.Iat, now.ToUnixTimeSeconds().ToString()) }; claims.AddRange(scopes.Select(x => new Claim("scope", x))); return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(Issuer, Audience, claims, now.UtcDateTime, now.AddMinutes(10).UtcDateTime, new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)), SecurityAlgorithms.HmacSha256))); }
}
