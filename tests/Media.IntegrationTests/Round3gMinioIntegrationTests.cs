using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Collections.Concurrent;
using Media.Application;
using Media.Domain;
using Media.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Xunit;

[Collection("Round3eMinioSharedResources")]
public sealed class Round3gMinioIntegrationTests
{
    const string SigningKey = "integration-test-signing-key-at-least-32-chars";
    const string Issuer = "integration-issuer";
    const string Audience = "integration-audience";

    [MinioFact]
    public async Task Full_resumable_upload_process_and_delivery_logs_exclude_secrets_and_file_payload()
    {
        var logs = new ConcurrentQueue<string>();
        using var factory = new Round3gLogCaptureMinioFactory(logs);
        using var client = factory.CreateClient();
        const string payloadMarker = "round3g-payload-secret-marker-764eaa";
        var path = await CreateVideoAsync(payloadMarker);
        try
        {
            var bytes = await File.ReadAllBytesAsync(path);
            Assert.Contains(payloadMarker, await File.ReadAllTextAsync(path + ".strings"));
            var token = Token("video/mp4", 16L * 1024 * 1024, "round3g-log-security-" + Guid.NewGuid().ToString("N"));
            using var create = new HttpRequestMessage(HttpMethod.Post, "/api/v1/media/uploads") { Content = JsonContent.Create(new { fileName = "round3g-logs.mp4", length = bytes.Length, contentType = "video/mp4" }) };
            create.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var created = await client.SendAsync(create);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var sessionId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            using var patch = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/media/uploads/{sessionId}") { Content = new ByteArrayContent(bytes) };
            patch.Content.Headers.ContentType = new MediaTypeHeaderValue("application/offset+octet-stream");
            patch.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token); patch.Headers.Add("Upload-Offset", "0");
            using var patched = await client.SendAsync(patch); Assert.Equal(HttpStatusCode.OK, patched.StatusCode);
            using var complete = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/media/uploads/{sessionId}/complete"); complete.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var accepted = await client.SendAsync(complete); Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
            var mediaId = (await accepted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            await RunWorkerUntilCompletedAsync(factory, mediaId);
            using var playback = await AuthorizedGetAsync(client, $"/api/v1/media/{mediaId}/playback", token); Assert.Equal(HttpStatusCode.OK, playback.StatusCode);
            using var signed = await AuthorizedGetAsync(client, $"/api/v1/media/{mediaId}/signed-url?variant=mp4", token); Assert.Equal(HttpStatusCode.OK, signed.StatusCode);
            var signedUrl = (await signed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("url").GetString()!;
            var query = new Uri(signedUrl, UriKind.RelativeOrAbsolute).IsAbsoluteUri ? new Uri(signedUrl).Query : signedUrl[signedUrl.IndexOf('?')..];
            using var delivered = await AuthorizedGetAsync(client, signedUrl, token); Assert.Equal(HttpStatusCode.OK, delivered.StatusCode);
            Assert.NotEmpty(await delivered.Content.ReadAsByteArrayAsync());
            var captured = string.Join("\n", logs);
            Assert.DoesNotContain(token, captured, StringComparison.Ordinal);
            Assert.DoesNotContain("Bearer " + token, captured, StringComparison.Ordinal);
            Assert.DoesNotContain(SigningKey, captured, StringComparison.Ordinal);
            Assert.DoesNotContain("delivery-signing-secret-at-least-32-chars", captured, StringComparison.Ordinal);
            Assert.DoesNotContain(Environment.GetEnvironmentVariable("MINIO_TEST_SECRET_KEY") ?? "round3e-secret-test-password", captured, StringComparison.Ordinal);
            Assert.DoesNotContain(query, captured, StringComparison.Ordinal);
            Assert.DoesNotContain("Authorization", captured, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(payloadMarker, captured, StringComparison.Ordinal);
            Assert.DoesNotContain(Convert.ToBase64String(bytes), captured, StringComparison.Ordinal);
        }
        finally { try { File.Delete(path); File.Delete(path + ".strings"); } catch { } }
    }

    [MinioFact]
    public async Task Real_minio_resumable_video_worker_and_every_variant_roundtrip()
    {
        using var factory = new Round3eMinioFactory();
        using var client = factory.CreateClient();
        var path = await CreateVideoAsync();
        try
        {
            var bytes = await File.ReadAllBytesAsync(path);
            var token = Token("video/mp4", 16L * 1024 * 1024, "round3g-resumable-" + Guid.NewGuid().ToString("N"));
            using var create = new HttpRequestMessage(HttpMethod.Post, "/api/v1/media/uploads")
            {
                Content = JsonContent.Create(new { fileName = "round3g.mp4", length = bytes.Length, contentType = "video/mp4" })
            };
            create.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var created = await client.SendAsync(create);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var sessionId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

            using var patch = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/media/uploads/{sessionId}")
            {
                Content = new ByteArrayContent(bytes)
            };
            patch.Content.Headers.ContentType = new MediaTypeHeaderValue("application/offset+octet-stream");
            patch.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            patch.Headers.Add("Upload-Offset", "0");
            using var patched = await client.SendAsync(patch);
            Assert.Equal(HttpStatusCode.OK, patched.StatusCode);
            Assert.Equal(bytes.Length, (await patched.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("offset").GetInt64());

            using var complete = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/media/uploads/{sessionId}/complete");
            complete.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var accepted = await client.SendAsync(complete);
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
            var mediaId = (await accepted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

            await RunWorkerUntilCompletedAsync(factory, mediaId);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            var asset = await db.MediaAssets.AsNoTracking().Include(x => x.Variants).SingleAsync(x => x.Id == mediaId);
            Assert.Equal(ProcessingStatus.Completed, asset.ProcessingStatus);
            var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
            Assert.Equal("s3", storage.ProviderName);
            Assert.True(await storage.ExistsAsync(asset.OriginalStorageKey, CancellationToken.None));
            Assert.NotEmpty(asset.Variants);
            foreach (var variant in asset.Variants)
            {
                Assert.True(await storage.ExistsAsync(variant.StorageKey, CancellationToken.None));
                using var response = await AuthorizedGetAsync(client, $"/api/v1/media/{mediaId}/variants/{Uri.EscapeDataString(variant.Name)}", token);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(variant.ContentType, response.Content.Headers.ContentType?.MediaType);
                Assert.True((await response.Content.ReadAsByteArrayAsync()).Length > 0);
                Assert.True(response.Headers.Contains("ETag"));
                if (variant.Name == "mp4") Assert.Contains("bytes", response.Headers.GetValues("Accept-Ranges"));
            }

            using var playback = await AuthorizedGetAsync(client, $"/api/v1/media/{mediaId}/playback", token);
            Assert.Equal(HttpStatusCode.OK, playback.StatusCode);
            var playbackJson = await playback.Content.ReadFromJsonAsync<JsonElement>();
            Assert.NotNull(playbackJson.GetProperty("hlsMasterUrl").GetString());
            using var master = await AuthorizedGetAsync(client, $"/api/v1/media/{mediaId}/hls/master.m3u8", token);
            Assert.Equal(HttpStatusCode.OK, master.StatusCode);
            Assert.Contains("#EXTM3U", await master.Content.ReadAsStringAsync());
            using var playlist = await AuthorizedGetAsync(client, $"/api/v1/media/{mediaId}/hls/360p/index.m3u8", token);
            Assert.Equal(HttpStatusCode.OK, playlist.StatusCode);
            var playlistText = await playlist.Content.ReadAsStringAsync();
            Assert.Contains("#EXTM3U", playlistText);
            using var segment = await AuthorizedGetAsync(client, $"/api/v1/media/{mediaId}/hls/360p/segment-00000.ts", token);
            Assert.Equal(HttpStatusCode.OK, segment.StatusCode);
            Assert.NotEmpty(await segment.Content.ReadAsByteArrayAsync());
        }
        finally { try { File.Delete(path); } catch { } }
    }

    [MinioFact]
    public async Task Missing_original_variant_playlist_and_segment_return_standard_404_without_changing_rows()
    {
        var logs = new ConcurrentQueue<string>();
        using var factory = new Round3gLogCaptureMinioFactory(logs);
        using var client = factory.CreateClient();
        var tenant = "round3g-missing-" + Guid.NewGuid().ToString("N");
        var token = Token("image/png", 1024 * 1024, tenant);
        var missingId = Guid.NewGuid();
        var controlId = Guid.NewGuid();
        var missingOriginalKey = "round3g-missing/original-" + missingId.ToString("N");
        var existingOriginalKey = "round3g-positive/original-" + controlId.ToString("N");
        var missingVariantKey = "round3g-missing/variant-" + missingId.ToString("N");
        var existingVariantKey = "round3g-positive/variant-" + controlId.ToString("N");
        var missingPlaylistKey = "round3g-missing/playlist-" + missingId.ToString("N");
        var existingPlaylistKey = "round3g-positive/playlist-" + controlId.ToString("N");
        var segmentMissingId = Guid.NewGuid();
        var segmentControlId = Guid.NewGuid();
        byte[] payload = [0x4d, 0x41, 0x42, 0x49, 0x5a];

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
            foreach (var pair in new[] { (existingOriginalKey, "application/octet-stream"), (existingVariantKey, "application/octet-stream"), (existingPlaylistKey, "application/vnd.apple.mpegurl"), ($"hls/{segmentControlId:N}/360p/segment-00000.ts", "video/mp2t") })
                await storage.PutAsync(pair.Item1, new MemoryStream(payload), pair.Item2, CancellationToken.None);
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            foreach (var (id, original) in new[] { (missingId, missingOriginalKey), (controlId, existingOriginalKey), (segmentMissingId, "round3g-missing/segment-original"), (segmentControlId, "round3g-positive/segment-original") })
            {
                db.MediaAssets.Add(new MediaAsset { Id = id, TenantId = tenant, OwnerId = "owner", StorageProvider = "s3", OriginalFileName = "round3g.bin", DetectedMimeType = "application/octet-stream", FileSize = payload.Length, OriginalStorageKey = original, IsPublic = true, MediaType = MediaType.Video, ProcessingStatus = ProcessingStatus.Completed });
            }
            db.MediaVariants.AddRange(
                new MediaVariant { MediaAssetId = missingId, Name = "variant", ContentType = "application/octet-stream", Size = payload.Length, StorageKey = missingVariantKey },
                new MediaVariant { MediaAssetId = controlId, Name = "variant", ContentType = "application/octet-stream", Size = payload.Length, StorageKey = existingVariantKey },
                new MediaVariant { MediaAssetId = missingId, Name = "hls-master", ContentType = "application/vnd.apple.mpegurl", Size = payload.Length, StorageKey = missingPlaylistKey },
                new MediaVariant { MediaAssetId = controlId, Name = "hls-master", ContentType = "application/vnd.apple.mpegurl", Size = payload.Length, StorageKey = existingPlaylistKey },
                new MediaVariant { MediaAssetId = segmentMissingId, Name = "hls-360p", ContentType = "video/mp2t", Size = payload.Length, StorageKey = "unused" },
                new MediaVariant { MediaAssetId = segmentControlId, Name = "hls-360p", ContentType = "video/mp2t", Size = payload.Length, StorageKey = "unused" });
            await db.SaveChangesAsync();
        }

        using (var response = await AuthorizedGetAsync(client, $"/api/v1/media/{controlId}/variants/variant", token)) Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using (var response = await AuthorizedGetAsync(client, $"/api/v1/media/{controlId}/hls/master.m3u8", token)) Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using (var response = await AuthorizedGetAsync(client, $"/api/v1/media/{segmentControlId}/hls/360p/segment-00000.ts", token)) Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var existingSigned = await SignedUrlAsync(client, controlId, "original", token);
        using (var response = await AuthorizedGetAsync(client, existingSigned, token)) Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var countBefore = RuntimeCounters.MissingStorageObjects;
        using (var response = await AuthorizedGetAsync(client, $"/api/v1/media/{missingId}/variants/variant", token)) await AssertStandardMissingAsync(response);
        using (var response = await AuthorizedGetAsync(client, $"/api/v1/media/{missingId}/hls/master.m3u8", token)) await AssertStandardMissingAsync(response);
        using (var response = await AuthorizedGetAsync(client, $"/api/v1/media/{segmentMissingId}/hls/360p/segment-00000.ts", token)) await AssertStandardMissingAsync(response);
        var missingSigned = await SignedUrlAsync(client, missingId, "original", token);
        using (var response = await AuthorizedGetAsync(client, missingSigned, token)) await AssertStandardMissingAsync(response);
        Assert.Equal(countBefore + 4, RuntimeCounters.MissingStorageObjects);
        Assert.Equal(4, logs.Count(x => x.Contains("Warning", StringComparison.Ordinal) && x.Contains("delivery_storage_object_missing", StringComparison.Ordinal)));
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            var after = await db.MediaAssets.AsNoTracking().SingleAsync(x => x.Id == missingId);
            Assert.Equal(missingOriginalKey, after.OriginalStorageKey);
            Assert.Equal(ProcessingStatus.Completed, after.ProcessingStatus);
            Assert.Equal(2, await db.MediaVariants.CountAsync(x => x.MediaAssetId == missingId));
            var segmentAfter = await db.MediaAssets.AsNoTracking().SingleAsync(x => x.Id == segmentMissingId);
            Assert.Equal("round3g-missing/segment-original", segmentAfter.OriginalStorageKey);
            Assert.Equal(ProcessingStatus.Completed, segmentAfter.ProcessingStatus);
            Assert.Equal(1, await db.MediaVariants.CountAsync(x => x.MediaAssetId == segmentMissingId));
        }
    }

    [Fact]
    public async Task Signed_delivery_accepts_previous_key_and_rejects_unknown_signature()
    {
        using var factory = new Round3gDeliveryRotationFactory();
        using var client = factory.CreateClient();
        var tenant = "round3g-rotation-" + Guid.NewGuid().ToString("N");
        var token = Token("image/png", 1024, tenant);
        var id = Guid.NewGuid();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
            await storage.PutAsync("round3g-signed/original", new MemoryStream([1, 2, 3]), "application/octet-stream", CancellationToken.None);
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            db.MediaAssets.Add(new MediaAsset { Id = id, TenantId = tenant, OwnerId = "owner", OriginalFileName = "signed.bin", DetectedMimeType = "application/octet-stream", FileSize = 3, OriginalStorageKey = "round3g-signed/original", IsPublic = true });
            await db.SaveChangesAsync();
        }
        var expiry = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
        var path = $"/api/v1/media/download/{id}/original";
        var oldSig = Sign(path, expiry, "previous-delivery-signing-secret-at-least-32-characters");
        using var oldResponse = await AuthorizedGetAsync(client, $"{path}?expires={expiry}&signature={oldSig}", token);
        Assert.Equal(HttpStatusCode.OK, oldResponse.StatusCode);
        Assert.Equal(new byte[] { 1, 2, 3 }, await oldResponse.Content.ReadAsByteArrayAsync());
        using var unknown = await AuthorizedGetAsync(client, $"{path}?expires={expiry}&signature={Sign(path, expiry, "unknown-signing-secret-at-least-32-characters")}", token);
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
    }

    static async Task<string> SignedUrlAsync(HttpClient client, Guid id, string variant, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/media/{id}/signed-url?variant={variant}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("url").GetString()!;
    }

    static async Task AssertStandardMissingAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("not_found", body.GetProperty("error").GetString());
    }

