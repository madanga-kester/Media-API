using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Mabiz.Api.MediaIntegration;
using Media.Application;
using Media.Domain;
using Media.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Xunit;

public sealed class Round3aIntegrationTests
{
    [Fact]
    public async Task Real_worker_processes_landscape_and_portrait_videos_with_valid_hls_and_fallbacks()
    {
        using var factory = new Round3cLandscapePortraitFactory();
        var root = Path.Combine(Path.GetTempPath(), "mabiz-round3a-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var landscape = Path.Combine(root, "landscape.mp4");
            var portrait = Path.Combine(root, "portrait.mp4");
            await RunToolAsync("ffmpeg", ["-y", "-f", "lavfi", "-i", "testsrc=size=1280x720:rate=24", "-f", "lavfi", "-i", "sine=frequency=880:sample_rate=48000", "-t", "5", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", landscape]);
            await RunToolAsync("ffmpeg", ["-y", "-f", "lavfi", "-i", "testsrc=size=720x1280:rate=24", "-t", "5", "-c:v", "libx264", "-pix_fmt", "yuv420p", portrait]);
            var tenant = "round3a-video-" + Guid.NewGuid().ToString("N");
            var ids = new[] { await SeedVideoAsync(factory, landscape, "landscape", tenant), await SeedVideoAsync(factory, portrait, "portrait", tenant) };
            await RunWorkersAsync(factory, ids);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
            var assets = await db.MediaAssets.Include(x => x.Variants).Include(x => x.ProcessingSteps).Where(x => ids.Contains(x.Id)).ToListAsync();
            Assert.Equal(2, assets.Count);
            Assert.All(assets, asset =>
            {
                Assert.Equal(ProcessingStatus.Completed, asset.ProcessingStatus);
                Assert.All(asset.ProcessingSteps, step => Assert.Equal(ProcessingStepStatus.Completed, step.Status));
                Assert.Equal(3, asset.Variants.Count(x => x.Name.StartsWith("poster-", StringComparison.Ordinal)));
                Assert.NotNull(asset.HlsMasterStorageKey);
            });
            foreach (var asset in assets)
            {
                var fallback = asset.Variants.Single(x => x.Name == "mp4");
                var probe = await ProbeAsync(storage, fallback.StorageKey);
                using var probeJson = JsonDocument.Parse(probe);
                var videoStream = probeJson.RootElement.GetProperty("streams").EnumerateArray().Single(x => x.GetProperty("codec_type").GetString() == "video");
                Assert.Equal(asset.Width, videoStream.GetProperty("width").GetInt32());
                Assert.Equal(asset.Height, videoStream.GetProperty("height").GetInt32());
                var master = await ReadTextAsync(storage, asset.HlsMasterStorageKey!);
                Assert.StartsWith("#EXTM3U", master, StringComparison.Ordinal);
                var masterLines = master.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                var renditionNames = masterLines.Where(x => x.EndsWith("/index.m3u8", StringComparison.Ordinal)).Select(x => x.Trim().Split('/')[0]).ToList();
                Assert.Equal(3, renditionNames.Count);
                foreach (var rendition in renditionNames)
                {
                    var playlistIndex = Array.FindIndex(masterLines, x => x.Trim() == rendition + "/index.m3u8");
                    var resolution = masterLines[playlistIndex - 1].Split("RESOLUTION=", StringSplitOptions.None)[1].Split(',')[0].Split('x');
                    Assert.InRange(int.Parse(resolution[0], CultureInfo.InvariantCulture), 1, asset.Width!.Value);
                    Assert.InRange(int.Parse(resolution[1], CultureInfo.InvariantCulture), 1, asset.Height!.Value);
                    var playlist = await ReadTextAsync(storage, $"hls/{asset.Id:N}/{rendition}/index.m3u8");
                    Assert.StartsWith("#EXTM3U", playlist, StringComparison.Ordinal);
                    var durations = playlist.Split('\n').Where(x => x.StartsWith("#EXTINF:", StringComparison.Ordinal)).Select(x => double.Parse(x[8..].TrimEnd(','), CultureInfo.InvariantCulture)).ToList();
                    Assert.NotEmpty(durations);
                    Assert.All(durations, duration => Assert.InRange(duration, 0.01, 6));
                }
            }
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task Real_worker_processes_image_into_bounded_decodable_webp_variants_with_stable_placeholder()
    {
        using var factory = new ManualWorkerFactory();
        var root = Path.Combine(Path.GetTempPath(), "mabiz-round3a-image-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var image = Path.Combine(root, "image.png");
            await RunToolAsync("ffmpeg", ["-y", "-f", "lavfi", "-i", "color=c=red:s=400x200", "-frames:v", "1", image]);
            var tenant = "round3a-image-" + Guid.NewGuid().ToString("N");
            var first = await SeedImageAsync(factory, image, "image-one", tenant);
            var second = await SeedImageAsync(factory, image, "image-two", tenant);
            await RunWorkersAsync(factory, [first, second]);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
            var assets = await db.MediaAssets.Include(x => x.Variants).Where(x => new[] { first, second }.Contains(x.Id)).ToListAsync();
            Assert.Equal(2, assets.Count);
            Assert.All(assets, asset =>
            {
                Assert.Equal(ProcessingStatus.Completed, asset.ProcessingStatus);
                Assert.Equal(400, asset.Width);
                Assert.Equal(200, asset.Height);
                Assert.False(string.IsNullOrWhiteSpace(asset.Placeholder));
                Assert.Matches(@"^[!-~]{28}$", asset.Placeholder!);
                Assert.StartsWith("#", asset.DominantColor!);
                Assert.All(asset.Variants.Where(x => x.Name != "original"), variant => Assert.InRange(variant.Width!.Value, 1, 400));
            });
            Assert.Equal(assets[0].Placeholder, assets[1].Placeholder);
            foreach (var variant in assets.SelectMany(x => x.Variants.Where(v => v.Name != "original")))
            {
                var probe = await ProbeAsync(storage, variant.StorageKey);
                Assert.Contains("webp", probe, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task BlurHash_decoded_average_matches_dominant_color_for_five_distinct_images()
    {
        using var factory = new ManualWorkerFactory();
        var root = Path.Combine(Path.GetTempPath(), "mabiz-round3c-blurhash-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var ids = new List<Guid>();
            for (var kind = 0; kind < 5; kind++)
            {
                using var bitmap = new SKBitmap(32, 24);
                for (var y = 0; y < bitmap.Height; y++) for (var x = 0; x < bitmap.Width; x++)
                {
                    var color = kind switch { 0 => new SKColor(240, 30, 20), 1 => new SKColor(10, 40, 230), 2 => new SKColor((byte)(x * 255 / 31), (byte)(y * 255 / 23), 70), 3 => ((x / 4 + y / 4) % 2 == 0) ? new SKColor(240, 180, 30) : new SKColor(20, 40, 60), _ => new SKColor((byte)((x * 37 + y * 13) % 256), (byte)((x * 11 + y * 47) % 256), (byte)((x * 19 + y * 29) % 256)) };
                    bitmap.SetPixel(x, y, color);
                }
                using var image = SKImage.FromBitmap(bitmap); using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
                var file = Path.Combine(root, $"distinct-{kind}.png"); await File.WriteAllBytesAsync(file, encoded.ToArray());
                ids.Add(await SeedImageAsync(factory, file, "blurhash-" + kind, "round3c-blurhash-" + Guid.NewGuid().ToString("N")));
            }
            ids.Add(await SeedImageAsync(factory, Path.Combine(root, "distinct-0.png"), "blurhash-identical", "round3c-blurhash-identical-" + Guid.NewGuid().ToString("N")));
            await RunWorkersAsync(factory, ids);
            await using var scope = factory.Services.CreateAsyncScope();
            var assets = await scope.ServiceProvider.GetRequiredService<MediaDb>().MediaAssets.Where(x => ids.Contains(x.Id)).ToListAsync(); Assert.Equal(6, assets.Count);
            Assert.Equal(assets.Single(x => x.OriginalFileName == "blurhash-0.png").Placeholder, assets.Single(x => x.OriginalFileName == "blurhash-identical.png").Placeholder);
            foreach (var asset in assets)
            {
                var decoded = DecodeBlurHashAverage(asset.Placeholder!); var color = asset.DominantColor!;
                Assert.True(Math.Abs(decoded.R - Convert.ToInt32(color.Substring(1, 2), 16)) <= 60, $"{asset.OriginalFileName}: hash={asset.Placeholder}, decoded={decoded}, dominant={color}");
                Assert.InRange(Math.Abs(decoded.G - Convert.ToInt32(color.Substring(3, 2), 16)), 0, 60);
                Assert.InRange(Math.Abs(decoded.B - Convert.ToInt32(color.Substring(5, 2), 16)), 0, 60);
            }
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task Ffmpeg_decoded_avif_is_processed_into_metadata_free_webp_variants()
    {
        using var factory = new ManualWorkerFactory();
        var root = Path.Combine(Path.GetTempPath(), "mabiz-round3b-avif-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var avif = Path.Combine(root, "sample.avif");
            await RunToolAsync("ffmpeg", ["-y", "-f", "lavfi", "-i", "color=c=red:s=32x24:d=0.1", "-frames:v", "1", "-c:v", "libaom-av1", "-still-picture", "1", avif]);
            await RunToolAsync("ffmpeg", ["-v", "error", "-i", avif, "-frames:v", "1", "-f", "null", "-"]);
            var id = Guid.NewGuid(); var key = $"originals/round3b/{id:N}.avif";
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
                await using var source = File.OpenRead(avif); await storage.PutAsync(key, source, "image/avif", default);
                var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
                var asset = new MediaAsset { Id = id, TenantId = "round3b-avif", OwnerId = "owner", OriginalFileName = "sample.avif", DetectedMimeType = "image/avif", Extension = ".avif", FileSize = new FileInfo(avif).Length, MediaType = MediaType.Image, OriginalStorageKey = key };
                db.MediaAssets.Add(asset); db.MediaProcessingJobs.Add(new MediaProcessingJob { MediaAssetId = id, MediaAsset = asset });
                db.MediaProcessingSteps.AddRange(new[] { "validate", "hash", "scan", "transcode-ladder", "hls", "posters", "placeholders" }.Select(step => new MediaProcessingStep { MediaAssetId = id, Step = step }));
                await db.SaveChangesAsync();
            }
            await RunWorkersAsync(factory, [id]);
            await using var resultScope = factory.Services.CreateAsyncScope();
            var resultDb = resultScope.ServiceProvider.GetRequiredService<MediaDb>();
            var result = await resultDb.MediaAssets.Include(x => x.Variants).SingleAsync(x => x.Id == id);
            Assert.Equal(ProcessingStatus.Completed, result.ProcessingStatus);
            Assert.Equal(32, result.Width); Assert.Equal(24, result.Height);
            Assert.Contains(result.Variants, x => x.Name != "original");
            var storageResult = resultScope.ServiceProvider.GetRequiredService<IObjectStorage>();
            foreach (var variant in result.Variants.Where(x => x.Name != "original"))
            {
                var probe = await ProbeAsync(storageResult, variant.StorageKey);
                Assert.Contains("webp", probe, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Orientation", probe, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Exif", probe, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task Rotated_jpeg_converted_to_avif_preserves_the_expected_visual_orientation()
    {
        using var factory = new ManualWorkerFactory();
        var root = Path.Combine(Path.GetTempPath(), "mabiz-round3c-rotated-avif-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            using var bitmap = new SKBitmap(32, 24);
            for (var y = 0; y < bitmap.Height; y++) for (var x = 0; x < bitmap.Width; x++) bitmap.SetPixel(x, y, x < 16 ? (y < 12 ? SKColors.Red : SKColors.Blue) : (y < 12 ? SKColors.Green : SKColors.Yellow));
            using var image = SKImage.FromBitmap(bitmap); using var jpeg = image.Encode(SKEncodedImageFormat.Jpeg, 100);
            var orientedJpeg = AddExifOrientation6(jpeg.ToArray()); var jpegPath = Path.Combine(root, "oriented.jpg"); await File.WriteAllBytesAsync(jpegPath, orientedJpeg);
            var avif = Path.Combine(root, "oriented.avif"); await RunToolAsync("ffmpeg", ["-y", "-i", jpegPath, "-frames:v", "1", "-c:v", "libaom-av1", "-still-picture", "1", avif]);
            var id = Guid.NewGuid(); var key = $"originals/round3c/{id:N}.avif";
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>(); await using var source = File.OpenRead(avif); await storage.PutAsync(key, source, "image/avif", default);
                var db = scope.ServiceProvider.GetRequiredService<MediaDb>(); var asset = new MediaAsset { Id = id, TenantId = "round3c-rotated-avif", OwnerId = "owner", OriginalFileName = "oriented.avif", DetectedMimeType = "image/avif", Extension = ".avif", FileSize = new FileInfo(avif).Length, MediaType = MediaType.Image, OriginalStorageKey = key };
                db.MediaAssets.Add(asset); db.MediaProcessingJobs.Add(new MediaProcessingJob { MediaAssetId = id, MediaAsset = asset });
                db.MediaProcessingSteps.AddRange(new[] { "validate", "hash", "scan", "transcode-ladder", "hls", "posters", "placeholders" }.Select(step => new MediaProcessingStep { MediaAssetId = id, Step = step })); await db.SaveChangesAsync();
            }
            await RunWorkersAsync(factory, [id]);
            await using var resultScope = factory.Services.CreateAsyncScope(); var resultDb = resultScope.ServiceProvider.GetRequiredService<MediaDb>(); var result = await resultDb.MediaAssets.Include(x => x.Variants).SingleAsync(x => x.Id == id);
            Assert.Equal(ProcessingStatus.Completed, result.ProcessingStatus); Assert.Equal(24, result.Width); Assert.Equal(32, result.Height);
            var variant = result.Variants.First(x => x.Name != "original"); await using var stream = await resultScope.ServiceProvider.GetRequiredService<IObjectStorage>().OpenReadAsync(variant.StorageKey, default); using var output = SKBitmap.Decode(stream);
            Assert.NotNull(output);
            Assert.True(output!.GetPixel(2, 2).Blue > 150);
            Assert.True(output.GetPixel(output.Width - 3, 2).Red > 150);
            Assert.True(output.GetPixel(2, output.Height - 3).Red > 150 && output.GetPixel(2, output.Height - 3).Green > 150);
            var q1 = output.GetPixel(2, 2); var q2 = output.GetPixel(output.Width - 3, 2); var q3 = output.GetPixel(2, output.Height - 3); var q4 = output.GetPixel(output.Width - 3, output.Height - 3);
            Assert.True(q4.Green > 100 && q4.Red < 50 && q4.Blue < 50, $"quadrants={q1},{q2},{q3},{q4}");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    static byte[] AddExifOrientation6(byte[] jpeg)
    {
        var payload = new byte[32]; "Exif\0\0"u8.CopyTo(payload); payload[6] = (byte)'I'; payload[7] = (byte)'I'; payload[8] = 42; payload[10] = 8; payload[14] = 1; payload[16] = 0x12; payload[17] = 0x01; payload[18] = 3; payload[20] = 1; payload[24] = 6;
        var result = new byte[jpeg.Length + payload.Length + 4]; jpeg.AsSpan(0, 2).CopyTo(result); result[2] = 0xff; result[3] = 0xe1; result[4] = 0; result[5] = (byte)(payload.Length + 2); payload.CopyTo(result.AsSpan(6)); jpeg.AsSpan(2).CopyTo(result.AsSpan(6 + payload.Length)); return result;
    }

    [Fact]
    public async Task Two_workers_never_run_the_same_video_stage_concurrently()
    {
        var root = Path.Combine(Path.GetTempPath(), "mabiz-round3d-stage-lock-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var input = Path.Combine(root, "clip.mp4"); await RunToolAsync("ffmpeg", ["-y", "-f", "lavfi", "-i", "color=c=teal:s=320x180:r=12", "-t", "1", "-c:v", "libx264", "-pix_fmt", "yuv420p", input]);
            var wrapper = Path.Combine(root, "ffmpeg-lock.sh"); var active = Path.Combine(root, "ffmpeg-active"); var overlap = Path.Combine(root, "ffmpeg-overlap");
            await File.WriteAllTextAsync(wrapper, "#!/bin/bash\nif ! mkdir '" + active + "' 2>/dev/null; then touch '" + overlap + "'; exit 43; fi\nsleep 0.15\n/usr/bin/ffmpeg \"$@\"\nresult=$?\nrmdir '" + active + "'\nexit $result\n"); if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) File.SetUnixFileMode(wrapper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            using var workerFactory = new Round3dStageFailureFactory(wrapper);
            var id = await SeedVideoAsync(workerFactory, input, "stage-lock", "round3d-stage-lock-" + Guid.NewGuid().ToString("N"));
            await using var scope = workerFactory.Services.CreateAsyncScope(); var scopes = scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(); var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>(); var logger = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ProcessingWorker>>();
            using var first = new ProcessingWorker(scopes, storage, logger); using var second = new ProcessingWorker(scopes, storage, logger); using var stop = new CancellationTokenSource(); await first.StartAsync(stop.Token); await second.StartAsync(stop.Token);
            try
            {
                var deadline = DateTimeOffset.UtcNow.AddMinutes(2);
                while (DateTimeOffset.UtcNow < deadline)
                {
                    await using var check = workerFactory.Services.CreateAsyncScope(); if (await check.ServiceProvider.GetRequiredService<MediaDb>().MediaAssets.Where(x => x.Id == id).Select(x => x.ProcessingStatus).SingleAsync() == ProcessingStatus.Completed) break;
                    await Task.Delay(25);
                }
            }
            finally { stop.Cancel(); await first.StopAsync(CancellationToken.None); await second.StopAsync(CancellationToken.None); }
            await using var resultScope = workerFactory.Services.CreateAsyncScope(); var resultDb = resultScope.ServiceProvider.GetRequiredService<MediaDb>(); var steps = await resultDb.MediaProcessingSteps.Where(x => x.MediaAssetId == id && (x.Step.StartsWith("transcode") || x.Step == "hls" || x.Step == "posters")).ToListAsync();
            Assert.Equal(ProcessingStatus.Completed, await resultDb.MediaAssets.Where(x => x.Id == id).Select(x => x.ProcessingStatus).SingleAsync()); Assert.False(File.Exists(overlap), "Two workers entered the same FFmpeg stage concurrently."); Assert.All(steps, step => Assert.Equal(1, step.Attempts));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task Hls_stage_retry_does_not_repeat_completed_mp4_stage()
    {
        var root = Path.Combine(Path.GetTempPath(), "mabiz-round3d-hls-retry-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var input = Path.Combine(root, "clip.mp4"); await RunToolAsync("ffmpeg", ["-y", "-f", "lavfi", "-i", "testsrc=size=320x180:rate=12", "-t", "2", "-c:v", "libx264", "-pix_fmt", "yuv420p", input]);
            var script = Path.Combine(root, "ffmpeg-once.sh"); var marker = Path.Combine(root, "hls-failed-once");
            await File.WriteAllTextAsync(script, "#!/bin/bash\nif [[ \" $* \" == *\" -hls_time \"* && ! -e '" + marker + "' ]]; then touch '" + marker + "'; echo INJECTED_HLS_FAILURE >&2; exit 42; fi\nexec /usr/bin/ffmpeg \"$@\"\n"); if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            using var factory = new Round3dStageFailureFactory(script); var id = await SeedVideoAsync(factory, input, "hls-retry", "round3d-hls-" + Guid.NewGuid().ToString("N"));
            await RunWorkersAsync(factory, [id]);
            await using var resultScope = factory.Services.CreateAsyncScope(); var resultDb = resultScope.ServiceProvider.GetRequiredService<MediaDb>(); var stepsFinal = await resultDb.MediaProcessingSteps.Where(x => x.MediaAssetId == id).ToDictionaryAsync(x => x.Step);
            Assert.True(File.Exists(marker), "The FFmpeg wrapper did not inject the HLS-stage failure.");
            Assert.Equal(1, stepsFinal["transcode-ladder"].Attempts); Assert.Equal(2, stepsFinal["hls"].Attempts); Assert.Equal(ProcessingStatus.Completed, await resultDb.MediaAssets.Where(x => x.Id == id).Select(x => x.ProcessingStatus).SingleAsync());
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task Poster_stage_retry_reuses_completed_transcode_and_hls_outputs()
    {
        var root = Path.Combine(Path.GetTempPath(), "mabiz-round3d-poster-retry-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var input = Path.Combine(root, "clip.mp4"); await RunToolAsync("ffmpeg", ["-y", "-f", "lavfi", "-i", "testsrc=size=320x180:rate=12", "-t", "3", "-c:v", "libx264", "-pix_fmt", "yuv420p", input]);
            var script = Path.Combine(root, "ffmpeg-once.sh"); var marker = Path.Combine(root, "poster-failed-once");
            await File.WriteAllTextAsync(script, "#!/bin/bash\nfor arg in \"$@\"; do case \"$arg\" in *poster-1.jpg) if [ ! -e '" + marker + "' ]; then touch '" + marker + "'; exit 42; fi;; esac; done\nexec /usr/bin/ffmpeg \"$@\"\n"); if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            using var factory = new Round3dStageFailureFactory(script);
            var id = await SeedVideoAsync(factory, input, "poster-retry", "round3d-poster-" + Guid.NewGuid().ToString("N"));
            await using var workerScope = factory.Services.CreateAsyncScope(); var worker = new ProcessingWorker(workerScope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(), workerScope.ServiceProvider.GetRequiredService<IObjectStorage>(), workerScope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ProcessingWorker>>());
            using var stop = new CancellationTokenSource(); await worker.StartAsync(stop.Token);
            var transcodeAttempts = 0; var hlsAttempts = 0;
            try
            {
                var deadline = DateTimeOffset.UtcNow.AddMinutes(2);
                while (DateTimeOffset.UtcNow < deadline)
                {
                    await using var check = factory.Services.CreateAsyncScope(); var db = check.ServiceProvider.GetRequiredService<MediaDb>();
                    var steps = await db.MediaProcessingSteps.Where(x => x.MediaAssetId == id).ToDictionaryAsync(x => x.Step);
                    if (steps.TryGetValue("posters", out var poster) && poster.Status == ProcessingStepStatus.Pending && poster.Attempts == 1 && poster.LastError is not null && await db.MediaProcessingJobs.Where(x => x.MediaAssetId == id).Select(x => x.Status).SingleAsync() == ProcessingStatus.Pending)
                    { Assert.Equal(ProcessingStepStatus.Completed, steps["transcode-ladder"].Status); Assert.Equal(ProcessingStepStatus.Completed, steps["hls"].Status); transcodeAttempts = steps["transcode-ladder"].Attempts; hlsAttempts = steps["hls"].Attempts; break; }
                    await Task.Delay(30);
                }
                Assert.True(transcodeAttempts > 0 && hlsAttempts > 0, "Poster failure was not observed after the earlier stages completed.");
            }
            finally { stop.Cancel(); await worker.StopAsync(CancellationToken.None); }
            var videoRoot = Path.Combine(Path.GetTempPath(), "mabiz-media-integration");
            string[] keys = [$"variants/{id:N}/mp4.mp4", $"hls/{id:N}/master.m3u8", $"hls/{id:N}/360p/index.m3u8"];
            var before = keys.Select(key => File.GetLastWriteTimeUtc(Path.Combine(videoRoot, key.Replace('/', Path.DirectorySeparatorChar)))).ToArray();
            await RunWorkersAsync(factory, [id]);
            await using var resultScope = factory.Services.CreateAsyncScope(); var resultDb = resultScope.ServiceProvider.GetRequiredService<MediaDb>();
            var finalSteps = await resultDb.MediaProcessingSteps.Where(x => x.MediaAssetId == id).ToDictionaryAsync(x => x.Step);
            Assert.Equal(transcodeAttempts, finalSteps["transcode-ladder"].Attempts); Assert.Equal(hlsAttempts, finalSteps["hls"].Attempts); Assert.Equal(2, finalSteps["posters"].Attempts); Assert.Equal(ProcessingStepStatus.Completed, finalSteps["posters"].Status);
            Assert.Equal(before, keys.Select(key => File.GetLastWriteTimeUtc(Path.Combine(videoRoot, key.Replace('/', Path.DirectorySeparatorChar)))).ToArray());
            Assert.Equal(3, await resultDb.MediaVariants.CountAsync(x => x.MediaAssetId == id && x.Name.StartsWith("poster-")));
            File.Delete(Path.Combine(videoRoot, $"hls/{id:N}/360p/index.m3u8"));
            var job = await resultDb.MediaProcessingJobs.SingleAsync(x => x.MediaAssetId == id); job.Status = ProcessingStatus.Pending; job.CompletedAt = null; var asset = await resultDb.MediaAssets.SingleAsync(x => x.Id == id); asset.ProcessingStatus = ProcessingStatus.Pending; await resultDb.SaveChangesAsync();
            await RunWorkersAsync(factory, [id]);
            await using var missingOutputScope = factory.Services.CreateAsyncScope(); var missingOutputDb = missingOutputScope.ServiceProvider.GetRequiredService<MediaDb>(); var missingSteps = await missingOutputDb.MediaProcessingSteps.Where(x => x.MediaAssetId == id).ToDictionaryAsync(x => x.Step);
            Assert.Equal(transcodeAttempts, missingSteps["transcode-ladder"].Attempts); Assert.Equal(hlsAttempts + 1, missingSteps["hls"].Attempts); Assert.Equal(2, missingSteps["posters"].Attempts); Assert.True(File.Exists(Path.Combine(videoRoot, $"hls/{id:N}/360p/index.m3u8")));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task Cancelling_in_flight_video_processing_kills_ffmpeg_and_leaves_job_retryable()
    {
        using var factory = new ManualWorkerFactory();
        var root = Path.Combine(Path.GetTempPath(), "mabiz-round3d-cancel-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var input = Path.Combine(root, "long.mp4");
            await RunToolAsync("ffmpeg", ["-y", "-f", "lavfi", "-i", "testsrc2=size=1920x1080:rate=30", "-t", "45", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "30", "-pix_fmt", "yuv420p", input]);
            var id = await SeedVideoAsync(factory, input, "cancel-in-flight", "round3d-cancel-" + Guid.NewGuid().ToString("N"));
            await using var scope = factory.Services.CreateAsyncScope();
            var worker = new ProcessingWorker(scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(), scope.ServiceProvider.GetRequiredService<IObjectStorage>(), scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ProcessingWorker>>());
            using var stop = new CancellationTokenSource(); await worker.StartAsync(stop.Token);
            try
            {
                var deadline = DateTimeOffset.UtcNow.AddSeconds(30); var found = false;
                while (DateTimeOffset.UtcNow < deadline) { if (await CountPgrepAsync("ffmpeg") > 0) { found = true; break; } await Task.Delay(25); }
                Assert.True(found, "The worker did not start FFmpeg before the cancellation deadline.");
                stop.Cancel(); await worker.StopAsync(CancellationToken.None);
            }
            finally { stop.Cancel(); try { await worker.StopAsync(CancellationToken.None); } catch { } }
            await using var resultScope = factory.Services.CreateAsyncScope(); var db = resultScope.ServiceProvider.GetRequiredService<MediaDb>();
            Assert.Equal(ProcessingStatus.Pending, await db.MediaAssets.Where(x => x.Id == id).Select(x => x.ProcessingStatus).SingleAsync());
            var job = await db.MediaProcessingJobs.SingleAsync(x => x.MediaAssetId == id); Assert.Equal(ProcessingStatus.Pending, job.Status); Assert.Null(job.CompletedAt);
            Assert.Empty(await db.MediaVariants.Where(x => x.MediaAssetId == id && x.Name != "original").ToListAsync());
            Assert.Empty(await db.OutboxEvents.Where(x => x.EventType == "processing-failed" && x.PayloadJson.Contains(id.ToString())).ToListAsync());
            Assert.False(Directory.Exists(Path.Combine(Path.GetTempPath(), "mabiz-media", id.ToString("N"))));
            Assert.Equal(0, await CountPgrepAsync("ffmpeg")); Assert.Equal(0, await CountPgrepAsync("ffprobe"));
            job.Status = ProcessingStatus.Failed; db.MediaAssets.Single(x => x.Id == id).ProcessingStatus = ProcessingStatus.Failed; await db.SaveChangesAsync();
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task Temporary_video_processing_directories_are_removed_after_worker_success()
    {
        using var factory = new ManualWorkerFactory();
        var root = Path.Combine(Path.GetTempPath(), "mabiz-round3a-cleanup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var input = Path.Combine(root, "clip.mp4");
            await RunToolAsync("ffmpeg", ["-y", "-f", "lavfi", "-i", "testsrc=size=320x240:rate=12", "-t", "1", "-c:v", "libx264", "-pix_fmt", "yuv420p", input]);
            var id = await SeedVideoAsync(factory, input, "cleanup", "round3a-cleanup-" + Guid.NewGuid().ToString("N"));
            await RunWorkersAsync(factory, [id]);
            Assert.False(Directory.Exists(Path.Combine(Path.GetTempPath(), "mabiz-media", id.ToString("N"))));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task Six_queued_videos_never_exceed_two_ffmpeg_processes_and_all_finish()
    {
        using var factory = new Round3cProcessingFactory();
        var root = Path.Combine(Path.GetTempPath(), "mabiz-round3c-concurrency-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var ids = new List<Guid>(); var colors = new[] { "red", "green", "blue", "yellow", "magenta", "cyan" };
            for (var i = 0; i < colors.Length; i++)
            {
                var input = Path.Combine(root, $"clip-{i}.mp4"); await RunToolAsync("ffmpeg", ["-y", "-f", "lavfi", "-i", $"color=c={colors[i]}:s=320x180:r=12", "-t", "1", "-c:v", "libx264", "-pix_fmt", "yuv420p", input]);
                ids.Add(await SeedVideoAsync(factory, input, "queued-" + i, "round3c-six-" + Guid.NewGuid().ToString("N")));
            }
            await using var scope = factory.Services.CreateAsyncScope(); var scopes = scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(); var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>(); var logger = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ProcessingWorker>>();
            using var first = new ProcessingWorker(scopes, storage, logger); using var second = new ProcessingWorker(scopes, storage, logger); using var stop = new CancellationTokenSource();
            await first.StartAsync(stop.Token); await second.StartAsync(stop.Token);
            var peak = 0; var end = DateTimeOffset.UtcNow.AddMinutes(3);
            try
            {
                while (DateTimeOffset.UtcNow < end)
                {
                    var current = await CountPgrepAsync("ffmpeg"); peak = Math.Max(peak, current);
                    await using var check = factory.Services.CreateAsyncScope(); var states = await check.ServiceProvider.GetRequiredService<MediaDb>().MediaAssets.Where(x => ids.Contains(x.Id)).Select(x => x.ProcessingStatus).ToListAsync();
                    if (states.Count == ids.Count && states.All(x => x is ProcessingStatus.Completed or ProcessingStatus.Failed)) break;
                    await Task.Delay(50);
                }
            }
            finally { stop.Cancel(); await first.StopAsync(CancellationToken.None); await second.StopAsync(CancellationToken.None); }
            await using var result = factory.Services.CreateAsyncScope(); var db = result.ServiceProvider.GetRequiredService<MediaDb>();
            Assert.Equal(6, await db.MediaAssets.CountAsync(x => ids.Contains(x.Id) && x.ProcessingStatus == ProcessingStatus.Completed)); Assert.InRange(peak, 1, 2);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    static async Task<int> CountPgrepAsync(string processName)
    {
        using var process = new Process { StartInfo = new ProcessStartInfo { FileName = "pgrep", RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false } };
        process.StartInfo.ArgumentList.Add("-x"); process.StartInfo.ArgumentList.Add(processName); process.Start(); var output = await process.StandardOutput.ReadToEndAsync(); await process.WaitForExitAsync(); return process.ExitCode == 0 ? output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length : 0;
    }

    [Fact]
    public async Task Worker_ffprobe_limit_rejects_completed_upload_before_transcode_and_releases_quota()
    {
        using var factory = new Round3cWorkerPolicyFactory();
        var root = Path.Combine(Path.GetTempPath(), "mabiz-round3c-policy-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var video = Path.Combine(root, "too-wide.mp4"); await RunToolAsync("ffmpeg", ["-y", "-f", "lavfi", "-i", "color=c=purple:s=320x240:r=12", "-t", "1", "-c:v", "libx264", "-pix_fmt", "yuv420p", video]);
            using var client = factory.CreateClient(); var tenant = "round3c-policy-" + Guid.NewGuid().ToString("N");
            var token = MabizMediaUploadTokenIssuer.Create("owner", tenant, "integration-test-signing-key-at-least-32-chars", "integration-issuer", "integration-audience", 1_000_000, ["video/mp4"], ["read", "upload", "manage"]);
            var bytes = await File.ReadAllBytesAsync(video);
            using var create = new HttpRequestMessage(HttpMethod.Post, "/api/v1/media/uploads") { Content = JsonContent.Create(new { fileName = "too-wide.mp4", length = bytes.Length, contentType = "video/mp4" }) }; create.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var created = await client.SendAsync(create); Assert.Equal(System.Net.HttpStatusCode.Created, created.StatusCode); var uploadId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            using var patch = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/media/uploads/{uploadId}") { Content = new ByteArrayContent(bytes) }; patch.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token); patch.Headers.Add("Upload-Offset", "0"); using var patched = await client.SendAsync(patch); Assert.Equal(System.Net.HttpStatusCode.OK, patched.StatusCode);
            using var complete = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/media/uploads/{uploadId}/complete"); complete.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token); using var completed = await client.SendAsync(complete); Assert.Equal(System.Net.HttpStatusCode.Accepted, completed.StatusCode); var mediaId = (await completed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            await RunWorkersAsync(factory, [mediaId]);
            await using var scope = factory.Services.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            var asset = await db.MediaAssets.SingleAsync(x => x.Id == mediaId); Assert.Equal(ProcessingStatus.Failed, asset.ProcessingStatus);
            var job = await db.MediaProcessingJobs.SingleAsync(x => x.MediaAssetId == mediaId); Assert.Equal("video_resolution_too_large", job.LastError);
            Assert.Contains(await db.MediaProcessingErrors.Where(x => x.MediaProcessingJobId == job.Id).Select(x => x.Message).ToListAsync(), x => x == "video_resolution_too_large");
            Assert.Empty(await db.MediaVariants.Where(x => x.MediaAssetId == mediaId && x.Name != "original").ToListAsync());
            var quota = await db.StoreQuotas.SingleAsync(x => x.TenantId == tenant); Assert.Equal(0, quota.UsedBytes); Assert.Equal(0, quota.UsedFiles);
            Assert.Equal(1, await db.OutboxEvents.CountAsync(x => x.EventType == "processing-failed" && x.PayloadJson.Contains(mediaId.ToString())));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task Processing_timeout_kills_ffmpeg_processes_records_one_failed_event_and_cleans_temporary_files()
    {
        using var factory = new Round3cTimeoutFactory();
        var root = Path.Combine(Path.GetTempPath(), "mabiz-round3c-timeout-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var input = Path.Combine(root, "slow.mp4"); await RunToolAsync("ffmpeg", ["-y", "-f", "lavfi", "-i", "testsrc2=size=1920x1080:rate=30", "-t", "12", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "28", "-pix_fmt", "yuv420p", input]);
            var id = await SeedVideoAsync(factory, input, "slow-timeout", "round3c-timeout-" + Guid.NewGuid().ToString("N")); await RunWorkersAsync(factory, [id]);
            await using var scope = factory.Services.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<MediaDb>(); var asset = await db.MediaAssets.SingleAsync(x => x.Id == id); var job = await db.MediaProcessingJobs.SingleAsync(x => x.MediaAssetId == id);
            Assert.Equal(ProcessingStatus.Failed, asset.ProcessingStatus); Assert.Contains(await db.MediaProcessingErrors.Where(x => x.MediaProcessingJobId == job.Id).Select(x => x.Message).ToListAsync(), x => x.Contains("timed out", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(1, await db.OutboxEvents.CountAsync(x => x.EventType == "processing-failed" && x.PayloadJson.Contains(id.ToString())));
            Assert.False(Directory.Exists(Path.Combine(Path.GetTempPath(), "mabiz-media", id.ToString("N")))); Assert.Equal(0, await CountPgrepAsync("ffmpeg")); Assert.Equal(0, await CountPgrepAsync("ffprobe"));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task Truncated_video_fails_without_completing_processing()
    {
        using var factory = new ManualWorkerFactory();
        var root = Path.Combine(Path.GetTempPath(), "mabiz-round3a-bad-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var valid = Path.Combine(root, "valid.mp4");
            await RunToolAsync("ffmpeg", ["-y", "-f", "lavfi", "-i", "testsrc=size=320x240:rate=12", "-t", "1", "-c:v", "libx264", "-pix_fmt", "yuv420p", valid]);
            var bytes = await File.ReadAllBytesAsync(valid);
            await File.WriteAllBytesAsync(valid, bytes[..Math.Max(16, bytes.Length / 20)]);
            var id = await SeedVideoAsync(factory, valid, "truncated", "round3a-bad-" + Guid.NewGuid().ToString("N"));
            await RunWorkersAsync(factory, [id]);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            var asset = await db.MediaAssets.Include(x => x.ProcessingSteps).SingleAsync(x => x.Id == id);
            Assert.Equal(ProcessingStatus.Failed, asset.ProcessingStatus);
            Assert.NotEmpty(await db.MediaProcessingErrors.Where(x => x.MediaProcessingJobId == db.MediaProcessingJobs.Where(j => j.MediaAssetId == id).Select(j => j.Id).Single()).ToListAsync());
            Assert.DoesNotContain(asset.ProcessingSteps, x => x.Status == ProcessingStepStatus.Completed && x.Step == "transcode-ladder");
            Assert.False(Directory.Exists(Path.Combine(Path.GetTempPath(), "mabiz-media", id.ToString("N"))));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    static async Task<Guid> SeedVideoAsync(MediaApiFactory factory, string file, string name, string tenant)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var id = Guid.NewGuid();
        var key = $"originals/round3a/{id:N}.mp4";
        await using (var input = File.OpenRead(file)) await storage.PutAsync(key, input, "video/mp4", CancellationToken.None);
        var asset = new MediaAsset { Id = id, TenantId = tenant, OwnerId = "test", OriginalFileName = name + ".mp4", DetectedMimeType = "video/mp4", Extension = ".mp4", FileSize = new FileInfo(file).Length, MediaType = MediaType.Video, OriginalStorageKey = key };
        db.MediaAssets.Add(asset); db.MediaProcessingJobs.Add(new MediaProcessingJob { MediaAssetId = id, CreatedAt = DateTimeOffset.UtcNow.AddDays(-500) });
        db.MediaProcessingSteps.AddRange(new[] { "validate", "hash", "scan", "transcode-ladder", "hls", "posters", "placeholders" }.Select(step => new MediaProcessingStep { MediaAssetId = id, Step = step }));
        await db.SaveChangesAsync();
        return id;
    }

    static async Task<Guid> SeedImageAsync(MediaApiFactory factory, string file, string name, string tenant)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var id = Guid.NewGuid(); var key = $"originals/round3a/{id:N}.png";
        await using (var input = File.OpenRead(file)) await storage.PutAsync(key, input, "image/png", CancellationToken.None);
        var asset = new MediaAsset { Id = id, TenantId = tenant, OwnerId = "test", OriginalFileName = name + ".png", DetectedMimeType = "image/png", Extension = ".png", FileSize = new FileInfo(file).Length, MediaType = MediaType.Image, OriginalStorageKey = key };
        db.MediaAssets.Add(asset); db.MediaProcessingJobs.Add(new MediaProcessingJob { MediaAssetId = id });
        db.MediaProcessingSteps.AddRange(new[] { "validate", "hash", "scan", "transcode-ladder", "hls", "posters", "placeholders" }.Select(step => new MediaProcessingStep { MediaAssetId = id, Step = step }));
        await db.SaveChangesAsync(); return id;
    }

    static async Task RunWorkersAsync(MediaApiFactory factory, IReadOnlyCollection<Guid> ids)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var worker = new ProcessingWorker(scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(), scope.ServiceProvider.GetRequiredService<IObjectStorage>(), scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ProcessingWorker>>());
        using var cts = new CancellationTokenSource();
        await worker.StartAsync(cts.Token);
        try
        {
            for (var i = 0; i < 300; i++)
            {
                await Task.Delay(100);
                await using var check = factory.Services.CreateAsyncScope();
                var db = check.ServiceProvider.GetRequiredService<MediaDb>();
                var states = await db.MediaAssets.Where(x => ids.Contains(x.Id)).Select(x => x.ProcessingStatus).ToListAsync();
                if (states.Count == ids.Count && states.All(x => x is ProcessingStatus.Completed or ProcessingStatus.Failed)) return;
            }
            throw new TimeoutException("Round 3a worker did not finish");
        }
        finally { cts.Cancel(); await worker.StopAsync(CancellationToken.None); }
    }

    static (int R, int G, int B) DecodeBlurHashAverage(string hash)
    {
        const string alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz#$%*+,-.:;=?@[]^_{|}~";
        int Decode83(int start, int count) { var value = 0; for (var i = 0; i < count; i++) value = value * 83 + alphabet.IndexOf(hash[start + i]); return value; }
        double SrgbToLinear(int value) { var c = value / 255d; return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4); }
        int LinearToSrgb(double value) { var c = Math.Clamp(value, 0, 1); return (int)Math.Round((c <= 0.0031308 ? c * 12.92 : 1.055 * Math.Pow(c, 1 / 2.4) - 0.055) * 255); }
        var size = Decode83(0, 1); var nx = size % 9 + 1; var ny = size / 9 + 1; var maximum = (Decode83(1, 1) + 1) / 166d; var factors = new (double R, double G, double B)[nx * ny];
        var dc = Decode83(2, 4); factors[0] = (SrgbToLinear(dc >> 16), SrgbToLinear((dc >> 8) & 255), SrgbToLinear(dc & 255));
        double Ac(int q) { var v = q - 9; return Math.Sign(v) * Math.Pow(Math.Abs(v) / 9d, 2) * maximum; }
        var offset = 6;
        for (var i = 1; i < factors.Length; i++) { var value = Decode83(offset, 2); offset += 2; factors[i] = (Ac(value / 361), Ac((value / 19) % 19), Ac(value % 19)); }
        double r = 0, g = 0, b = 0; const int width = 32, height = 32;
        for (var y = 0; y < height; y++) for (var x = 0; x < width; x++)
        {
            double pr = 0, pg = 0, pb = 0;
            for (var cy = 0; cy < ny; cy++) for (var cx = 0; cx < nx; cx++) { var basis = Math.Cos(Math.PI * cx * (x + 0.5) / width) * Math.Cos(Math.PI * cy * (y + 0.5) / height); var f = factors[cy * nx + cx]; pr += f.R * basis; pg += f.G * basis; pb += f.B * basis; }
            r += LinearToSrgb(pr); g += LinearToSrgb(pg); b += LinearToSrgb(pb);
        }
        return ((int)Math.Round(r / (width * height)), (int)Math.Round(g / (width * height)), (int)Math.Round(b / (width * height)));
    }

    static async Task<string> ReadTextAsync(IObjectStorage storage, string key)
    {
        await using var stream = await storage.OpenReadAsync(key, CancellationToken.None);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }

    static async Task<string> ProbeAsync(IObjectStorage storage, string key)
    {
        var file = Path.Combine(Path.GetTempPath(), "mabiz-round3a-probe-" + Guid.NewGuid().ToString("N"));
        try { await using (var source = await storage.OpenReadAsync(key, CancellationToken.None)) await using (var target = File.Create(file)) await source.CopyToAsync(target); return await RunToolAsync("ffprobe", ["-v", "error", "-show_entries", "format=format_name:stream=codec_type,width,height", "-of", "json", file]); }
        finally { try { File.Delete(file); } catch { } }
    }

    static async Task<string> RunToolAsync(string executable, IReadOnlyList<string> args)
    {
        using var process = new Process { StartInfo = new ProcessStartInfo { FileName = executable, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true } };
        foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
        process.Start(); var output = await process.StandardOutput.ReadToEndAsync(); var error = await process.StandardError.ReadToEndAsync(); await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new InvalidOperationException($"{executable} failed: {error}");
        return output;
    }
}

public sealed class Round3dStageFailureFactory(string ffmpegPath) : ManualWorkerFactory
{
    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?> { ["Processing:FfmpegPath"] = ffmpegPath }));
    }
}

public sealed class Round3cProcessingFactory : ManualWorkerFactory
{
    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?> { ["Processing:MaxConcurrentFfmpegProcesses"] = "2" }));
    }
}

public sealed class Round3cWorkerPolicyFactory : ManualWorkerFactory
{
    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?> { ["Processing:Video:MaxWidth"] = "160" }));
        builder.ConfigureTestServices(services => { services.RemoveAll<IMediaUploadValidator>(); services.AddSingleton<IMediaUploadValidator, AcceptVideoForTestValidator>(); services.RemoveAll<IMalwareScanner>(); services.AddSingleton<IMalwareScanner, AlwaysCleanScanner>(); });
    }
}

public sealed class AcceptVideoForTestValidator : IMediaUploadValidator
{
    public Task<UploadValidationResult> ValidateAsync(Stream content, string mimeType, long length, CancellationToken ct) => Task.FromResult(new UploadValidationResult(true, null, null, null, null, false, null, null));
}

public sealed class Round3cTimeoutFactory : ManualWorkerFactory
{
    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?> { ["Processing:TimeoutSeconds"] = "1" }));
    }
}

public sealed class Round3cLandscapePortraitFactory : ManualWorkerFactory
{
    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?> { ["Processing:Video:MaxHeight"] = "1920" }));
    }
}
