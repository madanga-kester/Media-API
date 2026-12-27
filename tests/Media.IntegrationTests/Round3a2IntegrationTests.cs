using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using Media.Application;
using Media.Domain;
using Media.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Xunit;

public sealed class Round3a2IntegrationTests
{
    private const string Key = "integration-test-signing-key-at-least-32-chars";
    private const string Issuer = "integration-issuer";
    private const string Audience = "integration-audience";

    [Fact]
    public async Task Private_delivery_is_scoped_and_public_delivery_has_no_token_requirement()
    {
        using var factory = new MediaApiFactory();
        var client = factory.CreateClient();
        var privateAsset = await SeedReadyVideoAsync(factory, "round3a2-private", false);
        var publicAsset = await SeedReadyVideoAsync(factory, "round3a2-public", true);

        using var ownerPlayback = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{privateAsset}/playback", Token("round3a2-private", ["read"]));
        Assert.Equal(HttpStatusCode.OK, ownerPlayback.StatusCode);
        using var ownerPosters = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{privateAsset}/posters", Token("round3a2-private", ["read"]));
        Assert.Equal(HttpStatusCode.OK, ownerPosters.StatusCode);
        using var ownerMaster = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{privateAsset}/hls/master.m3u8", Token("round3a2-private", ["read"]));
        Assert.Equal(HttpStatusCode.OK, ownerMaster.StatusCode);

        foreach (var path in new[] { $"/api/v1/media/{privateAsset}/playback", $"/api/v1/media/{privateAsset}/posters", $"/api/v1/media/{privateAsset}/hls/master.m3u8" })
        {
            using var other = await SendAsync(client, HttpMethod.Get, path, Token("round3a2-other", ["read"]));
            Assert.True(other.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound, $"{path}: {other.StatusCode}");
            using var noScope = await SendAsync(client, HttpMethod.Get, path, Token("round3a2-private", ["upload"]));
            Assert.True(noScope.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound, $"{path}: {noScope.StatusCode}");
        }

        foreach (var path in new[] { $"/api/v1/media/{publicAsset}/playback", $"/api/v1/media/{publicAsset}/posters", $"/api/v1/media/{publicAsset}/posters/poster-1", $"/api/v1/media/{publicAsset}/hls/master.m3u8" })
        {
            using var publicResponse = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, publicResponse.StatusCode);
        }
    }

    [Fact]
    public async Task Traversal_and_cross_asset_names_never_escape_storage_prefixes()
    {
        using var factory = new MediaApiFactory();
        var client = factory.CreateClient();
        var id = await SeedReadyVideoAsync(factory, "round3a2-traversal", false);
        var other = await SeedReadyVideoAsync(factory, "round3a2-other", false);
        var token = Token("round3a2-traversal", ["read", "manage"]);
        var names = new[] { "../poster-1", "..\\poster-1", "%2e%2e%2fposter-1", "%252e%252e%252fposter-1", "/etc/passwd", "poster-99", "poster-1.jpg" };
        foreach (var name in names)
        {
            using var poster = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{id}/posters/{name}", token);
            Assert.True(poster.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound, $"poster {name}: {poster.StatusCode}");
            using var download = await client.GetAsync($"/api/v1/media/{id}/download/{Uri.EscapeDataString(name)}?expires=4102444800&signature=bad");
            Assert.True(download.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest or HttpStatusCode.NotFound, $"download {name}: {download.StatusCode}");
        }
        foreach (var name in names)
        {
            using var hls = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{id}/hls/{name}/segment-00000.ts", token);
            Assert.True(hls.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound, $"hls {name}: {hls.StatusCode}");
        }
        using var crossAssetPoster = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{id}/posters/poster-1", Token("round3a2-other", ["read"]));
        Assert.True(crossAssetPoster.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound);
        Assert.NotEqual(other, id);
    }

    [Fact]
    public async Task Cover_changes_default_and_rejects_unknown_or_cross_asset_posters()
    {
        using var factory = new MediaApiFactory();
        var client = factory.CreateClient();
        var id = await SeedReadyVideoAsync(factory, "round3a2-cover", false);
        var other = await SeedReadyVideoAsync(factory, "round3a2-cover-other", false, new[] { "poster-9", "poster-10", "poster-11" });
        var manage = Token("round3a2-cover", ["read", "manage"]);
        using var positive = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/media/{id}/cover") { Content = JsonContent.Create(new { posterName = "poster-2" }) };
        positive.Headers.Authorization = new AuthenticationHeaderValue("Bearer", manage);
        using var changed = await client.SendAsync(positive);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        using var playback = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{id}/playback", manage);
        Assert.Contains("posters/default", await playback.Content.ReadAsStringAsync());
        foreach (var name in new[] { "poster-99", "poster-9" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/media/{id}/cover") { Content = JsonContent.Create(new { posterName = name }) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", manage);
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("poster_not_found", await response.Content.ReadAsStringAsync());
        }
        using var noManage = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/media/{other}/cover") { Content = JsonContent.Create(new { posterName = "poster-1" }) };
        noManage.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token("round3a2-cover", ["read"]));
        using var forbidden = await client.SendAsync(noManage);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    [Fact]
    public async Task Custom_cover_media_id_requires_same_business_and_manage_scope()
    {
        using var factory = new MediaApiFactory();
        var client = factory.CreateClient();
        var video = await SeedReadyVideoAsync(factory, "round3b-cover", false);
        var sameBusinessImage = await SeedCoverImageAsync(factory, "round3b-cover");
        var otherBusinessImage = await SeedCoverImageAsync(factory, "round3b-cover-other");
        using var valid = await SendJsonAsync(client, $"/api/v1/media/{video}/cover", new { mediaId = sameBusinessImage }, Token("round3b-cover", ["read", "manage"]));
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
        using var poster = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{video}/posters/default", Token("round3b-cover", ["read"]));
        Assert.Equal(HttpStatusCode.OK, poster.StatusCode);
        Assert.Equal(new byte[] { 0xff, 0xd8, 0xff, 0xd9 }, await poster.Content.ReadAsByteArrayAsync());
        using var foreign = await SendJsonAsync(client, $"/api/v1/media/{video}/cover", new { mediaId = otherBusinessImage }, Token("round3b-cover", ["read", "manage"]));
        Assert.Equal(HttpStatusCode.BadRequest, foreign.StatusCode);
        using var noScope = await SendJsonAsync(client, $"/api/v1/media/{video}/cover", new { mediaId = sameBusinessImage }, Token("round3b-cover", ["read"]));
        Assert.Equal(HttpStatusCode.Forbidden, noScope.StatusCode);
        using var positiveControl = await SendJsonAsync(client, $"/api/v1/media/{video}/cover", new { posterName = "poster-1" }, Token("round3b-cover", ["read", "manage"]));
        Assert.Equal(HttpStatusCode.OK, positiveControl.StatusCode);
    }

    private static async Task<Guid> SeedCoverImageAsync(MediaApiFactory factory, string tenant)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
        var id = Guid.NewGuid();
        var key = $"originals/round3b-cover/{id:N}.jpg";
        await storage.PutAsync(key, new MemoryStream(new byte[] { 0xff, 0xd8, 0xff, 0xd9 }), "image/jpeg", default);
        db.MediaAssets.Add(new MediaAsset { Id = id, TenantId = tenant, OwnerId = "owner", OriginalFileName = "cover.jpg", DetectedMimeType = "image/jpeg", Extension = ".jpg", FileSize = 4, MediaType = MediaType.Image, OriginalStorageKey = key, ProcessingStatus = ProcessingStatus.Completed });
        await db.SaveChangesAsync();
        return id;
    }

    private static async Task<HttpResponseMessage> SendJsonAsync(HttpClient client, string path, object body, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await client.SendAsync(request);
    }

    [Fact]
    public async Task Signed_download_works_and_rejects_expired_or_tampered_urls()
    {
        using var factory = new MediaApiFactory();
        var client = factory.CreateClient();
        var id = await SeedReadyVideoAsync(factory, "round3a2-signed", false);
        var token = Token("round3a2-signed", ["read"]);
        using var signed = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{id}/signed-url?variant=mp4&seconds=300", token);
        Assert.Equal(HttpStatusCode.OK, signed.StatusCode);
        var signedBody = await signed.Content.ReadFromJsonAsync<SignedUrlResponse>();
        Assert.NotNull(signedBody);
        using var valid = await SendAsync(client, HttpMethod.Get, new Uri(signedBody!.Url, UriKind.Relative).ToString(), token);
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
        var tampered = signedBody.Url.Replace("signature=", "signature=00", StringComparison.Ordinal);
        using var bad = await SendAsync(client, HttpMethod.Get, new Uri(tampered, UriKind.Relative).ToString(), token);
        Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);
        var expiredPath = $"/api/v1/media/download/{id}/mp4?expires=1&signature=bad";
        using var expired = await SendAsync(client, HttpMethod.Get, expiredPath, token);
        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
    }

    [Fact]
    public async Task Exif_orientation_is_applied_and_generated_image_variants_have_no_metadata()
    {
        using var factory = new ManualWorkerFactory();
        var root = Path.Combine(Path.GetTempPath(), "mabiz-round3a2-exif-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var image = Path.Combine(root, "oriented.jpg");
            await RunToolAsync("python3", ["-c", "from PIL import Image,ImageDraw; import sys; im=Image.new('RGB',(40,20),'red'); ImageDraw.Draw(im).rectangle((0,0,9,19),fill='blue'); ex=Image.Exif(); ex[274]=6; ex[34853]={1:'N',3:'E'}; im.save(sys.argv[1],exif=ex)", image]);
            var id = Guid.NewGuid(); var key = $"originals/round3a2/{id:N}.jpg";
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>(); await using var source = File.OpenRead(image); await storage.PutAsync(key, source, "image/jpeg", default);
                var db = scope.ServiceProvider.GetRequiredService<MediaDb>(); var asset = new MediaAsset { Id = id, TenantId = "round3a2-exif-" + Guid.NewGuid().ToString("N"), OwnerId = "owner", OriginalFileName = "oriented.jpg", DetectedMimeType = "image/jpeg", Extension = ".jpg", FileSize = new FileInfo(image).Length, MediaType = MediaType.Image, OriginalStorageKey = key }; db.MediaAssets.Add(asset); db.MediaProcessingJobs.Add(new MediaProcessingJob { MediaAssetId = id, MediaAsset = asset }); await db.SaveChangesAsync();
            }
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var worker = new ProcessingWorker(scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(), scope.ServiceProvider.GetRequiredService<IObjectStorage>(), scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ProcessingWorker>>()); using var cts = new CancellationTokenSource(); await worker.StartAsync(cts.Token); try { for (var i = 0; i < 600; i++) { await Task.Delay(100); await using var check = factory.Services.CreateAsyncScope(); var status = await check.ServiceProvider.GetRequiredService<MediaDb>().MediaAssets.Where(x => x.Id == id).Select(x => x.ProcessingStatus).SingleAsync(); if (status is ProcessingStatus.Completed or ProcessingStatus.Failed) break; } } finally { cts.Cancel(); await worker.StopAsync(default); }
            }
            await using var resultScope = factory.Services.CreateAsyncScope(); var resultDb = resultScope.ServiceProvider.GetRequiredService<MediaDb>(); var result = await resultDb.MediaAssets.Include(x => x.Variants).SingleAsync(x => x.Id == id); var lastError = await resultDb.MediaProcessingJobs.Where(x => x.MediaAssetId == id).Select(x => x.LastError).SingleOrDefaultAsync(); Assert.True(result.ProcessingStatus == ProcessingStatus.Completed, $"Processing ended as {result.ProcessingStatus}: {lastError}"); Assert.Equal(20, result.Width); Assert.Equal(40, result.Height);
            var storageResult = resultScope.ServiceProvider.GetRequiredService<IObjectStorage>(); foreach (var variant in result.Variants.Where(x => x.Name != "original")) { var probe = await ReadProbeAsync(storageResult, variant.StorageKey); Assert.DoesNotContain("Orientation", probe, StringComparison.OrdinalIgnoreCase); Assert.DoesNotContain("GPS", probe, StringComparison.OrdinalIgnoreCase); }
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task Invalid_video_rules_are_rejected_before_asset_creation_and_release_quota()
    {
        using var factory = new PolicyFactory();
        var client = factory.CreateClient();
        var cases = new[]
        {
            ("long", new string[] { "-f", "lavfi", "-i", "color=c=black:s=160x90:r=1", "-t", "100", "-c:v", "libx264", "-pix_fmt", "yuv420p" }, "video_too_long"),
            ("large", new string[] { "-f", "lavfi", "-i", "color=c=black:s=2000x1200:r=1", "-t", "1", "-c:v", "libx264", "-pix_fmt", "yuv420p" }, "video_resolution_too_large"),
            ("ratio", new string[] { "-f", "lavfi", "-i", "color=c=black:s=100x100:r=1", "-t", "1", "-c:v", "libx264", "-pix_fmt", "yuv420p" }, "video_aspect_not_allowed")
        };
        foreach (var item in cases)
        {
            var root = Path.Combine(Path.GetTempPath(), "mabiz-round3a2-rule-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
            try
            {
                var file = Path.Combine(root, item.Item1 + ".mp4");
                var args = new List<string> { "-y" }; args.AddRange(item.Item2); args.Add(file); await RunToolAsync("ffmpeg", args);
                var bytes = await File.ReadAllBytesAsync(file); var tenant = "round3a2-" + item.Item1 + "-" + Guid.NewGuid().ToString("N");
                var quotaBefore = await GetQuotaAsync(client, tenant);
                using var response = await UploadAndCompleteAsync(client, tenant, item.Item1 + ".mp4", bytes, "video/mp4");
                var completionBody = await response.Content.ReadAsStringAsync();
                Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{item.Item1} expected BadRequest but got {(int)response.StatusCode}: {completionBody}");
                Assert.Contains(item.Item3, completionBody);
                var quotaAfter = await GetQuotaAsync(client, tenant);
                Assert.Equal(quotaBefore.usedFiles, quotaAfter.usedFiles);
                Assert.Equal(quotaBefore.usedBytes, quotaAfter.usedBytes);
                await using var scope = factory.Services.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
                Assert.False(await db.MediaAssets.AnyAsync(x => x.TenantId == tenant));
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }
    }

    [Fact]
    public async Task Signature_mismatch_is_rejected_and_does_not_reserve_quota()
    {
        using var factory = new CleanMediaApiFactory();
        var client = factory.CreateClient();
        var tenant = "round3a2-hostile-" + Guid.NewGuid().ToString("N");
        var bytes = Encoding.ASCII.GetBytes("this is not an mp4");
        var before = await GetQuotaAsync(client, tenant);
        using var response = await UploadAndCompleteAsync(client, tenant, "hostile.mp4", bytes, "video/mp4");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var after = await GetQuotaAsync(client, tenant);
        Assert.Equal(before.usedFiles, after.usedFiles);
        Assert.Equal(before.usedBytes, after.usedBytes);
        await using var scope = factory.Services.CreateAsyncScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<MediaDb>().MediaAssets.AnyAsync(x => x.TenantId == tenant));
    }

    [Fact]
    public async Task Local_storage_rejects_every_path_escape_form()
    {
        var root = Path.Combine(Path.GetTempPath(), "mabiz-round3a2-storage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var storage = new LocalObjectStorage(Microsoft.Extensions.Options.Options.Create(new StorageOptions { RootPath = root }));
            foreach (var key in new[] { "../outside", "..\\outside", "/tmp/outside", "a/../../outside" })
                await Assert.ThrowsAnyAsync<Exception>(() => storage.PutAsync(key, new MemoryStream([1]), "application/octet-stream", default));
            await storage.PutAsync("asset/file", new MemoryStream([1]), "application/octet-stream", default);
            Assert.True(await storage.ExistsAsync("asset/file", default));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    private static async Task<Guid> SeedReadyVideoAsync(MediaApiFactory factory, string tenant, bool isPublic, string[]? requestedPosterKeys = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
        var id = Guid.NewGuid();
        var masterKey = $"hls/{id:N}/master.m3u8";
        var mp4Key = $"variants/{id:N}/mp4.mp4";
        var posterKeys = requestedPosterKeys ?? new[] { "poster-1", "poster-2", "poster-3" };
        await storage.PutAsync(masterKey, new MemoryStream(Encoding.ASCII.GetBytes("#EXTM3U\n360p/index.m3u8\n")), "application/vnd.apple.mpegurl", default);
        await storage.PutAsync($"hls/{id:N}/360p/index.m3u8", new MemoryStream(Encoding.ASCII.GetBytes("#EXTM3U\n#EXTINF:1,\nsegment-00000.ts\n")), "application/vnd.apple.mpegurl", default);
        await storage.PutAsync($"hls/{id:N}/360p/segment-00000.ts", new MemoryStream([0, 1, 2]), "video/mp2t", default);
        await storage.PutAsync(mp4Key, new MemoryStream([0, 1, 2]), "video/mp4", default);
        foreach (var poster in posterKeys) await storage.PutAsync($"posters/{id:N}/{poster}.jpg", new MemoryStream([0xff, 0xd8, 0xff, 0xd9]), "image/jpeg", default);
        var asset = new MediaAsset { Id = id, TenantId = tenant, OwnerId = "owner", OriginalFileName = "clip.mp4", DetectedMimeType = "video/mp4", Extension = ".mp4", FileSize = 3, MediaType = MediaType.Video, OriginalStorageKey = mp4Key, ProcessingStatus = ProcessingStatus.Completed, Width = 320, Height = 180, DurationSeconds = 1, AspectRatio = "1.778", HlsMasterStorageKey = masterKey, DefaultPosterStorageKey = "poster-1", PosterKeysJson = System.Text.Json.JsonSerializer.Serialize(posterKeys), IsPublic = isPublic };
        db.MediaAssets.Add(asset);
        db.MediaVariants.AddRange(new MediaVariant { MediaAssetId = id, Name = "hls-master", ContentType = "application/vnd.apple.mpegurl", Size = 24, StorageKey = masterKey }, new MediaVariant { MediaAssetId = id, Name = "hls-360p", ContentType = "application/vnd.apple.mpegurl", Size = 50, StorageKey = $"hls/{id:N}/360p/index.m3u8" }, new MediaVariant { MediaAssetId = id, Name = "mp4", ContentType = "video/mp4", Size = 3, StorageKey = mp4Key });
        foreach (var poster in posterKeys) db.MediaVariants.Add(new MediaVariant { MediaAssetId = id, Name = poster, ContentType = "image/jpeg", Size = 4, StorageKey = $"posters/{id:N}/{poster}.jpg", Width = 320, Height = 180 });
        await db.SaveChangesAsync();
        return id;
    }

    private static async Task<HttpResponseMessage> UploadAndCompleteAsync(HttpClient client, string tenant, string fileName, byte[] bytes, string contentType)
    {
        var token = Token(tenant, ["read", "upload", "manage"]);
        using var create = new HttpRequestMessage(HttpMethod.Post, "/api/v1/media/uploads") { Content = JsonContent.Create(new { fileName, length = bytes.Length, contentType }) };
        create.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var created = await client.SendAsync(create);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var session = await created.Content.ReadFromJsonAsync<UploadSessionResponse>();
        using var patch = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/media/uploads/{session!.id}") { Content = new ByteArrayContent(bytes) };
        patch.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token); patch.Headers.Add("Upload-Offset", "0");
        using var patched = await client.SendAsync(patch); Assert.Equal(HttpStatusCode.OK, patched.StatusCode); var patchBody = await patched.Content.ReadAsStringAsync(); Assert.Contains($"\"offset\":{bytes.Length}", patchBody);
        var complete = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/media/uploads/{session.id}/complete"); complete.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token); return await client.SendAsync(complete);
    }

    private static async Task<(long usedBytes, long usedFiles)> GetQuotaAsync(HttpClient client, string tenant)
    {
        using var response = await SendAsync(client, HttpMethod.Get, "/api/v1/media/quota", Token(tenant, ["read"]));
        response.EnsureSuccessStatusCode(); var json = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        return (json.GetProperty("usedBytes").GetInt64(), json.GetProperty("usedFiles").GetInt64());
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, string? token)
    {
        var request = new HttpRequestMessage(method, path); if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token); return await client.SendAsync(request);
    }

    private static string Token(string tenant, string[] scopes)
    {
        var now = DateTimeOffset.UtcNow; var claims = new List<Claim> { new(JwtRegisteredClaimNames.Sub, "owner"), new("biz", tenant), new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")), new("types", "[\"image/png\",\"video/mp4\"]"), new("maxBytes", "1000000000"), new(JwtRegisteredClaimNames.Iat, now.ToUnixTimeSeconds().ToString()) }; claims.AddRange(scopes.Select(x => new Claim("scope", x)));
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(Issuer, Audience, claims, now.UtcDateTime, now.AddMinutes(10).UtcDateTime, new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)), SecurityAlgorithms.HmacSha256)));
    }

    private static async Task<string> RunToolAsync(string executable, IReadOnlyList<string> args)
    {
        using var process = new Process { StartInfo = new ProcessStartInfo { FileName = executable, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true } };
        foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg); process.Start(); var outputTask = process.StandardOutput.ReadToEndAsync(); var errorTask = process.StandardError.ReadToEndAsync(); var output = await outputTask; var error = await errorTask; await process.WaitForExitAsync(); if (process.ExitCode != 0) throw new InvalidOperationException($"{executable}: {error}"); return output;
    }

    private static async Task<string> ReadProbeAsync(IObjectStorage storage, string key)
    {
        var path = Path.Combine(Path.GetTempPath(), "mabiz-round3a2-probe-" + Guid.NewGuid().ToString("N"));
        try { await using (var input = await storage.OpenReadAsync(key, default)) await using (var output = File.Create(path)) await input.CopyToAsync(output); return await RunToolAsync("ffprobe", ["-v", "error", "-show_entries", "format_tags:stream_tags", "-of", "json", path]); }
        finally { try { File.Delete(path); } catch { } }
    }

    private sealed record UploadSessionResponse(Guid id);
    private sealed record SignedUrlResponse(string Url, DateTimeOffset ExpiresAt);
}

public sealed class PolicyFactory : MediaApiFactory
{
    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services => services.AddSingleton<IMalwareScanner, AlwaysCleanScanner>());
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?> { ["Processing:Video:MaxDurationSeconds"] = "90", ["Processing:Video:MaxWidth"] = "1920", ["Processing:Video:MaxHeight"] = "1080", ["Processing:Video:AllowedAspectRatios:0"] = "16:9", ["Processing:Video:AllowedAspectRatios:1"] = "16:9", ["Processing:Video:AllowedAspectRatios:2"] = "16:9" }));
    }
}

public sealed class CleanMediaApiFactory : MediaApiFactory
{
    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services => services.AddSingleton<IMalwareScanner, AlwaysCleanScanner>());
    }
}
