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
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Xunit;

public sealed class Round10Round7AcceptanceTests : IClassFixture<MediaApiFactory>
{
    private const string Key = "integration-test-signing-key-at-least-32-chars";
    private readonly MediaApiFactory factory;

    public Round10Round7AcceptanceTests(MediaApiFactory factory) => this.factory = factory;

    [Fact]
    public async Task Restrictions_block_every_delivery_route_and_allow_manage_bypass_with_positive_controls()
    {
        var tenant = "r10-restrictions-" + Guid.NewGuid().ToString("N");
        var blocked = await SeedAssetAsync(tenant, "owner", isPublic: true, countries: ["US"], minAge: 18, withDeliveryObjects: true);
        var allowed = await SeedAssetAsync(tenant, "owner", isPublic: true, withDeliveryObjects: true);
        var blockedToken = Token(tenant, ["read"], country: "US", age: 21);
        var cleanToken = Token(tenant, ["read"], country: "CA", age: 21);
        var manageToken = Token(tenant, ["read", "manage"], country: "US", age: 10);

        var routes = new[]
        {
            $"/api/v1/media/{blocked}/variants/mp4",
            $"/api/v1/media/{blocked}/download-link?variant=mp4",
            $"/api/v1/media/{blocked}/hls/master.m3u8",
            $"/api/v1/media/{blocked}/hls/360p/index.m3u8",
            $"/api/v1/media/{blocked}/hls/360p/segment-00001.ts",
            $"/api/v1/media/{blocked}/posters/default",
            $"/api/v1/media/{blocked}/playback",
            $"/api/v1/media/{blocked}/share"
        };
        foreach (var route in routes)
        {
            using var denied = await SendAsync(HttpMethod.Get, route, blockedToken);
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        }

        using var dto = await SendAsync(HttpMethod.Get, $"/api/v1/media/{blocked}", Token(tenant, ["read"], country: "US", age: 10));
        Assert.Equal(HttpStatusCode.NotFound, dto.StatusCode);
        using var positive = await SendAsync(HttpMethod.Get, $"/api/v1/media/{allowed}", cleanToken);
        Assert.Equal(HttpStatusCode.OK, positive.StatusCode);
        var positiveBody = await positive.Content.ReadAsStringAsync();
        Assert.Contains(allowed.ToString(), positiveBody);

        using var bypass = await SendAsync(HttpMethod.Get, $"/api/v1/media/{blocked}", manageToken);
        Assert.Equal(HttpStatusCode.OK, bypass.StatusCode);
        using var list = await SendAsync(HttpMethod.Get, "/api/v1/media", Token(tenant, ["read"], country: "CA", age: 21));
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var listBody = await list.Content.ReadAsStringAsync();
        Assert.Contains("blockedCountries", listBody);
        Assert.Contains("minViewerAge", listBody);
    }

    [Fact]
    public async Task Missing_restriction_claims_deny_by_default_and_allow_when_configured()
    {
        var tenant = "r10-missing-" + Guid.NewGuid().ToString("N");
        var id = await SeedAssetAsync(tenant, "owner", countries: ["US"], minAge: 18);
        using var denied = await SendAsync(HttpMethod.Get, $"/api/v1/media/{id}", Token(tenant, ["read"]));
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);

        using var allowFactory = new Round10RestrictionAllowFactory();
        var allowId = await SeedAssetAsync(allowFactory, tenant + "-allow", "owner", countries: ["US"], minAge: 18);
        using var allowed = await SendAsync(allowFactory.CreateClient(), HttpMethod.Get, $"/api/v1/media/{allowId}", Token(tenant + "-allow", ["read"]));
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    [Fact]
    public async Task Restriction_fields_require_manage_scope_and_valid_values_have_a_positive_control()
    {
        var tenant = "r10-fields-" + Guid.NewGuid().ToString("N");
        var id = await SeedAssetAsync(tenant, "owner");
        using var denied = await SendAsync(HttpMethod.Put, $"/api/v1/media/{id}/metadata", Token(tenant, ["read"]), new { blockedCountries = new[] { "US" }, minViewerAge = 18 });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var invalid = await SendAsync(HttpMethod.Put, $"/api/v1/media/{id}/metadata", Token(tenant, ["manage"]), new { blockedCountries = new[] { "USA" }, minViewerAge = 18 });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var positive = await SendAsync(HttpMethod.Put, $"/api/v1/media/{id}/metadata", Token(tenant, ["manage"]), new { blockedCountries = new[] { "US" }, minViewerAge = 18 });
        Assert.Equal(HttpStatusCode.OK, positive.StatusCode);
    }

