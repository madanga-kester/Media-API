using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Media.Application;
using Media.Domain;
using Media.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Media.IntegrationTests;

public sealed class Round5ModerationIntegrationTests
{
    private const string Key = "integration-test-signing-key-at-least-32-chars";
    private const string Issuer = "integration-issuer";
    private const string Audience = "integration-audience";
    private const string Secret = "delivery-signing-secret-at-least-32-chars";

    [Fact]
    public async Task Held_public_asset_is_hidden_from_every_public_share_and_delivery_route()
    {
        var tenant = "round5-routes-" + Guid.NewGuid().ToString("N");
        using var factory = new ModerationFactory(new RecordingScanner(_ => new ContentSafetyResult([], false)), new ModerationSettings { Mode = "Off" });
        var id = await SeedAsync(factory, tenant, ModerationState.PendingReview, true);
        using var client = factory.CreateClient();
        var reader = Token(tenant, "reader", ["read"]);
        var moderator = Token(tenant, "moderator", ["read", "moderate", "manage"]);
        var paths = new[]
        {
            $"/api/v1/media/{id}", $"/api/v1/media/{id}/status", $"/api/v1/media/{id}/variants",
            $"/api/v1/media/{id}/variants/mp4", $"/api/v1/media/{id}/playback",
            $"/api/v1/media/{id}/posters", $"/api/v1/media/{id}/posters/default",
            $"/api/v1/media/{id}/hls/master.m3u8", $"/api/v1/media/{id}/hls/360p/index.m3u8",
            $"/api/v1/media/{id}/hls/360p/segment-00000.ts", $"/api/v1/media/{id}/share",
            $"/api/v1/media/{id}/signed-url", $"/api/v1/media/{id}/download-link?variant=mp4",
            SignedDownload(id, "original")
        };
        foreach (var path in paths)
        {
            using var response = await SendAsync(client, HttpMethod.Get, path, reader);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        using (var anonymous = await client.GetAsync($"/api/v1/media/{id}/share")) Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        foreach (var path in paths)
        {
            using var response = await SendAsync(client, HttpMethod.Get, path, moderator);
            Assert.NotEqual(HttpStatusCode.NotFound, response.StatusCode);
        }
        using var cover = await SendJsonAsync(client, HttpMethod.Post, $"/api/v1/media/{id}/cover", new { posterName = "poster-1" }, moderator);
        Assert.Equal(HttpStatusCode.OK, cover.StatusCode);
    }

    [Fact]
    public async Task Thresholds_are_category_specific_and_equal_scores_are_risky_only_when_configured()
    {
        var tenant = "round5-threshold-" + Guid.NewGuid().ToString("N");
        var scanner = new RecordingScanner(_ => new ContentSafetyResult([
            new ContentSafetyScore("violence", 0.80),
            new ContentSafetyScore("nudity", 0.99)
        ], false));
        using var factory = new ModerationFactory(scanner, new ModerationSettings { Mode = "Hold", Threshold = 0.80 });
        await using (var setup = factory.Services.CreateAsyncScope())
        {
            setup.ServiceProvider.GetRequiredService<IOptions<ModerationOptions>>().Value.Thresholds["nudity"] = 1.0;
        }
        var id = await SeedAsync(factory, tenant, ModerationState.Approved, false);
        await RunWorkersAsync(factory, id);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var asset = await db.MediaAssets.AsNoTracking().SingleAsync(x => x.Id == id);
        Assert.Equal(ModerationState.PendingReview, asset.ModerationState);
        var scores = await db.MediaModerationScores.AsNoTracking().Where(x => x.MediaAssetId == id).OrderBy(x => x.Category).ToListAsync();
        Assert.Equal(2, scores.Count);
        Assert.True(scores.Single(x => x.Category == "violence").Risky);
        Assert.False(scores.Single(x => x.Category == "nudity").Risky);
        Assert.Single(await db.MediaModerationEvents.Where(x => x.MediaAssetId == id).ToListAsync());
    }

    [Fact]
    public async Task Rerunning_completed_scan_is_exactly_once_for_scores_events_and_outbox()
    {
        var tenant = "round5-once-" + Guid.NewGuid().ToString("N");
        var scanner = new RecordingScanner(_ => new ContentSafetyResult([new ContentSafetyScore("violence", 0.9)], false));
        using var factory = new ModerationFactory(scanner, new ModerationSettings { Mode = "Hold", Threshold = 0.8 });
        var id = await SeedAsync(factory, tenant, ModerationState.Approved, false);
        await RunWorkersAsync(factory, id);
        await RunWorkersAsync(factory, id);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        Assert.True(scanner.Calls >= 1);
        Assert.Single(await db.MediaModerationScores.Where(x => x.MediaAssetId == id).ToListAsync());
        Assert.Single(await db.MediaModerationEvents.Where(x => x.MediaAssetId == id && x.ToState == ModerationState.PendingReview).ToListAsync());
        Assert.Single(await db.OutboxEvents.Where(x => x.EventType == "media-held" && x.PayloadJson.Contains(id.ToString())).ToListAsync());
    }

    [Fact]
    public async Task Blocked_asset_delivery_and_share_are_isolated_by_tenant_and_scope()
    {
        var tenant = "round5-isolation-" + Guid.NewGuid().ToString("N");
        var other = tenant + "-other";
        using var factory = new ModerationFactory(new RecordingScanner(_ => new ContentSafetyResult([], false)), new ModerationSettings { Mode = "Off" });
        var id = await SeedAsync(factory, tenant, ModerationState.Blocked, true);
        using var client = factory.CreateClient();
        using (var readerDetail = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{id}", Token(tenant, "reader", ["read"]))) Assert.Equal(HttpStatusCode.NotFound, readerDetail.StatusCode);
        using (var readerShare = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{id}/share", Token(tenant, "reader", ["read"]))) Assert.Equal(HttpStatusCode.NotFound, readerShare.StatusCode);
        using (var readerPlayback = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{id}/playback", Token(tenant, "reader", ["read"]))) Assert.Equal(HttpStatusCode.NotFound, readerPlayback.StatusCode);
        using (var otherDetail = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{id}", Token(other, "moderator", ["read", "moderate"]))) Assert.Equal(HttpStatusCode.NotFound, otherDetail.StatusCode);
        using (var otherShare = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{id}/share", Token(other, "moderator", ["read", "moderate"]))) Assert.Equal(HttpStatusCode.NotFound, otherShare.StatusCode);
        using (var otherPlayback = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{id}/playback", Token(other, "moderator", ["read", "moderate"]))) Assert.Equal(HttpStatusCode.OK, otherPlayback.StatusCode);
        var manager = Token(tenant, "manager", ["manage"]);
        using (var detail = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{id}", manager)) Assert.Equal(HttpStatusCode.NotFound, detail.StatusCode);
        using (var share = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{id}/share", manager)) Assert.Equal(HttpStatusCode.Forbidden, share.StatusCode);
        using (var playback = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{id}/playback", manager)) Assert.Equal(HttpStatusCode.NotFound, playback.StatusCode);
        using var moderator = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{id}/share", Token(tenant, "moderator", ["read", "moderate"]));
        Assert.Equal(HttpStatusCode.OK, moderator.StatusCode);
    }

    private static async Task<Guid> SeedAsync(MediaApiFactory factory, string tenant, ModerationState state, bool isPublic)
    {
        var id = Guid.NewGuid();
        byte[] bytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        var original = $"originals/round5/{id:N}.png";
        await using var scope = factory.Services.CreateAsyncScope();
        var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
        await using (var content = new MemoryStream(bytes)) await storage.PutAsync(original, content, "image/png", default);
        foreach (var item in new[] { ("mp4", "video/mp4", "variants/round5/" + id.ToString("N") + "/mp4"), ("hls-master", "application/vnd.apple.mpegurl", "hls/" + id.ToString("N") + "/master.m3u8"), ("hls-360p", "application/vnd.apple.mpegurl", "hls/" + id.ToString("N") + "/360p/index.m3u8"), ("poster-1", "image/jpeg", "posters/" + id.ToString("N") + "/poster-1.jpg") })
            await using (var content = new MemoryStream(bytes)) await storage.PutAsync(item.Item3, content, item.Item2, default);
        await using (var content = new MemoryStream(bytes)) await storage.PutAsync($"hls/{id:N}/360p/index.m3u8", content, "application/vnd.apple.mpegurl", default);
        await using (var content = new MemoryStream(bytes)) await storage.PutAsync($"hls/{id:N}/360p/segment-00000.ts", content, "video/mp2t", default);
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var asset = new MediaAsset { Id = id, TenantId = tenant, OwnerId = "owner", OriginalFileName = "seed.png", DetectedMimeType = "image/png", Extension = ".png", FileSize = bytes.Length, MediaType = MediaType.Image, OriginalStorageKey = original, StorageProvider = storage.ProviderName, ProcessingStatus = ProcessingStatus.Pending, ModerationState = state, IsPublic = isPublic, HlsMasterStorageKey = $"hls/{id:N}/master.m3u8", DefaultPosterStorageKey = $"posters/{id:N}/poster-1.jpg", PosterKeysJson = "[\"poster-1\"]", ContentHash = id.ToString("N") };
        db.MediaAssets.Add(asset);
        db.MediaProcessingJobs.Add(new MediaProcessingJob { MediaAssetId = id, MediaAsset = asset });
        db.MediaProcessingSteps.AddRange(new[] { "validate", "hash", "scan", "transcode-ladder", "hls", "posters", "placeholders", "safety-scan" }.Select(step => new MediaProcessingStep { MediaAssetId = id, Step = step }));
        db.MediaVariants.AddRange(new MediaVariant { MediaAssetId = id, Name = "mp4", ContentType = "video/mp4", Size = bytes.Length, StorageKey = $"variants/round5/{id:N}/mp4" }, new MediaVariant { MediaAssetId = id, Name = "hls-master", ContentType = "application/vnd.apple.mpegurl", Size = bytes.Length, StorageKey = $"hls/{id:N}/master.m3u8" }, new MediaVariant { MediaAssetId = id, Name = "hls-360p", ContentType = "application/vnd.apple.mpegurl", Size = bytes.Length, StorageKey = $"hls/{id:N}/360p/index.m3u8" });
        await db.SaveChangesAsync();
        return id;
    }

    private static async Task RunWorkersAsync(MediaApiFactory factory, Guid id)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var worker = new ProcessingWorker(scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(), scope.ServiceProvider.GetRequiredService<IObjectStorage>(), scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ProcessingWorker>>());
        using var cts = new CancellationTokenSource();
        await worker.StartAsync(cts.Token);
        try { for (var i = 0; i < 120; i++) { await Task.Delay(100); await using var check = factory.Services.CreateAsyncScope(); if (await check.ServiceProvider.GetRequiredService<MediaDb>().MediaAssets.Where(x => x.Id == id).Select(x => x.ProcessingStatus).SingleAsync() == ProcessingStatus.Completed) return; } throw new TimeoutException("Round5 worker did not finish"); }
        finally { cts.Cancel(); await worker.StopAsync(CancellationToken.None); }
    }

    private static string SignedDownload(Guid id, string name)
    {
        var expires = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
        var path = $"/api/v1/media/download/{id}/{name}";
        var signature = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes($"{path}|{expires}"))).ToLowerInvariant();
        return $"{path}?expires={expires}&signature={signature}";
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, string token)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> SendJsonAsync(HttpClient client, HttpMethod method, string path, object body, string token)
    {
        using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await client.SendAsync(request);
    }

    private static string Token(string tenant, string user, string[] scopes)
    {
        var now = DateTimeOffset.UtcNow;
        var claims = new List<Claim> { new(JwtRegisteredClaimNames.Sub, user), new("biz", tenant), new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")), new("types", "image/png"), new("maxBytes", "1000000"), new(JwtRegisteredClaimNames.Iat, now.ToUnixTimeSeconds().ToString()) };
        claims.AddRange(scopes.Select(x => new Claim("scope", x)));
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(Issuer, Audience, claims, now.UtcDateTime, now.AddMinutes(10).UtcDateTime, new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)), SecurityAlgorithms.HmacSha256)));
    }
}
