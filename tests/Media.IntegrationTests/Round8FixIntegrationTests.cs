using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using Media.Application;
using Media.Domain;
using Media.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Xunit;

public sealed class Round8FixIntegrationTests : IClassFixture<MediaApiFactory>
{
    private const string Key = "integration-test-signing-key-at-least-32-chars";
    private readonly MediaApiFactory factory;

    public Round8FixIntegrationTests(MediaApiFactory factory) => this.factory = factory;

    [Fact]
    public async Task Preview_is_disabled_by_default_and_enabled_preview_has_a_positive_control()
    {
        var tenant = "round8-preview-" + Guid.NewGuid().ToString("N");
        var id = await SeedVideoAsync(factory, tenant, ModerationState.Approved);
        using var denied = await PostEditAsync(factory.CreateClient(), tenant, id, true);
        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        Assert.Contains("preview_disabled", await denied.Content.ReadAsStringAsync());

        using var enabledFactory = new Round8PreviewFactory();
        var enabledId = await SeedVideoAsync(enabledFactory, tenant + "-enabled", ModerationState.Approved);
        using var allowed = await PostEditAsync(enabledFactory.CreateClient(), tenant + "-enabled", enabledId, true);
        Assert.Equal(HttpStatusCode.Accepted, allowed.StatusCode);
    }

    [Fact]
    public async Task Pending_review_edit_source_is_rejected_and_approved_source_is_a_positive_control()
    {
        var tenant = "round8-held-" + Guid.NewGuid().ToString("N");
        var held = await SeedVideoAsync(factory, tenant, ModerationState.PendingReview, false);
        using var rejected = await PostEditAsync(factory.CreateClient(), tenant, held, false);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Contains("source_held", await rejected.Content.ReadAsStringAsync());

        var approvedTenant = tenant + "-approved";
        var approved = await SeedVideoAsync(factory, approvedTenant, ModerationState.Approved);
        using var accepted = await PostEditAsync(factory.CreateClient(), approvedTenant, approved, false);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
    }

    private static async Task<Guid> SeedVideoAsync(MediaApiFactory factory, string tenant, ModerationState state, bool addQuota = true)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var asset = new MediaAsset
        {
            TenantId = tenant,
            OwnerId = "round8-owner",
            OriginalFileName = "source.mp4",
            DetectedMimeType = "video/mp4",
            MediaType = MediaType.Video,
            ProcessingStatus = ProcessingStatus.Completed,
            ModerationState = state,
            DurationSeconds = 5,
            FileSize = 100,
            OriginalStorageKey = "round8-source-" + Guid.NewGuid().ToString("N"),
            StorageProvider = "local"
        };
        db.MediaAssets.Add(asset);
        if (addQuota) db.StoreQuotas.Add(new StoreQuota { TenantId = tenant, MaxBytes = 1000000, MaxFiles = 100 });
        await db.SaveChangesAsync();
        return asset.Id;
    }

    private static async Task<HttpResponseMessage> PostEditAsync(HttpClient client, string tenant, Guid sourceId, bool preview)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/media/edits")
        {
            Content = JsonContent.Create(new { sourceMediaId = sourceId, preview, edits = new { trim = new { startSeconds = 0, durationSeconds = 1 } } })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(tenant));
        return await client.SendAsync(request);
    }

    private static string Token(string tenant)
    {
        var now = DateTime.UtcNow;
        var claims = new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, "round8-owner"),
            new Claim("biz", tenant),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
            new Claim("scope", "edit"),
            new Claim("scope", "read"),
            new Claim("scope", "manage"),
            new Claim("types", "video/mp4"),
            new Claim("maxBytes", "1000000"),
            new Claim(JwtRegisteredClaimNames.Iat, new DateTimeOffset(now).ToUnixTimeSeconds().ToString())
        };
        var credentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)), SecurityAlgorithms.HmacSha256);
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken("integration-issuer", "integration-audience", claims, now, now.AddMinutes(10), credentials));
    }
}

public sealed class Round8PreviewFactory : MediaApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?> { ["Edits:PreviewEnabled"] = "true" }));
    }
}