    static async Task<HttpResponseMessage> AuthorizedGetAsync(HttpClient client, string path, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await client.SendAsync(request);
    }

    static async Task RunWorkerUntilCompletedAsync(Round3eMinioFactory factory, Guid mediaId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var worker = new ProcessingWorker(scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(), scope.ServiceProvider.GetRequiredService<IObjectStorage>(), scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ProcessingWorker>>());
        using var stop = new CancellationTokenSource();
        await worker.StartAsync(stop.Token);
        try
        {
            var until = DateTimeOffset.UtcNow.AddMinutes(3);
            while (DateTimeOffset.UtcNow < until)
            {
                await using var check = factory.Services.CreateAsyncScope();
                var db = check.ServiceProvider.GetRequiredService<MediaDb>();
                var state = await db.MediaAssets.Where(x => x.Id == mediaId).Select(x => x.ProcessingStatus).SingleAsync();
                if (state == ProcessingStatus.Completed) return;
                if (state == ProcessingStatus.Failed) throw new InvalidOperationException("Real MinIO worker reported Failed.");
                await Task.Delay(250);
            }
            throw new TimeoutException("Real MinIO worker did not reach Completed.");
        }
        finally { stop.Cancel(); await worker.StopAsync(CancellationToken.None); }
    }

