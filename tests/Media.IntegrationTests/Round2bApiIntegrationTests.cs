using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using Mabiz.Api.MediaIntegration;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using Xunit;

public sealed class Round2bApiIntegrationTests
{
    private const string Key = "integration-test-signing-key-at-least-32-chars";
    private const string Issuer = "integration-issuer";
    private const string Audience = "integration-audience";

    [Fact]
    public async Task Concurrent_quota_reservations_never_exceed_bytes_or_files_and_return_body()
    {
        using var factory = new MediaApiFactory();
        using var client = factory.CreateClient();
        var tenant = "quota-2b-" + Guid.NewGuid().ToString("N");
        var manage = Token(tenant, "manager", ["read", "upload", "manage", "quota"]);
        using var quotaRequest = new HttpRequestMessage(HttpMethod.Put, "/api/v1/media/quota") { Content = JsonContent.Create(new { maxBytes = 30, maxFiles = 5 }) };
        quotaRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", manage);
        using var quotaResponse = await client.SendAsync(quotaRequest);
        Assert.Equal(HttpStatusCode.OK, quotaResponse.StatusCode);

        var requests = Enumerable.Range(0, 20).Select(_ => PostUploadAsync(client, tenant, 10)).ToArray();
        var responses = await Task.WhenAll(requests);
        var accepted = responses.Where(x => x.StatusCode == HttpStatusCode.Created).ToList();
        var rejected = responses.Where(x => x.StatusCode == HttpStatusCode.RequestEntityTooLarge).ToList();
        Assert.InRange(accepted.Count, 1, 3);
        Assert.Equal(20 - accepted.Count, rejected.Count);
        foreach (var response in rejected) Assert.Contains("quota_exceeded", await response.Content.ReadAsStringAsync());

        using var quotaGet = new HttpRequestMessage(HttpMethod.Get, "/api/v1/media/quota");
        quotaGet.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(tenant, "reader", ["read"]));
        using var current = await client.SendAsync(quotaGet);
        var body = await current.Content.ReadFromJsonAsync<QuotaBody>();
        Assert.NotNull(body);
        Assert.Equal(accepted.Count * 10, body!.UsedBytes);
        Assert.Equal(accepted.Count, body.UsedFiles);
    }

    [Fact]
    public async Task Local_rate_limit_returns_429_retry_after_and_keeps_tenants_separate()
    {
        using var factory = new LowRateFactory("Local");
        using var client = factory.CreateClient();
        using var first = await PostUploadAsync(client, "rate-local-a", 1);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        using var limited = await PostUploadAsync(client, "rate-local-a", 1);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.False(string.IsNullOrWhiteSpace(limited.Headers.RetryAfter?.ToString()));
        Assert.Contains("rate_limit_exceeded", await limited.Content.ReadAsStringAsync());
        using var otherTenant = await PostUploadAsync(client, "rate-local-b", 1);
        Assert.Equal(HttpStatusCode.Created, otherTenant.StatusCode);
    }

    [Fact]
    public async Task Database_rate_limit_is_shared_by_two_app_instances_and_partitioned_by_tenant()
    {
        using var firstFactory = new LowRateFactory("Database");
        using var secondFactory = new LowRateFactory("Database");
        using var first = firstFactory.CreateClient();
        using var second = secondFactory.CreateClient();
        var tenantA = "rate-db-a-" + Guid.NewGuid().ToString("N");
        var tenantB = "rate-db-b-" + Guid.NewGuid().ToString("N");
        using var positive = await PostUploadAsync(first, tenantA, 1);
        Assert.Equal(HttpStatusCode.Created, positive.StatusCode);
        using var limited = await PostUploadAsync(second, tenantA, 1);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        using var otherTenant = await PostUploadAsync(second, tenantB, 1);
        Assert.Equal(HttpStatusCode.Created, otherTenant.StatusCode);
    }

    private static async Task<HttpResponseMessage> PostUploadAsync(HttpClient client, string tenant, long length)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/media/uploads") { Content = JsonContent.Create(new { fileName = "x.png", length, contentType = "image/png" }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(tenant, Guid.NewGuid().ToString("N"), ["read", "upload", "manage"]));
        return await client.SendAsync(request);
    }

    private static string Token(string tenant, string user, string[] scopes)
    {
        var now = DateTimeOffset.UtcNow;
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, user), new("biz", tenant),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
            new("types", "image/png"), new("maxBytes", "1000"),
            new(JwtRegisteredClaimNames.Iat, now.ToUnixTimeSeconds().ToString())
        };
        claims.AddRange(scopes.Select(scope => new Claim("scope", scope)));
        var credentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)), SecurityAlgorithms.HmacSha256);
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(Issuer, Audience, claims, now.UtcDateTime, now.AddMinutes(10).UtcDateTime, credentials));
    }

    private sealed record QuotaBody(long UsedBytes, long UsedFiles, long MaxBytes, long MaxFiles);
}

public sealed class LowRateFactory(string store) : MediaApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RateLimiting:Store"] = store,
            ["RateLimiting:UploadSessionsPerMinute"] = "1",
            ["RateLimiting:PatchPerMinute"] = "1"
        }));
    }
}
