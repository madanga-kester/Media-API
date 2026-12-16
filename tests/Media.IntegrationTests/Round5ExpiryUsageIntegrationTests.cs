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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Media.IntegrationTests;

public sealed class Round5ExpiryUsageIntegrationTests : IClassFixture<MediaApiFactory>
{
    private const string Key = "integration-test-signing-key-at-least-32-chars";
    private const string Issuer = "integration-issuer";
    private const string Audience = "integration-audience";
    private const string Secret = "delivery-signing-secret-at-least-32-chars";
    private readonly MediaApiFactory factory;

    public Round5ExpiryUsageIntegrationTests(MediaApiFactory factory) => this.factory = factory;

    [Fact]
    public async Task Expired_media_returns_404_from_every_delivery_route_immediately()
    {
        var tenant = "r5-expired-routes-" + Guid.NewGuid().ToString("N");
        var id = await SeedAssetAsync(tenant, DateTimeOffset.UtcNow.AddMinutes(-1));
        using var client = factory.CreateClient();
        var token = Token(tenant, "owner", ["read", "manage"]);
        var expires = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
        var signature = Sign($"/api/v1/media/download/{id}/original|{expires}");
        var routes = new[]
        {
            $"/api/v1/media/{id}", $"/api/v1/media/{id}/status", $"/api/v1/media/{id}/variants",
            $"/api/v1/media/{id}/variants/original", $"/api/v1/media/{id}/playback", $"/api/v1/media/{id}/posters",
            $"/api/v1/media/{id}/posters/default", $"/api/v1/media/{id}/hls/master.m3u8",
            $"/api/v1/media/{id}/hls/360p/index.m3u8", $"/api/v1/media/{id}/signed-url",
            $"/api/v1/media/{id}/download-link", $"/api/v1/media/{id}/share",
            $"/api/v1/media/download/{id}/original?expires={expires}&signature={signature}"
        };
        foreach (var route in routes)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, route);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    [Fact]
    public async Task Expiry_worker_soft_deletes_updates_quota_and_emits_media_expired_once()
    {
        var tenant = "r5-expired-worker-" + Guid.NewGuid().ToString("N");
        var id = await SeedAssetAsync(tenant, DateTimeOffset.UtcNow.AddMinutes(-1), 12);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            db.StoreQuotas.Add(new StoreQuota { TenantId = tenant, MaxBytes = 100, MaxFiles = 10, UsedBytes = 12, UsedFiles = 1 });
            await db.SaveChangesAsync();
        }
        await RunExpiryWorkerAsync(tenant, id);
        await RunExpiryWorkerAsync(tenant, id);
        await using var check = factory.Services.CreateAsyncScope();
        var checkDb = check.ServiceProvider.GetRequiredService<MediaDb>();
        var asset = await checkDb.MediaAssets.SingleAsync(x => x.Id == id);
        var quota = await checkDb.StoreQuotas.SingleAsync(x => x.TenantId == tenant);
        Assert.True(asset.IsDeleted);
        Assert.Equal(0, quota.UsedBytes);
        Assert.Equal(0, quota.UsedFiles);
        Assert.Equal(1, await checkDb.OutboxEvents.CountAsync(x => x.EventType == "media-expired" && x.TenantId == tenant && x.PayloadJson.Contains(id.ToString())));
    }

    [Fact]
    public async Task Upload_expiry_is_capped_to_configured_max_days()
    {
        var tenant = "r5-expiry-cap-" + Guid.NewGuid().ToString("N");
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/media/uploads") { Content = JsonContent.Create(new { fileName = "cap.png", length = 12, contentType = "image/png", expiresInSeconds = 60 * 60 * 24 * 365 }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(tenant, "owner", ["upload"]));
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var id = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        await using var scope = factory.Services.CreateAsyncScope();
        var session = await scope.ServiceProvider.GetRequiredService<MediaDb>().UploadSessions.SingleAsync(x => x.Id == id);
        Assert.NotNull(session.MediaExpiresAt);
        Assert.True(session.MediaExpiresAt <= DateTimeOffset.UtcNow.AddDays(30).AddMinutes(1));
    }

    [Fact]
    public async Task Usage_totals_exclude_deleted_and_expired_assets_and_include_breakdowns()
    {
        var tenant = "r5-usage-" + Guid.NewGuid().ToString("N");
        await SeedAssetAsync(tenant, null, 7, MediaType.Image, "one");
        await SeedAssetAsync(tenant, DateTimeOffset.UtcNow.AddMinutes(-1), 11, MediaType.Video, "expired");
        var deleted = await SeedAssetAsync(tenant, null, 13, MediaType.Document, "deleted");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            db.MediaAssets.Single(x => x.Id == deleted).IsDeleted = true;
            db.StoreQuotas.Add(new StoreQuota { TenantId = tenant, MaxBytes = 1000, MaxFiles = 10, UsedBytes = 7, UsedFiles = 1 });
            await db.SaveChangesAsync();
        }
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/media/usage");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(tenant, "owner", ["read"]));
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(7, body.GetProperty("usedBytes").GetInt64());
        Assert.Equal(1, body.GetProperty("usedFiles").GetInt64());
        Assert.Equal(1, body.GetProperty("byMediaType").GetArrayLength());
        Assert.Equal("one", body.GetProperty("topUploaders")[0].GetProperty("uploadedBy").GetString());
    }

    [Fact]
    public async Task Quota_warnings_emit_once_at_80_and_100_and_reset_after_usage_falls()
    {
        var tenant = "r5-warning-" + Guid.NewGuid().ToString("N");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            db.StoreQuotas.Add(new StoreQuota { TenantId = tenant, MaxBytes = 100, MaxFiles = 100, UsedBytes = 79, UsedFiles = 1 });
            await db.SaveChangesAsync();
        }
        using var client = factory.CreateClient();
        await CreateUploadAsync(client, tenant, 1);
        await CreateUploadAsync(client, tenant, 1);
        await SetUsageAsync(tenant, 98);
        await CreateUploadAsync(client, tenant, 1);
        await CreateUploadAsync(client, tenant, 1);
        await SetUsageAsync(tenant, 100);
        var expired = await SeedAssetAsync(tenant, DateTimeOffset.UtcNow.AddMinutes(-1), 81);
        await RunExpiryWorkerAsync(tenant, expired);
        await CreateUploadAsync(client, tenant, 61);
        await CreateUploadAsync(client, tenant, 1);
        await using var check = factory.Services.CreateAsyncScope();
        var events = await check.ServiceProvider.GetRequiredService<MediaDb>().OutboxEvents.Where(x => x.TenantId == tenant && x.EventType == "quota-warning").ToListAsync();
        Assert.Equal(3, events.Count);
        Assert.Equal(new[] { 80, 80, 100 }, events.Select(x => JsonDocument.Parse(x.PayloadJson).RootElement.GetProperty("percent").GetInt32()).OrderBy(x => x).ToArray());
    }

    private async Task<Guid> SeedAssetAsync(string tenant, DateTimeOffset? expiresAt, long size = 1, MediaType type = MediaType.Image, string owner = "owner")
    {
        var id = Guid.NewGuid();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        db.MediaAssets.Add(new MediaAsset { Id = id, TenantId = tenant, OwnerId = owner, OriginalFileName = owner + ".png", DetectedMimeType = "image/png", Extension = ".png", FileSize = size, MediaType = type, OriginalStorageKey = "originals/" + id, StorageProvider = "local", ProcessingStatus = ProcessingStatus.Completed, ExpiresAt = expiresAt, IsPublic = true, HlsMasterStorageKey = "hls/" + id });
        db.MediaVariants.Add(new MediaVariant { MediaAssetId = id, Name = "original", ContentType = "image/png", Size = size, StorageKey = "originals/" + id });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task RunExpiryWorkerAsync(string tenant, Guid id)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var worker = new ExpiryWorker(scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(), scope.ServiceProvider.GetRequiredService<IObjectStorage>(), Options.Create(new MediaExpiryOptions { PollSeconds = 1, MaxDays = 30 }), scope.ServiceProvider.GetRequiredService<ILogger<ExpiryWorker>>());
        using var stop = new CancellationTokenSource();
        await worker.StartAsync(stop.Token);
        try
        {
            for (var i = 0; i < 30; i++)
            {
                await Task.Delay(100);
                await using var check = factory.Services.CreateAsyncScope();
                if (await check.ServiceProvider.GetRequiredService<MediaDb>().MediaAssets.AnyAsync(x => x.Id == id && x.IsDeleted)) return;
            }
            throw new TimeoutException("expiry worker did not soft-delete the asset");
        }
        finally { stop.Cancel(); await worker.StopAsync(CancellationToken.None); }
    }

    private static async Task CreateUploadAsync(HttpClient client, string tenant, long length)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/media/uploads") { Content = JsonContent.Create(new { fileName = "quota.png", length, contentType = "image/png" }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(tenant, "owner", ["upload"]));
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    private async Task SetUsageAsync(string tenant, long bytes)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var quota = await db.StoreQuotas.SingleAsync(x => x.TenantId == tenant);
        quota.UsedBytes = bytes;
        await db.SaveChangesAsync();
    }

    private static string Sign(string value) => Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private static string Token(string tenant, string user, string[] scopes)
    {
        var now = DateTimeOffset.UtcNow;
        var claims = new List<Claim> { new(JwtRegisteredClaimNames.Sub, user), new("biz", tenant), new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")), new("types", "image/png"), new("maxBytes", "1000000000"), new(JwtRegisteredClaimNames.Iat, now.ToUnixTimeSeconds().ToString()) };
        claims.AddRange(scopes.Select(x => new Claim("scope", x)));
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(Issuer, Audience, claims, now.UtcDateTime, now.AddMinutes(10).UtcDateTime, new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)), SecurityAlgorithms.HmacSha256)));
    }
}