    static async Task<string> CreateVideoAsync(string? payloadMarker = null)
    {
        var path = Path.Combine(Path.GetTempPath(), "round3g-resumable-" + Guid.NewGuid().ToString("N") + ".mp4");
        var start = new ProcessStartInfo { FileName = "ffmpeg", RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in new[] { "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=24", "-t", "5", "-an", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-movflags", "+faststart" }) start.ArgumentList.Add(argument);
        if (payloadMarker is not null) { start.ArgumentList.Add("-metadata"); start.ArgumentList.Add("comment=" + payloadMarker); }
        start.ArgumentList.Add("-y"); start.ArgumentList.Add(path);
        using var process = Process.Start(start);
        if (process is null) throw new InvalidOperationException("Could not start ffmpeg.");
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new InvalidOperationException(await process.StandardError.ReadToEndAsync());
        if (payloadMarker is not null)
        {
            using var strings = Process.Start(new ProcessStartInfo { FileName = "strings", ArgumentList = { path }, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false });
            if (strings is null) throw new InvalidOperationException("Could not start strings.");
            await File.WriteAllTextAsync(path + ".strings", await strings.StandardOutput.ReadToEndAsync());
            await strings.WaitForExitAsync();
        }
        return path;
    }

    static string Token(string type, long maxBytes, string tenant)
    {
        var claims = new List<Claim> { new(JwtRegisteredClaimNames.Sub, "owner"), new("biz", tenant), new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")), new("maxBytes", maxBytes.ToString()), new("types", type), new(JwtRegisteredClaimNames.Iat, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString()) };
        claims.AddRange(new[] { "upload", "read", "manage" }.Select(x => new Claim("scope", x)));
        var credentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey)), SecurityAlgorithms.HmacSha256);
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(Issuer, Audience, claims, DateTime.UtcNow, DateTime.UtcNow.AddMinutes(10), credentials));
    }

    static string Sign(string path, long expires, string secret)
    {
        using var hmac = new System.Security.Cryptography.HMACSHA256(Encoding.UTF8.GetBytes(secret));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes($"{path}|{expires}"))).ToLowerInvariant();
    }
}

public sealed class Round3gLogCaptureMinioFactory(ConcurrentQueue<string> logs) : Round3eMinioFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureLogging(logging => logging.AddProvider(new Round3gCapturingLoggerProvider(logs)));
    }
}

public sealed class Round3gCapturingLoggerProvider(ConcurrentQueue<string> logs) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new Round3gCapturingLogger(categoryName, logs);
    public void Dispose() { }
    sealed class Round3gCapturingLogger(string categoryName, ConcurrentQueue<string> logs) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) logs.Enqueue($"{categoryName} {logLevel} {formatter(state, exception)} {exception?.GetType().Name}");
        }
    }
}

public sealed class Round3gDeliveryRotationFactory : MediaApiFactory
{
    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Delivery:PreviousSigningSecret"] = "previous-delivery-signing-secret-at-least-32-characters"
        }));
    }
}
