using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Media.Application;
using Media.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Xunit;

public sealed class DeliveryIntegrationTests : IClassFixture<MediaApiFactory>
{
    private const string Key = "integration-test-signing-key-at-least-32-chars";
    private const string Issuer = "integration-issuer";
    private const string Audience = "integration-audience";
    private const string Secret = "delivery-signing-secret-at-least-32-chars";
    private readonly MediaApiFactory factory;

    public DeliveryIntegrationTests(MediaApiFactory factory) => this.factory = factory;

    [Fact]
    public async Task Private_delivery_has_etag_cache_control_content_headers_and_range_support()
    {
        var id = await SeedAsync(false);
        using var client = factory.CreateClient();
        var expires = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
        var signature = Sign($"/api/v1/media/download/{id}/original|{expires}");
        var token = Token("delivery-private", "reader", ["read"]);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/media/download/{id}/original?expires={expires}&signature={signature}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/png", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("inline", response.Content.Headers.ContentDisposition?.ToString());
        Assert.Contains("private", response.Headers.CacheControl?.ToString());
        Assert.Contains("max-age=3600", response.Headers.CacheControl?.ToString());
        var etag = response.Headers.ETag;
        Assert.NotNull(etag);

        using var notModified = new HttpRequestMessage(HttpMethod.Get, request.RequestUri);
        notModified.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        notModified.Headers.IfNoneMatch.Add(etag);
        using var cached = await client.SendAsync(notModified);
        Assert.Equal(HttpStatusCode.NotModified, cached.StatusCode);

        using var ranged = new HttpRequestMessage(HttpMethod.Get, request.RequestUri);
        ranged.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        ranged.Headers.Range = new RangeHeaderValue(0, 2);
        using var partial = await client.SendAsync(ranged);
        Assert.Equal(HttpStatusCode.PartialContent, partial.StatusCode);
        Assert.Equal(3, (await partial.Content.ReadAsByteArrayAsync()).Length);
    }

    [Fact]
    public async Task Public_delivery_has_public_cache_control_and_signed_url_failures_are_rejected()
    {
        var id = await SeedAsync(true);
        using var client = factory.CreateClient();
        var expires = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
        var signature = Sign($"/api/v1/media/download/{id}/original|{expires}");
        var token = Token("delivery-public", "reader", ["read"]);
        using var positive = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/media/download/{id}/original?expires={expires}&signature={signature}");
        positive.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var publicResponse = await client.SendAsync(positive);
        Assert.Equal(HttpStatusCode.OK, publicResponse.StatusCode);
        Assert.Equal("public, max-age=31536000, immutable", publicResponse.Headers.CacheControl?.ToString());

        using var expired = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/media/download/{id}/original?expires={DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds()}&signature={signature}");
        expired.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(expired)).StatusCode);
        using var tampered = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/media/download/{id}/original?expires={expires}&signature={new string('a', 64)}");
        tampered.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(tampered)).StatusCode);
        using var missing = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/media/download/{id}/original?expires={expires}");
        missing.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(missing)).StatusCode);
    }

    private async Task<Guid> SeedAsync(bool isPublic)
    {
        var id = Guid.NewGuid();
        var key = $"originals/delivery-{id:N}.png";
        var root = Path.Combine(Path.GetTempPath(), "mabiz-media-integration", "originals");
        Directory.CreateDirectory(root);
        await File.WriteAllBytesAsync(Path.Combine(root, Path.GetFileName(key)), [137, 80, 78, 71, 13, 10, 26, 10, 1, 2, 3, 4]);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        db.MediaAssets.Add(new MediaAsset { Id = id, TenantId = isPublic ? "delivery-public" : "delivery-private", OwnerId = "owner", OriginalFileName = "picture.png", DetectedMimeType = "image/png", Extension = ".png", FileSize = 12, MediaType = MediaType.Image, OriginalStorageKey = key, ContentHash = "delivery-hash-" + id, ProcessingStatus = ProcessingStatus.Completed, IsPublic = isPublic });
        await db.SaveChangesAsync();
        return id;
    }

    private static string Sign(string value) => Convert.ToHexString(new HMACSHA256(Encoding.UTF8.GetBytes(Secret)).ComputeHash(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private static string Token(string tenant, string user, string[] scopes)
    {
        var now = DateTimeOffset.UtcNow;
        var claims = new List<Claim> { new(JwtRegisteredClaimNames.Sub, user), new("biz", tenant), new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")), new("types", "image/png"), new("maxBytes", "1000"), new(JwtRegisteredClaimNames.Iat, now.ToUnixTimeSeconds().ToString()) };
        claims.AddRange(scopes.Select(x => new Claim("scope", x)));
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(Issuer, Audience, claims, now.UtcDateTime, now.AddMinutes(10).UtcDateTime, new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)), SecurityAlgorithms.HmacSha256)));
    }
}
