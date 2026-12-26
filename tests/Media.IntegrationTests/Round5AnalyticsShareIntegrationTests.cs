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
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Media.IntegrationTests;

public sealed class Round5AnalyticsShareIntegrationTests
{
    private const string Key = "integration-test-signing-key-at-least-32-chars";
    private const string Issuer = "integration-issuer";
    private const string Audience = "integration-audience";
    private const string Secret = "delivery-signing-secret-at-least-32-chars";

    [Fact]
    public async Task Events_validate_batch_type_payload_and_rate_limits_without_raw_identity_data()
    {
        using var factory = new AnalyticsFactory(maxBatch: 2, maxPayloadBytes: 300);
        var tenant = "r5-events-" + Guid.NewGuid().ToString("N");
        var id = await SeedAsync(factory, tenant, "owner", true, title: "Event video");
        using var client = factory.CreateClient();
        var token = Token(tenant, "viewer", ["read"]);

        using (var accepted = await PostEventsAsync(client, id, token, new { events = new[] { new { type = "play", watchedMs = 2500, position = 0.1 }, new { type = "ended", watchedMs = 3500, position = 0.8 } } })) Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        using (var tooMany = await PostEventsAsync(client, id, token, new { events = new[] { new { type = "play", watchedMs = 1, position = 0.1 }, new { type = "play", watchedMs = 1, position = 0.1 }, new { type = "play", watchedMs = 1, position = 0.1 } } })) Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);
        using (var badType = await PostEventsAsync(client, id, token, new { events = new[] { new { type = "seek", watchedMs = 1, position = 0.1 } } })) Assert.Equal(HttpStatusCode.BadRequest, badType.StatusCode);
        using (var badPayload = await PostEventsAsync(client, id, token, new { events = new[] { new { type = "error", watchedMs = 1, position = 0.1, extra = new string('x', 1000) } } })) Assert.Equal(HttpStatusCode.BadRequest, badPayload.StatusCode);

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var stat = await db.MediaPlaybackStats.SingleAsync(x => x.MediaAssetId == id);
        Assert.Equal(1, stat.Plays);
        Assert.Equal(5, stat.WatchSeconds);
        Assert.Equal(1, stat.Completes);
        Assert.DoesNotContain("viewer", JsonSerializer.Serialize(stat));
        Assert.DoesNotContain("203.0.113.10", JsonSerializer.Serialize(stat));
    }

    [Fact]
    public async Task Analytics_series_top_scope_and_tenant_isolation_are_enforced()
    {
        using var factory = new AnalyticsFactory();
        var tenant = "r5-analytics-" + Guid.NewGuid().ToString("N");
        var other = tenant + "-other";
        var first = await SeedAsync(factory, tenant, "owner-a", true);
        var second = await SeedAsync(factory, tenant, "owner-b", true);
        var foreign = await SeedAsync(factory, other, "foreign", true);
        await SeedStatsAsync(factory, first, 4, 40, 2, 1, 0);
        await SeedStatsAsync(factory, second, 2, 10, 1, 0, 3);
        await SeedStatsAsync(factory, foreign, 99, 990, 9, 0, 0);
        using var client = factory.CreateClient();
        using var series = await GetAsync(client, $"/api/v1/media/{first}/analytics", Token(tenant, "reader", ["read"]));
        Assert.Equal(HttpStatusCode.OK, series.StatusCode);
        using var seriesJson = JsonDocument.Parse(await series.Content.ReadAsStringAsync());
        Assert.Equal(4, seriesJson.RootElement.GetProperty("totals").GetProperty("plays").GetInt32());
        Assert.Equal(40, seriesJson.RootElement.GetProperty("totals").GetProperty("watchSeconds").GetInt64());
        using var top = await GetAsync(client, "/api/v1/media/analytics/top?metric=plays&days=30", Token(tenant, "reader", ["read"]));
        using var topJson = JsonDocument.Parse(await top.Content.ReadAsStringAsync());
        var ids = topJson.RootElement.EnumerateArray().Select(x => x.GetProperty("id").GetGuid()).ToArray();
        Assert.Contains(first, ids);
        Assert.Contains(second, ids);
        Assert.DoesNotContain(foreign, ids);
        using var foreignRead = await GetAsync(client, $"/api/v1/media/{first}/analytics", Token(other, "reader", ["read"]));
        Assert.Equal(HttpStatusCode.OK, foreignRead.StatusCode);
        using var foreignJson = JsonDocument.Parse(await foreignRead.Content.ReadAsStringAsync());
        Assert.Empty(foreignJson.RootElement.GetProperty("series").EnumerateArray());
    }

    [Fact]
    public async Task Analytics_retention_cleanup_removes_only_expired_rows()
    {
        using var factory = new AnalyticsFactory(retentionDays: 7);
        var tenant = "r5-retention-" + Guid.NewGuid().ToString("N");
        var id = await SeedAsync(factory, tenant, "owner", true);
        await SeedStatsAsync(factory, id, 1, 1, 0, 0, 0, DateTimeOffset.UtcNow.AddDays(-8));
        await SeedStatsAsync(factory, id, 2, 2, 0, 0, 0, DateTimeOffset.UtcNow.AddDays(-1));
        using var client = factory.CreateClient();
        using var response = await PostEventsAsync(client, id, Token(tenant, "viewer", ["read"]), new { events = new[] { new { type = "play", watchedMs = 1000, position = 0.1 } } });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        await using var scope = factory.Services.CreateAsyncScope();
        var rows = await scope.ServiceProvider.GetRequiredService<MediaDb>().MediaPlaybackStats.Where(x => x.MediaAssetId == id).ToListAsync();
        Assert.DoesNotContain(rows, x => x.Hour < DateTimeOffset.UtcNow.AddDays(-7));
        Assert.Contains(rows, x => x.Plays == 2);
    }

    [Fact]
    public async Task Share_returns_open_graph_fields_and_enforces_public_private_and_tenant_rules()
    {
        using var factory = new AnalyticsFactory();
        var tenant = "r5-share-" + Guid.NewGuid().ToString("N");
        var other = tenant + "-other";
        var publicId = await SeedAsync(factory, tenant, "owner", true, "OG title", "OG description");
        var privateId = await SeedAsync(factory, tenant, "owner", false, "Private title", "Private description");
        using var client = factory.CreateClient();
        using var share = await GetAsync(client, $"/api/v1/media/{publicId}/share", Token(tenant, "reader", ["read"]));
        Assert.Equal(HttpStatusCode.OK, share.StatusCode);
        using var json = JsonDocument.Parse(await share.Content.ReadAsStringAsync());
        Assert.Equal("OG title", json.RootElement.GetProperty("title").GetString());
        Assert.Equal("OG description", json.RootElement.GetProperty("description").GetString());
        Assert.Equal("image/png", json.RootElement.GetProperty("contentType").GetString());
        using var anonymous = await client.GetAsync($"/api/v1/media/{publicId}/share");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var privateReader = await GetAsync(client, $"/api/v1/media/{privateId}/share", Token(tenant, "reader", ["read"]));
        Assert.Equal(HttpStatusCode.OK, privateReader.StatusCode);
        using var foreign = await GetAsync(client, $"/api/v1/media/{publicId}/share", Token(other, "reader", ["read"]));
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
    }

    [Fact]
    public async Task Hotlink_allowlist_rejects_missing_and_bad_referers_but_allows_good_token_and_signed_url()
    {
        using var factory = new AnalyticsFactory(allowedReferer: "https://allowed.example/");
        var tenant = "r5-hotlink-" + Guid.NewGuid().ToString("N");
        var id = await SeedAsync(factory, tenant, "owner", true);
        using var client = factory.CreateClient();
        using (var missing = await client.GetAsync($"/api/v1/media/{id}/share")) Assert.Equal(HttpStatusCode.Forbidden, missing.StatusCode);
        using (var bad = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/media/{id}/share"))
        { bad.Headers.Referrer = new Uri("https://evil.example/page"); using var response = await client.SendAsync(bad); Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode); }
        using (var good = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/media/{id}/variants/original"))
        { good.Headers.Referrer = new Uri("https://allowed.example/page"); using var response = await client.SendAsync(good); Assert.Equal(HttpStatusCode.OK, response.StatusCode); }
        using (var token = await GetAsync(client, $"/api/v1/media/{id}/share", Token(tenant, "reader", ["read"]))) Assert.Equal(HttpStatusCode.OK, token.StatusCode);
        var expires = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
        var path = $"/api/v1/media/download/{id}/original";
        var signature = Sign($"{path}|{expires}");
        using var signed = await client.GetAsync($"{path}?expires={expires}&signature={signature}");
        Assert.Equal(HttpStatusCode.OK, signed.StatusCode);
    }

    private static async Task<Guid> SeedAsync(MediaApiFactory factory, string tenant, string owner, bool isPublic, string? title = null, string? alt = null)
    {
        var id = Guid.NewGuid();
        var key = $"originals/r5-analytics/{id:N}.png";
        await using var scope = factory.Services.CreateAsyncScope();
        var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
        await storage.PutAsync(key, new MemoryStream([137, 80, 78, 71, 1, 2, 3]), "image/png", default);
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        db.MediaAssets.Add(new MediaAsset { Id = id, TenantId = tenant, OwnerId = owner, OriginalFileName = "fallback.png", DetectedMimeType = "image/png", Extension = ".png", FileSize = 7, MediaType = MediaType.Image, OriginalStorageKey = key, StorageProvider = storage.ProviderName, ProcessingStatus = ProcessingStatus.Completed, ModerationState = ModerationState.Approved, IsPublic = isPublic, Title = title, AltText = alt, DefaultPosterStorageKey = key, ContentHash = id.ToString("N") });
        db.MediaVariants.Add(new MediaVariant { MediaAssetId = id, Name = "original", ContentType = "image/png", Size = 7, StorageKey = key });
        await db.SaveChangesAsync();
        return id;
    }

    private static async Task SeedStatsAsync(MediaApiFactory factory, Guid id, int plays, long seconds, int completes, int buffering, int errors, DateTimeOffset? hour = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<MediaDb>().MediaPlaybackStats.Add(new MediaPlaybackStat { MediaAssetId = id, Hour = hour ?? new DateTimeOffset(DateTime.UtcNow.Year, DateTime.UtcNow.Month, DateTime.UtcNow.Day, DateTime.UtcNow.Hour, 0, 0, TimeSpan.Zero), Plays = plays, WatchSeconds = seconds, Completes = completes, BufferingCount = buffering, Errors = errors });
        await scope.ServiceProvider.GetRequiredService<MediaDb>().SaveChangesAsync();
    }

    private static async Task<HttpResponseMessage> PostEventsAsync(HttpClient client, Guid id, string token, object body)
    { using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/media/{id}/events") { Content = JsonContent.Create(body) }; request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token); return await client.SendAsync(request); }
    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, string path, string token)
    { using var request = new HttpRequestMessage(HttpMethod.Get, path); request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token); return await client.SendAsync(request); }
    private static string Sign(string value) => Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private static string Token(string tenant, string user, string[] scopes)
    { var now = DateTimeOffset.UtcNow; var claims = new List<Claim> { new(JwtRegisteredClaimNames.Sub, user), new("biz", tenant), new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")), new("types", "image/png"), new("maxBytes", "1000000"), new(JwtRegisteredClaimNames.Iat, now.ToUnixTimeSeconds().ToString()) }; claims.AddRange(scopes.Select(x => new Claim("scope", x))); return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(Issuer, Audience, claims, now.UtcDateTime, now.AddMinutes(10).UtcDateTime, new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)), SecurityAlgorithms.HmacSha256))); }
}

public sealed class AnalyticsFactory(int maxBatch = 50, int maxPayloadBytes = 65536, int retentionDays = 400, string? allowedReferer = null) : MediaApiFactory
{
    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Delivery:AllowMissingReferer"] = "false",
            ["PlaybackAnalytics:MaxBatch"] = maxBatch.ToString(),
            ["PlaybackAnalytics:MaxPayloadBytes"] = maxPayloadBytes.ToString(),
            ["PlaybackAnalytics:RetentionDays"] = retentionDays.ToString(),
            ["Delivery:AllowedReferers:0"] = allowedReferer
        }));
    }
}