    [Fact]
    public async Task Collections_support_nesting_items_filter_rename_delete_and_tenant_scope()
    {
        var tenant = "r10-collections-" + Guid.NewGuid().ToString("N");
        var otherTenant = tenant + "-other";
        var media = await SeedAssetAsync(tenant, "owner", status: ProcessingStatus.Completed, moderation: ModerationState.Approved);
        var held = await SeedAssetAsync(tenant, "owner", status: ProcessingStatus.Completed, moderation: ModerationState.PendingReview);
        var foreign = await SeedAssetAsync(otherTenant, "other", status: ProcessingStatus.Completed, moderation: ModerationState.Approved);
        var manage = Token(tenant, ["read", "manage"]);
        var read = Token(tenant, ["read"]);

        using var create = await SendAsync(HttpMethod.Post, "/api/v1/media/collections", manage, new { name = "Root" });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var root = (await create.Content.ReadFromJsonAsync<CollectionResponse>())!.Id;
        using var nested = await SendAsync(HttpMethod.Post, "/api/v1/media/collections", manage, new { name = "Nested", parentId = root });
        Assert.Equal(HttpStatusCode.Created, nested.StatusCode);
        var child = (await nested.Content.ReadFromJsonAsync<CollectionResponse>())!.Id;

        using var add = await SendAsync(HttpMethod.Post, $"/api/v1/media/collections/{root}/items", manage, new { mediaIds = new[] { media } });
        Assert.Equal(HttpStatusCode.OK, add.StatusCode);
        using var rejected = await SendAsync(HttpMethod.Post, $"/api/v1/media/collections/{root}/items", manage, new { mediaIds = new[] { held } });
        Assert.Equal(HttpStatusCode.NotFound, rejected.StatusCode);
        using var foreignRejected = await SendAsync(HttpMethod.Post, $"/api/v1/media/collections/{root}/items", manage, new { mediaIds = new[] { foreign } });
        Assert.Equal(HttpStatusCode.NotFound, foreignRejected.StatusCode);
        using var tooMany = await SendAsync(HttpMethod.Post, $"/api/v1/media/collections/{root}/items", manage, new { mediaIds = Enumerable.Repeat(Guid.NewGuid(), 201) });
        Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);
        using var incompleteOrder = await SendAsync(HttpMethod.Put, $"/api/v1/media/collections/{root}/items/order", manage, new { mediaIds = Array.Empty<Guid>() });
        Assert.Equal(HttpStatusCode.BadRequest, incompleteOrder.StatusCode);
        using var order = await SendAsync(HttpMethod.Put, $"/api/v1/media/collections/{root}/items/order", manage, new { mediaIds = new[] { media } });
        Assert.Equal(HttpStatusCode.OK, order.StatusCode);
        using var filter = await SendAsync(HttpMethod.Get, $"/api/v1/media?collectionId={root}", read);
        Assert.Equal(HttpStatusCode.OK, filter.StatusCode);
        Assert.Contains(media.ToString(), await filter.Content.ReadAsStringAsync());
        using var rename = await SendAsync(HttpMethod.Put, $"/api/v1/media/collections/{root}", manage, new { name = "Renamed" });
        Assert.Equal(HttpStatusCode.OK, rename.StatusCode);
        using var remove = await SendAsync(HttpMethod.Delete, $"/api/v1/media/collections/{root}/items/{media}", manage);
        Assert.Equal(HttpStatusCode.NoContent, remove.StatusCode);
        using var delete = await SendAsync(HttpMethod.Delete, $"/api/v1/media/collections/{child}", manage);
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        using var foreignRead = await SendAsync(HttpMethod.Get, $"/api/v1/media/collections/{root}", Token(otherTenant, ["read", "manage"]));
        Assert.Equal(HttpStatusCode.NotFound, foreignRead.StatusCode);
        using var scopeDenied = await SendAsync(HttpMethod.Post, "/api/v1/media/collections", read, new { name = "Nope" });
        Assert.Equal(HttpStatusCode.Forbidden, scopeDenied.StatusCode);
    }

    [Fact]
    public async Task Profile_images_and_business_media_showcases_are_available_with_expected_shapes()
    {
        var businessId = Guid.NewGuid();
        var tenant = "b:" + businessId;
        var media = await SeedAssetAsync(tenant, "owner", isPublic: true, status: ProcessingStatus.Completed, moderation: ModerationState.Approved);
        var secondMedia = await SeedAssetAsync(tenant, "owner", isPublic: true, status: ProcessingStatus.Completed, moderation: ModerationState.Approved);
        var manage = Token(tenant, ["read", "manage"]);

        using var profile = await SendAsync(HttpMethod.Post, "/api/v1/profile-images", manage, new { mediaId = media, slot = "cover" });
        Assert.Equal(HttpStatusCode.OK, profile.StatusCode);
        Assert.Contains(media.ToString(), await profile.Content.ReadAsStringAsync());
        using var removeProfile = await SendAsync(HttpMethod.Delete, "/api/v1/profile-images", manage, new { slot = "cover" });
        Assert.Equal(HttpStatusCode.NoContent, removeProfile.StatusCode);

        var futureManage = Token(tenant, ["media:manage"]);
        using var primary = await SendAsync(HttpMethod.Put, $"/api/v1/businesses/{businessId}/media/{media}/primary", futureManage);
        Assert.Equal(HttpStatusCode.OK, primary.StatusCode);
        Assert.True((await primary.Content.ReadFromJsonAsync<JsonDocument>())!.RootElement.GetProperty("isPrimary").GetBoolean());
        using var replacement = await SendAsync(HttpMethod.Put, $"/api/v1/businesses/{businessId}/media/{secondMedia}/primary", futureManage);
        Assert.Equal(HttpStatusCode.OK, replacement.StatusCode);
        await using (var primaryScope = factory.Services.CreateAsyncScope())
        {
            var primaryDb = primaryScope.ServiceProvider.GetRequiredService<MediaDb>();
            Assert.False(await primaryDb.MediaAttachments.AnyAsync(x => x.MediaAssetId == media && x.EntityType == "business" && x.Role == "primary"));
            Assert.True(await primaryDb.MediaAttachments.AnyAsync(x => x.MediaAssetId == secondMedia && x.EntityType == "business" && x.Role == "primary"));
        }
        using var order = await SendAsync(HttpMethod.Put, $"/api/v1/businesses/{businessId}/media/order", futureManage, new { mediaIds = new[] { secondMedia, media } });
        Assert.Equal(HttpStatusCode.NoContent, order.StatusCode);
        using var showcaseList = await SendAsync(HttpMethod.Get, $"/api/v1/businesses/{businessId}/media-showcases?page=1&pageSize=10", Token(tenant, ["media:read"]));
        Assert.Equal(HttpStatusCode.OK, showcaseList.StatusCode);
        using var removePrimary = await SendAsync(HttpMethod.Delete, $"/api/v1/businesses/{businessId}/media/primary", futureManage);
        Assert.Equal(HttpStatusCode.NoContent, removePrimary.StatusCode);

        using var create = await SendAsync(HttpMethod.Post, $"/api/v1/businesses/{businessId}/media-showcases", manage, new { title = "Featured", description = "Main gallery", isPublished = true, items = new[] { new { mediaId = media, caption = "Hero" } } });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        using var createdJson = await create.Content.ReadFromJsonAsync<JsonDocument>();
        var showcaseId = createdJson!.RootElement.GetProperty("id").GetGuid();
        Assert.Equal("Hero", createdJson.RootElement.GetProperty("items")[0].GetProperty("caption").GetString());

        using var get = await SendAsync(HttpMethod.Get, $"/api/v1/businesses/{businessId}/media-showcases/{showcaseId}", manage);
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        using var update = await SendAsync(HttpMethod.Patch, $"/api/v1/businesses/{businessId}/media-showcases/{showcaseId}", manage, new { title = "Updated", description = "Updated gallery", isPublished = false, items = new[] { new { mediaId = media, caption = "Updated hero" } } });
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        Assert.Contains("Updated", await update.Content.ReadAsStringAsync());
        using var delete = await SendAsync(HttpMethod.Delete, $"/api/v1/businesses/{businessId}/media-showcases/{showcaseId}", manage);
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
    }

    [Fact]
    public async Task Labels_takedown_and_counter_notice_are_scoped_and_idempotent()
    {
        var tenant = "r10-legal-" + Guid.NewGuid().ToString("N");
        var id = await SeedAssetAsync(tenant, "owner", isPublic: true);
        using var metadata = await SendAsync(HttpMethod.Put, $"/api/v1/media/{id}/metadata", Token(tenant, ["manage"]), new { isAiGenerated = true, label = "synthetic" });
        Assert.Equal(HttpStatusCode.OK, metadata.StatusCode);
        Assert.Contains("synthetic", await metadata.Content.ReadAsStringAsync());
        using var takedownDenied = await SendAsync(HttpMethod.Post, $"/api/v1/media/{id}/moderation/takedown", Token(tenant, ["manage"]), new { claimantReference = "claim-1" });
        Assert.Equal(HttpStatusCode.Forbidden, takedownDenied.StatusCode);
        using var takedown = await SendAsync(HttpMethod.Post, $"/api/v1/media/{id}/moderation/takedown", Token(tenant, ["moderate"]), new { claimantReference = "claim-1" });
        Assert.Equal(HttpStatusCode.OK, takedown.StatusCode);
        using var repeat = await SendAsync(HttpMethod.Post, $"/api/v1/media/{id}/moderation/takedown", Token(tenant, ["moderate"]), new { claimantReference = "claim-1" });
        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        using var delivery = await SendAsync(HttpMethod.Get, $"/api/v1/media/{id}", Token(tenant, ["read"]));
        Assert.Equal(HttpStatusCode.NotFound, delivery.StatusCode);
        var counterId = await SeedAssetAsync(tenant, "owner", isPublic: true);
        using var counter = await SendAsync(HttpMethod.Post, $"/api/v1/media/{counterId}/moderation/counter-notice", Token(tenant, ["moderate"]), new { claimantReference = "claim-2" });
        Assert.Equal(HttpStatusCode.OK, counter.StatusCode);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        Assert.Equal(1, await db.MediaModerationEvents.CountAsync(x => x.MediaAssetId == id && x.Source == "media-takedown"));
        Assert.Equal(1, await db.OutboxEvents.CountAsync(x => x.EventType == "media-takedown" && x.PayloadJson.Contains(id.ToString())));
        Assert.Equal(1, await db.MediaCounterNotices.CountAsync(x => x.MediaAssetId == counterId));
    }

    [Fact]
    public async Task Similar_returns_same_tenant_rows_and_honours_distance_and_limit()
    {
        var tenant = "r10-similar-" + Guid.NewGuid().ToString("N");
        var source = await SeedAssetAsync(tenant, "owner-a", hash: "0000000000000000");
        var same = await SeedAssetAsync(tenant, "owner-b", hash: "0000000000000001");
        var far = await SeedAssetAsync(tenant, "owner-b", hash: "ffffffffffffffff");
        var foreign = await SeedAssetAsync(tenant + "-foreign", "owner-c", hash: "0000000000000000");
        using var positive = await SendAsync(HttpMethod.Get, $"/api/v1/media/{source}/similar?maxDistance=1&limit=1", Token(tenant, ["read"]));
        Assert.Equal(HttpStatusCode.OK, positive.StatusCode);
        var body = await positive.Content.ReadAsStringAsync();
        Assert.Contains(same.ToString(), body);
        Assert.DoesNotContain(far.ToString(), body);
        Assert.DoesNotContain(foreign.ToString(), body);
    }

    private async Task<Guid> SeedAssetAsync(string tenant, string owner, bool isPublic = false, string[]? countries = null, int? minAge = null, ProcessingStatus status = ProcessingStatus.Completed, ModerationState moderation = ModerationState.Approved, string? hash = null, bool withDeliveryObjects = false)
        => await SeedAssetAsync(factory, tenant, owner, isPublic, countries, minAge, status, moderation, hash, withDeliveryObjects);

    private static async Task<Guid> SeedAssetAsync(MediaApiFactory target, string tenant, string owner, bool isPublic = false, string[]? countries = null, int? minAge = null, ProcessingStatus status = ProcessingStatus.Completed, ModerationState moderation = ModerationState.Approved, string? hash = null, bool withDeliveryObjects = false)
    {
        await using var scope = target.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var asset = new MediaAsset { TenantId = tenant, OwnerId = owner, OriginalFileName = "seed.png", DetectedMimeType = "image/png", Extension = ".png", FileSize = 4, MediaType = MediaType.Image, Width = 2, Height = 2, OriginalStorageKey = "originals/" + Guid.NewGuid().ToString("N"), StorageProvider = "local", ProcessingStatus = status, ModerationState = moderation, IsPublic = isPublic, BlockedCountriesJson = System.Text.Json.JsonSerializer.Serialize(countries ?? []), MinViewerAge = minAge, PerceptualHash = hash };
        if (withDeliveryObjects)
        {
            asset.HlsMasterStorageKey = "hls/" + asset.Id.ToString("N") + "/master.m3u8";
            asset.DefaultPosterStorageKey = "posters/" + asset.Id.ToString("N") + "/default.jpg";
            asset.PosterKeysJson = "[\"default\"]";
            asset.Variants.Add(new MediaVariant { Name = "mp4", ContentType = "video/mp4", Size = 1, StorageKey = "variants/" + asset.Id.ToString("N") + "/mp4" });
            asset.Variants.Add(new MediaVariant { Name = "hls-360p", ContentType = "application/vnd.apple.mpegurl", Size = 1, StorageKey = "hls/" + asset.Id.ToString("N") + "/360p/index.m3u8" });
            asset.ProcessingSteps.Add(new MediaProcessingStep { Step = "crop-presets", Status = ProcessingStepStatus.Completed });
        }
        db.MediaAssets.Add(asset);
        await db.SaveChangesAsync();
        return asset.Id;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string route, string token, object? body = null) => await SendAsync(factory.CreateClient(), method, route, token, body);

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string route, string token, object? body = null)
    {
        using var request = new HttpRequestMessage(method, route);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body);
        return await client.SendAsync(request);
    }

    private static string Token(string tenant, string[] scopes, string? country = null, int? age = null, string? owner = null)
    {
        var now = DateTime.UtcNow;
        var claims = new List<Claim> { new(JwtRegisteredClaimNames.Sub, owner ?? "owner"), new("biz", tenant), new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")), new("types", "image/png"), new("maxBytes", "1000000"), new(JwtRegisteredClaimNames.Iat, new DateTimeOffset(now).ToUnixTimeSeconds().ToString()) };
        claims.AddRange(scopes.Select(x => new Claim("scope", x)));
        if (country is not null) claims.Add(new Claim("viewerCountry", country));
        if (age is not null) claims.Add(new Claim("viewerAge", age.Value.ToString()));
        var credentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)), SecurityAlgorithms.HmacSha256);
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken("integration-issuer", "integration-audience", claims, now, now.AddMinutes(10), credentials));
    }

    private sealed record CollectionResponse(Guid Id, string Name, string? Description, Guid? ParentId, int SortOrder, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);
}

public sealed class Round10RestrictionAllowFactory : MediaApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?> { ["Restrictions:OnMissingClaims"] = "Allow" }));
    }
}
