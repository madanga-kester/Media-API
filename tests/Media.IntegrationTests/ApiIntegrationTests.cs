using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Diagnostics;
using Mabiz.Api.MediaIntegration;
using Media.Application;
using Media.Domain;
using Media.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using SkiaSharp;
using Xunit;

public sealed class ApiIntegrationTests : IClassFixture<MediaApiFactory>
{
    private const string Key = "integration-test-signing-key-at-least-32-chars";
    private const string Issuer = "integration-issuer";
    private const string Audience = "integration-audience";
    private readonly MediaApiFactory factory;
    private readonly HttpClient client;

    public ApiIntegrationTests(MediaApiFactory factory) { this.factory = factory; client = factory.CreateClient(); }

    [Fact]
    public async Task Live_health_endpoint_is_available()
    {
        using var response = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Documented_issuer_helper_mints_a_valid_token()
    {
        await using (var identityScope = factory.Services.CreateAsyncScope()) Assert.IsType<Media.Infrastructure.UploadTokenIdentity>(identityScope.ServiceProvider.GetRequiredService<IRequestIdentity>());
        var token = MabizMediaUploadTokenIssuer.Create("owner-a", "business-a", Key, Issuer, Audience, 1000, ["image/png"], ["read"]);
        using var response = await SendAsync(HttpMethod.Get, "/api/v1/media", token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Idempotency_replays_success_and_rejects_changed_request()
    {
        var token = MakeToken("valid", scopes: ["upload"]);
        var key = "integration-idempotency-" + Guid.NewGuid().ToString("N");
        using var firstRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/media/uploads") { Content = JsonContent.Create(new { fileName = "same.png", length = 1, contentType = "image/png" }) };
        firstRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        firstRequest.Headers.Add("Idempotency-Key", key);
        using var first = await client.SendAsync(firstRequest);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var firstBody = await first.Content.ReadAsStringAsync();

        using var retryRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/media/uploads") { Content = JsonContent.Create(new { fileName = "same.png", length = 1, contentType = "image/png" }) };
        retryRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        retryRequest.Headers.Add("Idempotency-Key", key);
        using var retry = await client.SendAsync(retryRequest);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        Assert.Equal("true", retry.Headers.GetValues("Idempotency-Replayed").Single());
        Assert.Equal(firstBody, await retry.Content.ReadAsStringAsync());

        using var changedRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/media/uploads") { Content = JsonContent.Create(new { fileName = "changed.png", length = 1, contentType = "image/png" }) };
        changedRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        changedRequest.Headers.Add("Idempotency-Key", key);
        using var changed = await client.SendAsync(changedRequest);
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
    }

    [Theory]
    [InlineData("tenant", "media:read")]
    [InlineData("businessId", "media:read")]
    [InlineData("business_id", "media:read")]
    [InlineData("biz", "media:manage")]
    public async Task Future_business_claim_and_scope_aliases_are_accepted(string businessClaim, string scope)
    {
        using var response = await SendAsync(HttpMethod.Get, "/api/v1/media", MakeToken("valid", business: "business-alias", scopes: [scope], businessClaim: businessClaim));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("wrong-issuer")]
    [InlineData("wrong-audience")]
    [InlineData("wrong-signature")]
    [InlineData("alg-none")]
    [InlineData("over-lifetime")]
    [InlineData("missing-sub")]
    [InlineData("missing-biz")]
    [InlineData("missing-jti")]
    [InlineData("missing-exp")]
    [InlineData("missing-scope")]
    public async Task Invalid_upload_tokens_fail_closed(string kind)
    {
        using var positive = await SendAsync(HttpMethod.Get, "/api/v1/media", MakeToken("valid"));
        Assert.Equal(HttpStatusCode.OK, positive.StatusCode);
        using var response = await SendAsync(HttpMethod.Get, "/api/v1/media", MakeToken(kind));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Missing_malformed_and_unconfigured_authentication_never_return_500()
    {
        using var missing = await client.GetAsync("/api/v1/media");
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
        using var malformed = await SendAsync(HttpMethod.Get, "/api/v1/media", "not-a-jwt");
        Assert.Equal(HttpStatusCode.Unauthorized, malformed.StatusCode);
    }

    [Fact]
    public async Task Upload_token_max_bytes_is_enforced()
    {
        using var positive = await PostUploadAsync(client, MakeToken("valid", maxBytes: 10));
        Assert.Equal(HttpStatusCode.Created, positive.StatusCode);
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/media/uploads") { Content = JsonContent.Create(new { fileName = "x.png", length = 2, contentType = "image/png" }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", MakeToken("valid", maxBytes: 1));
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Valid_token_with_disallowed_upload_type_is_rejected()
    {
        using var positive = await PostUploadAsync(client, MakeToken("valid", scopes: ["upload"]));
        Assert.Equal(HttpStatusCode.Created, positive.StatusCode);
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/media/uploads") { Content = JsonContent.Create(new { fileName = "x.png", length = 1, contentType = "image/png" }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", MakeToken("disallowed-type", scopes: ["upload"]));
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Replay_is_rejected_across_two_factories_sharing_postgres()
    {
        var token = MakeToken("valid", jti: Guid.NewGuid().ToString("N"));
        using var first = await PostUploadAsync(client, token);
        using var second = await PostUploadAsync(new MediaApiFactory().CreateClient(), token);
        Assert.NotEqual(HttpStatusCode.InternalServerError, first.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, second.StatusCode);
    }

    [Theory]
    [InlineData("/api/v1/media")]
    [InlineData("/api/v1/media/search")]
    [InlineData("/api/v1/media/00000000-0000-0000-0000-000000000001/status")]
    public async Task Read_routes_require_read_or_manage_scope(string route)
    {
        using var response = await SendAsync(HttpMethod.Get, route, MakeToken("valid", scopes: ["upload"]));
        Assert.True(response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Manage_routes_require_manage_scope()
    {
        var id = await SeedAssetAsync("business-a", "owner-a");
        var token = MakeToken("valid", scopes: ["read"]);
        foreach (var request in new[]
        {
            new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/media/{id}"),
            new HttpRequestMessage(HttpMethod.Put, $"/api/v1/media/{id}/metadata") { Content = JsonContent.Create(new { title = "x" }) },
            new HttpRequestMessage(HttpMethod.Post, $"/api/v1/media/{id}/restore"),
            new HttpRequestMessage(HttpMethod.Post, $"/api/v1/media/{id}/retry"),
            new HttpRequestMessage(HttpMethod.Post, $"/api/v1/media/{id}/reprocess"),
            new HttpRequestMessage(HttpMethod.Post, $"/api/v1/media/{id}/cover") { Content = JsonContent.Create(new { posterName = "poster-1" }) }
        })
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await client.SendAsync(request);
            Assert.True(response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound, $"{request.Method} {request.RequestUri} returned {response.StatusCode}");
        }
    }

    [Fact]
    public async Task Business_B_cannot_list_search_read_or_change_business_A_media()
    {
        var id = await SeedAssetAsync("business-a", "owner-a");
        var token = MakeToken("valid", business: "business-b", user: "owner-b", scopes: ["read", "manage"]);
        using var list = await SendAsync(HttpMethod.Get, "/api/v1/media", token);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.DoesNotContain(id.ToString(), await list.Content.ReadAsStringAsync());
        foreach (var request in new[]
        {
            new HttpRequestMessage(HttpMethod.Get, $"/api/v1/media/{id}"),
            new HttpRequestMessage(HttpMethod.Get, $"/api/v1/media/{id}/status"),
            new HttpRequestMessage(HttpMethod.Get, $"/api/v1/media/{id}/variants"),
            new HttpRequestMessage(HttpMethod.Get, $"/api/v1/media/{id}/signed-url"),
            new HttpRequestMessage(HttpMethod.Get, $"/api/v1/media/{id}/playback"),
            new HttpRequestMessage(HttpMethod.Get, $"/api/v1/media/{id}/posters"),
            new HttpRequestMessage(HttpMethod.Put, $"/api/v1/media/{id}/metadata") { Content = JsonContent.Create(new { title = "bad" }) },
            new HttpRequestMessage(HttpMethod.Post, "/api/v1/media/reorder") { Content = JsonContent.Create(new { mediaIds = new[] { id } }) },
            new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/media/{id}"),
            new HttpRequestMessage(HttpMethod.Post, $"/api/v1/media/{id}/restore"),
            new HttpRequestMessage(HttpMethod.Post, $"/api/v1/media/{id}/retry"),
            new HttpRequestMessage(HttpMethod.Post, $"/api/v1/media/{id}/reprocess"),
            new HttpRequestMessage(HttpMethod.Post, $"/api/v1/media/{id}/cover") { Content = JsonContent.Create(new { posterName = "poster-1" }) },
            new HttpRequestMessage(HttpMethod.Post, "/api/v1/media/bulk-delete") { Content = JsonContent.Create(new[] { id }) }
        })
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await client.SendAsync(request);
            Assert.True(response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound, $"{request.Method} {request.RequestUri} returned {response.StatusCode}");
        }
    }

    [Fact]
    public async Task Owning_business_with_right_scopes_can_read_and_manage_media()
    {
        var id = await SeedAssetAsync("business-a", "owner-a");
        var token = MakeToken("valid", business: "business-a", user: "owner-b", scopes: ["read", "manage", "quota"]);
        using var ownerFilter = await SendAsync(HttpMethod.Get, "/api/v1/media?uploadedBy=owner-a", token);
        Assert.Equal(HttpStatusCode.OK, ownerFilter.StatusCode);
        var ownerFilterJson = await ownerFilter.Content.ReadAsStringAsync();
        Assert.Contains("uploadedBy", ownerFilterJson);
        Assert.Contains("owner-a", ownerFilterJson);
        foreach (var route in new[] { "/api/v1/media", "/api/v1/media/search", $"/api/v1/media/{id}", $"/api/v1/media/{id}/status", $"/api/v1/media/{id}/variants", $"/api/v1/media/{id}/signed-url", "/api/v1/media/quota" })
        {
            using var response = await SendAsync(HttpMethod.Get, route, token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        using var metadata = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/media/{id}/metadata") { Content = JsonContent.Create(new { title = "owned" }) };
        metadata.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var metadataResponse = await client.SendAsync(metadata);
        Assert.Equal(HttpStatusCode.OK, metadataResponse.StatusCode);
        using var reorder = new HttpRequestMessage(HttpMethod.Post, "/api/v1/media/reorder") { Content = JsonContent.Create(new { mediaIds = new[] { id } }) };
        reorder.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var reorderResponse = await client.SendAsync(reorder);
        Assert.Equal(HttpStatusCode.NoContent, reorderResponse.StatusCode);
        using var attach = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/media/{id}/attachments") { Content = JsonContent.Create(new { entityType = "product", entityId = "p1", role = "main", sortOrder = 0 }) };
        attach.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var attachResponse = await client.SendAsync(attach);
        Assert.Equal(HttpStatusCode.Created, attachResponse.StatusCode);
        using var byEntity = await SendAsync(HttpMethod.Get, "/api/v1/media/by-entity/product/p1", token);
        Assert.Equal(HttpStatusCode.OK, byEntity.StatusCode);
        using var quota = new HttpRequestMessage(HttpMethod.Put, "/api/v1/media/quota") { Content = JsonContent.Create(new { maxBytes = 1000000, maxFiles = 100 }) };
        quota.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var quotaResponse = await client.SendAsync(quota);
        Assert.Equal(HttpStatusCode.OK, quotaResponse.StatusCode);
        using var cover = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/media/{id}/cover") { Content = JsonContent.Create(new { posterName = "poster-1" }) };
        cover.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var coverResponse = await client.SendAsync(cover);
        Assert.Equal(HttpStatusCode.OK, coverResponse.StatusCode);
        using var retry = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/media/{id}/retry");
        retry.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var retryResponse = await client.SendAsync(retry);
        Assert.Equal(HttpStatusCode.Accepted, retryResponse.StatusCode);
        await MarkJobFailedAsync(id);
        using var reprocess = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/media/{id}/reprocess");
        reprocess.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var reprocessResponse = await client.SendAsync(reprocess);
        Assert.Equal(HttpStatusCode.Accepted, reprocessResponse.StatusCode);
        var restoreId = await SeedAssetAsync("business-a", "owner-a");
        await MarkDeletedAsync(restoreId);
        using var restore = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/media/{restoreId}/restore");
        restore.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var restoreResponse = await client.SendAsync(restore);
        Assert.Equal(HttpStatusCode.NoContent, restoreResponse.StatusCode);
        using var delete = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/media/{restoreId}");
        delete.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var deleteResponse = await client.SendAsync(delete);
        Assert.Equal(HttpStatusCode.NoContent, deleteResponse.StatusCode);
        var bulkId = await SeedAssetAsync("business-a", "owner-a");
        using var bulk = new HttpRequestMessage(HttpMethod.Post, "/api/v1/media/bulk-delete") { Content = JsonContent.Create(new[] { bulkId }) };
        bulk.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var bulkResponse = await client.SendAsync(bulk);
        Assert.Equal(HttpStatusCode.OK, bulkResponse.StatusCode);
    }

    [Fact]
    public async Task Same_business_user_can_manage_another_users_media()
    {
        var id = await SeedAssetAsync("business-a", "owner-a");
        var token = MakeToken("valid", business: "business-a", user: "owner-b", scopes: ["read", "manage"]);
        using var get = await SendAsync(HttpMethod.Get, $"/api/v1/media/{id}", token);
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        using var metadata = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/media/{id}/metadata") { Content = JsonContent.Create(new { title = "edited-by-b" }) };
        metadata.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var metadataResponse = await client.SendAsync(metadata);
        Assert.Equal(HttpStatusCode.OK, metadataResponse.StatusCode);
        using var reorder = new HttpRequestMessage(HttpMethod.Post, "/api/v1/media/reorder") { Content = JsonContent.Create(new { mediaIds = new[] { id } }) };
        reorder.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var reorderResponse = await client.SendAsync(reorder);
        Assert.Equal(HttpStatusCode.NoContent, reorderResponse.StatusCode);
        using var delete = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/media/{id}");
        delete.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var deleteResponse = await client.SendAsync(delete);
        Assert.Equal(HttpStatusCode.NoContent, deleteResponse.StatusCode);
        using var restore = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/media/{id}/restore");
        restore.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var restoreResponse = await client.SendAsync(restore);
        Assert.Equal(HttpStatusCode.NoContent, restoreResponse.StatusCode);
    }

    [Fact]
    public async Task Multipart_custom_cover_enforces_upload_scope_size_types_and_signature()
    {
        await using var clamd = new CleanClamd();
        using var coverFactory = new CleanClamdFactory(clamd.Port);
        using var coverClient = coverFactory.CreateClient();
        var business = "business-cover-" + Guid.NewGuid().ToString("N"); var owner = "owner-cover-" + Guid.NewGuid().ToString("N");
        var id = await SeedAssetAsync(business, owner);
        using var bitmap = new SKBitmap(2, 2); bitmap.Erase(SKColors.Red);
        using var image = SKImage.FromBitmap(bitmap); using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        var png = encoded.ToArray();
        using (var response = await PostMultipartCoverAsync(coverClient, id, png, "cover.png", "image/png", MakeToken("valid", maxBytes: 1000, business: business, user: owner, scopes: ["manage", "upload"]))) Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var foreignBusiness = "business-cover-foreign-" + Guid.NewGuid().ToString("N"); var foreignOwner = "owner-cover-foreign-" + Guid.NewGuid().ToString("N"); var foreignId = await SeedAssetAsync(foreignBusiness, foreignOwner);
        using (var response = await PostMultipartCoverAsync(coverClient, foreignId, png, "foreign.png", "image/png", MakeToken("valid", business: business, user: owner, scopes: ["manage", "upload"]))) Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await AssertRejectedCoverLeavesNoStorageAsync(coverFactory, business, "foreign.png");
        using (var playback = await SendOnAsync(coverClient, HttpMethod.Get, $"/api/v1/media/{id}/playback", MakeToken("valid", business: business, user: owner, scopes: ["read"])))
        {
            Assert.Equal(HttpStatusCode.OK, playback.StatusCode);
            Assert.Contains("posters/default", await playback.Content.ReadAsStringAsync());
        }
        using (var response = await PostMultipartCoverAsync(coverClient, id, png, "cover.png", "image/png", MakeToken("valid", business: business, user: owner, scopes: ["manage"]))) Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using (var response = await PostMultipartCoverAsync(coverClient, id, png, "cover.png", "image/png", MakeToken("valid", maxBytes: 8, business: business, user: owner, scopes: ["manage", "upload"]))) Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using (var response = await PostMultipartCoverAsync(coverClient, id, png, "cover.png", "image/png", MakeToken("disallowed-type", business: business, user: owner, scopes: ["manage", "upload"]))) Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var hostile = Encoding.UTF8.GetBytes("<html><script>alert(1)</script></html>");
        using (var response = await PostMultipartCoverAsync(coverClient, id, hostile, "hostile.jpg", "image/png", MakeToken("valid", business: business, user: owner, scopes: ["manage", "upload"]))) Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertRejectedCoverLeavesNoStorageAsync(coverFactory, business, "hostile.jpg");
        var polyglot = png.Concat(Encoding.UTF8.GetBytes("<script>steal()</script>")).ToArray();
        using (var response = await PostMultipartCoverAsync(coverClient, id, polyglot, "polyglot.png", "image/png", MakeToken("valid", business: business, user: owner, scopes: ["manage", "upload"]))) Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertRejectedCoverLeavesNoStorageAsync(coverFactory, business, "polyglot.png");
        await using (var polyglotScope = factory.Services.CreateAsyncScope())
        {
            var polyglotDb = polyglotScope.ServiceProvider.GetRequiredService<MediaDb>(); var session = await polyglotDb.UploadSessions.Where(x => x.TenantId == business && x.OriginalFileName == "polyglot.png").OrderByDescending(x => x.CreatedAt).FirstAsync();
            Assert.DoesNotContain(session.TempKey, await polyglotScope.ServiceProvider.GetRequiredService<IObjectStorage>().ListKeysAsync(default));
            Assert.False(await polyglotDb.MediaAssets.AnyAsync(x => x.TenantId == business && x.OriginalFileName == "polyglot.png"));
        }
        var videoPath = Path.Combine(Path.GetTempPath(), "cover-video-" + Guid.NewGuid().ToString("N") + ".mp4");
        try
        {
            using (var process = new Process { StartInfo = new ProcessStartInfo { FileName = "ffmpeg", RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false } })
            {
                foreach (var arg in new[] { "-y", "-f", "lavfi", "-i", "color=c=blue:s=64x48:r=12", "-t", "1", "-c:v", "libx264", "-pix_fmt", "yuv420p", videoPath }) process.StartInfo.ArgumentList.Add(arg);
                process.Start(); var errorTask = process.StandardError.ReadToEndAsync(); await process.StandardOutput.ReadToEndAsync(); await process.WaitForExitAsync(); Assert.Equal(0, process.ExitCode); _ = await errorTask;
            }
            var videoBytes = await File.ReadAllBytesAsync(videoPath);
            var bothTypes = MabizMediaUploadTokenIssuer.Create(owner, business, Key, Issuer, Audience, 1000000, ["image/png", "video/mp4"], ["manage", "upload"]);
            using var videoCover = await PostMultipartCoverAsync(coverClient, id, videoBytes, "spoofed.jpg", "image/png", bothTypes);
            Assert.Equal(HttpStatusCode.BadRequest, videoCover.StatusCode); Assert.Contains("image_required", await videoCover.Content.ReadAsStringAsync());
            await AssertRejectedCoverLeavesNoStorageAsync(coverFactory, business, "spoofed.jpg");
        }
        finally { try { File.Delete(videoPath); } catch { } }
        long quotaBeforeScanner; long filesBeforeScanner;
        await using (var quotaScope = factory.Services.CreateAsyncScope()) { var scannerQuotaBefore = await quotaScope.ServiceProvider.GetRequiredService<MediaDb>().StoreQuotas.SingleAsync(x => x.TenantId == business); quotaBeforeScanner = scannerQuotaBefore.UsedBytes; filesBeforeScanner = scannerQuotaBefore.UsedFiles; }
        using (var infectedFactory = new Round3cInfectedCoverFactory())
        using (var infectedClient = infectedFactory.CreateClient())
        using (var response = await PostMultipartCoverAsync(infectedClient, id, png, "infected.png", "image/png", MakeToken("valid", business: business, user: owner, scopes: ["manage", "upload"]))) Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await using (var scannerScope = factory.Services.CreateAsyncScope())
        {
            var scannerDb = scannerScope.ServiceProvider.GetRequiredService<MediaDb>(); var quotaAfterScanner = await scannerDb.StoreQuotas.SingleAsync(x => x.TenantId == business); Assert.Equal(quotaBeforeScanner, quotaAfterScanner.UsedBytes); Assert.Equal(filesBeforeScanner, quotaAfterScanner.UsedFiles);
            var session = await scannerDb.UploadSessions.Where(x => x.TenantId == business && x.OriginalFileName == "infected.png").OrderByDescending(x => x.CreatedAt).FirstAsync();
            Assert.DoesNotContain(session.TempKey, await scannerScope.ServiceProvider.GetRequiredService<IObjectStorage>().ListKeysAsync(default)); Assert.False(await scannerDb.MediaAssets.AnyAsync(x => x.TenantId == business && x.OriginalFileName == "infected.png"));
        }
        var quotaTenant = "business-cover-quota-" + Guid.NewGuid().ToString("N"); var quotaId = await SeedAssetAsync(quotaTenant, "owner-a");
        using (var setQuota = new HttpRequestMessage(HttpMethod.Put, "/api/v1/media/quota") { Content = JsonContent.Create(new { maxBytes = 1, maxFiles = 1 }) })
        {
            setQuota.Headers.Authorization = new AuthenticationHeaderValue("Bearer", MakeToken("valid", business: quotaTenant, user: "owner-a", scopes: ["manage", "quota"])); using var response = await coverClient.SendAsync(setQuota); Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        using (var response = await PostMultipartCoverAsync(coverClient, quotaId, png, "over-quota.png", "image/png", MakeToken("valid", business: quotaTenant, user: "owner-a", scopes: ["manage", "upload"])))
        {
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode); Assert.Contains("quota_exceeded", await response.Content.ReadAsStringAsync());
        }
        await AssertRejectedCoverLeavesNoStorageAsync(coverFactory, quotaTenant, "over-quota.png");
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>(); var asset = await db.MediaAssets.SingleAsync(x => x.Id == id);
        Assert.StartsWith("originals/", asset.DefaultPosterStorageKey);
        Assert.Equal(1, await db.MediaAssets.CountAsync(x => x.TenantId == business && x.OriginalFileName == "cover.png"));
        Assert.False(await db.MediaAssets.AnyAsync(x => x.TenantId == business && x.OriginalFileName == "foreign.png"));
        Assert.False(await db.UploadSessions.AnyAsync(x => x.TenantId == business && x.OriginalFileName == "foreign.png"));
        Assert.Empty(await db.MediaAssets.Where(x => x.TenantId == business && (x.OriginalFileName == "hostile.jpg" || x.OriginalFileName == "spoofed.jpg" || x.OriginalFileName == "infected.png")).ToListAsync());
        var quota = await db.StoreQuotas.SingleAsync(x => x.TenantId == quotaTenant); Assert.Equal(0, quota.UsedBytes); Assert.Equal(0, quota.UsedFiles);
        Assert.DoesNotContain(await db.MediaAssets.Where(x => x.Id == id).Select(x => x.DefaultPosterStorageKey).ToListAsync(), x => x?.Contains("spoofed", StringComparison.OrdinalIgnoreCase) == true);
    }

    [Fact]
    public async Task Multipart_cover_rate_limit_returns_retry_after_and_is_partitioned_by_tenant()
    {
        using var rateFactory = new Round3dCoverRateLimitFactory(); using var rateClient = rateFactory.CreateClient();
        using var bitmap = new SKBitmap(2, 2); bitmap.Erase(SKColors.Green); using var image = SKImage.FromBitmap(bitmap); using var encoded = image.Encode(SKEncodedImageFormat.Png, 100); var png = encoded.ToArray();
        var tenantA = "cover-rate-a-" + Guid.NewGuid().ToString("N"); var ownerA = "cover-rate-owner-a"; var assetA = await SeedAssetAsync(tenantA, ownerA); var tokenA = MakeToken("valid", business: tenantA, user: ownerA, scopes: ["manage", "upload"]);
        using (var positive = await PostMultipartCoverAsync(rateClient, assetA, png, "rate-a.png", "image/png", tokenA)) Assert.Equal(HttpStatusCode.OK, positive.StatusCode);
        using (var limited = await PostMultipartCoverAsync(rateClient, assetA, png, "rate-a-again.png", "image/png", tokenA)) { Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode); Assert.True(limited.Headers.TryGetValues("Retry-After", out var retryValues)); Assert.Equal("60", retryValues!.Single()); }
        await AssertRejectedCoverLeavesNoStorageAsync(rateFactory, tenantA, "rate-a-again.png");
        var tenantB = "cover-rate-b-" + Guid.NewGuid().ToString("N"); var ownerB = "cover-rate-owner-b"; var assetB = await SeedAssetAsync(tenantB, ownerB);
        using var tenantControl = await PostMultipartCoverAsync(rateClient, assetB, png, "rate-b.png", "image/png", MakeToken("valid", business: tenantB, user: ownerB, scopes: ["manage", "upload"])); Assert.Equal(HttpStatusCode.OK, tenantControl.StatusCode);
    }

    [Fact]
    public async Task Cancelled_upload_chunk_removes_partial_file_and_releases_quota()
    {
        var tenant = "cancel-upload-" + Guid.NewGuid().ToString("N"); var owner = "cancel-upload-owner";
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>(); var storage = scope.ServiceProvider.GetRequiredService<Media.Application.IObjectStorage>(); var multipart = scope.ServiceProvider.GetRequiredService<Media.Application.IMultipartUploadStorage>();
        var service = new Media.Application.MediaService(db, storage, multipart, new AllowUploadAuthorization(), scope.ServiceProvider.GetRequiredService<Media.Application.IMalwareScanner>(), scope.ServiceProvider.GetRequiredService<Media.Application.IMediaUploadValidator>(), new Media.Application.UploadPolicy(2 * 1024 * 1024, TimeSpan.FromMinutes(5), new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "image/png" }), new FixedUploadIdentity(owner, tenant), Microsoft.Extensions.Options.Options.Create(new Media.Application.QuotaPolicyOptions()), Microsoft.Extensions.Options.Options.Create(new Media.Application.ModerationUploadOptions()));
        var session = await service.CreateUploadAsync(new Media.Application.CreateUploadRequest("cancelled.png", 1024 * 1024, "image/png", owner, tenant), CancellationToken.None);
        var id = session.Id;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2)); var source = new PartialThenBlockStream();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.AppendAsync(id, source, 0, cts.Token)); Assert.True(source.Sent);
        var quota = await db.StoreQuotas.SingleAsync(x => x.TenantId == tenant); var keys = await storage.ListKeysAsync(default);
        session = await db.UploadSessions.AsNoTracking().SingleAsync(x => x.Id == id);
        Assert.Equal(UploadStatus.Cancelled, session.Status); Assert.Equal(0, quota.UsedBytes); Assert.Equal(0, quota.UsedFiles);
        Assert.DoesNotContain(session.TempKey, keys); Assert.False(File.Exists(Path.Combine(Path.GetTempPath(), "mabiz-media", id.ToString("N") + ".upload")));
    }

    private sealed class FixedUploadIdentity(string owner, string tenant) : Media.Application.IRequestIdentity
    {
        public string? OwnerId => owner;
        public string? TenantId => tenant;
    }

    private sealed class AllowUploadAuthorization : Media.Application.IMediaAuthorization
    {
        public Task<bool> CanUploadAsync(string? ownerId, string? tenantId, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> CanAccessAsync(Media.Domain.MediaAsset asset, string? ownerId, string? tenantId, CancellationToken ct) => Task.FromResult(true);
    }

    private sealed class PartialThenBlockStream : Stream
    {
        private bool sent;
        public bool Sent => sent;
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false; public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (sent) { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); return 0; }
            var count = Math.Min(buffer.Length, 4096); new byte[count].AsMemory().CopyTo(buffer); sent = true; return count;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException(); public override void Flush() => throw new NotSupportedException(); public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException(); public override void SetLength(long value) => throw new NotSupportedException(); public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static async Task AssertRejectedCoverLeavesNoStorageAsync(MediaApiFactory factory, string tenant, string fileName)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var session = await db.UploadSessions.SingleOrDefaultAsync(x => x.TenantId == tenant && x.OriginalFileName == fileName);
        var keys = await scope.ServiceProvider.GetRequiredService<IObjectStorage>().ListKeysAsync(default);
        if (session is not null) Assert.DoesNotContain(session.TempKey, keys);
        Assert.False(await db.MediaAssets.AnyAsync(x => x.TenantId == tenant && x.OriginalFileName == fileName));
    }

    private static async Task<HttpResponseMessage> PostMultipartCoverAsync(HttpClient target, Guid id, byte[] bytes, string fileName, string contentType, string token)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes); file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType); form.Add(file, "file", fileName);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/media/{id}/cover") { Content = form };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await target.SendAsync(request);
    }

    private static Task<HttpResponseMessage> SendOnAsync(HttpClient target, HttpMethod method, string route, string token)
    {
        var request = new HttpRequestMessage(method, route); request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token); return target.SendAsync(request);
    }

    [Fact]
    public async Task Uploaded_by_filter_returns_only_matching_uploads()
    {
        var ownerA = await SeedAssetAsync("business-filter", "owner-a");
        var ownerB = await SeedAssetAsync("business-filter", "owner-b");
        var token = MakeToken("valid", business: "business-filter", user: "owner-b", scopes: ["read"]);
        using var response = await SendAsync(HttpMethod.Get, "/api/v1/media?uploadedBy=owner-a", token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains(ownerA.ToString(), body);
        Assert.DoesNotContain(ownerB.ToString(), body);
    }

    [Fact]
    public async Task Lookup_hides_other_business_and_unknown_ids_and_marks_deleted_unavailable()
    {
        var own = await SeedAssetAsync("business-lookup", "owner-a");
        var other = await SeedAssetAsync("business-other", "owner-z");
        var deleted = await SeedAssetAsync("business-lookup", "owner-z");
        await MarkDeletedAsync(deleted);
        var unknown = Guid.NewGuid();
        var token = MakeToken("valid", business: "business-lookup", user: "owner-b", scopes: ["read"]);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/media/lookup") { Content = JsonContent.Create(new { mediaIds = new[] { own, other, unknown, deleted } }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var items = await response.Content.ReadFromJsonAsync<List<MediaLookupItem>>(new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } });
        Assert.NotNull(items);
        Assert.True(items!.Single(x => x.Id == own).Exists);
        var otherItem = items.Single(x => x.Id == other);
        var unknownItem = items.Single(x => x.Id == unknown);
        Assert.Equal(unknownItem.Exists, otherItem.Exists);
        Assert.Equal(unknownItem.Available, otherItem.Available);
        Assert.Equal(unknownItem.Status, otherItem.Status);
        Assert.Equal(unknownItem.Type, otherItem.Type);
        Assert.True(items.Single(x => x.Id == deleted).Exists);
        Assert.False(items.Single(x => x.Id == deleted).Available);
        using var overLimit = new HttpRequestMessage(HttpMethod.Post, "/api/v1/media/lookup") { Content = JsonContent.Create(new { mediaIds = Enumerable.Repeat(Guid.NewGuid(), 201) }) };
        overLimit.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var overLimitResponse = await client.SendAsync(overLimit);
        Assert.Equal(HttpStatusCode.BadRequest, overLimitResponse.StatusCode);
    }

    [Fact]
    public async Task Summary_is_tenant_scoped_and_requires_read_or_manage()
    {
        await SeedAssetAsync("business-summary-a", "owner-a");
        await SeedAssetAsync("business-summary-b", "owner-b");
        using var response = await SendAsync(HttpMethod.Get, "/api/v1/media/summary", MakeToken("valid", business: "business-summary-a", user: "owner-c", scopes: ["read"]));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("count", body);
        using var forbidden = await SendAsync(HttpMethod.Get, "/api/v1/media/summary", MakeToken("valid", business: "business-summary-a", user: "owner-c", scopes: ["upload"]));
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    [Fact]
    public void Production_startup_rejects_missing_or_short_secrets()
    {
        Assert.ThrowsAny<Exception>(() => new MissingKeyFactory().CreateClient());
        Assert.ThrowsAny<Exception>(() => new ShortKeyFactory().CreateClient());
    }

    [Fact]
    public async Task Correlation_security_headers_cors_allowlist_and_metrics_guard_are_applied()
    {
        using var live = new HttpRequestMessage(HttpMethod.Get, "/health/live"); live.Headers.Add("X-Correlation-Id", "round3f-correlation-1");
        using var response = await client.SendAsync(live);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode); Assert.Equal("round3f-correlation-1", response.Headers.GetValues("X-Correlation-Id").Single());
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single()); Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
        using var preflight = new HttpRequestMessage(HttpMethod.Options, "/api/v1/media"); preflight.Headers.Add("Origin", "https://allowed.test"); preflight.Headers.Add("Access-Control-Request-Method", "GET");
        using var cors = await client.SendAsync(preflight); Assert.Equal("https://allowed.test", cors.Headers.GetValues("Access-Control-Allow-Origin").Single());
        using var denied = new HttpRequestMessage(HttpMethod.Options, "/api/v1/media"); denied.Headers.Add("Origin", "https://denied.test"); denied.Headers.Add("Access-Control-Request-Method", "GET");
        using var deniedResponse = await client.SendAsync(denied); Assert.False(deniedResponse.Headers.Contains("Access-Control-Allow-Origin"));
        using var hidden = await client.GetAsync("/metrics"); Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        using var metrics = new HttpRequestMessage(HttpMethod.Get, "/metrics"); metrics.Headers.Add("X-Metrics-Key", "test-metrics-access-key-32-characters"); using var shown = await client.SendAsync(metrics);
        Assert.Equal(HttpStatusCode.OK, shown.StatusCode); Assert.Contains("mabiz_processing_queue_depth", await shown.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Route_specific_body_limits_return_413_for_cover_upload_lookup_and_bulk_delete()
    {
        using (var response = await client.PostAsync($"/api/v1/media/{Guid.NewGuid()}/cover", new ByteArrayContent(new byte[20 * 1024 * 1024 + 1]))) Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        using (var response = await client.PostAsync("/api/v1/media/uploads", new ByteArrayContent(new byte[1024 * 1024 + 1]))) Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        using (var response = await client.PostAsync("/api/v1/media/lookup", new ByteArrayContent(new byte[1024 * 1024 + 1]))) Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        using (var response = await client.PostAsync("/api/v1/media/bulk-delete", new ByteArrayContent(new byte[1024 * 1024 + 1]))) Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task Production_unhandled_database_error_returns_generic_redacted_body()
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings__MediaDb"] = "Host=127.0.0.1;Port=1;Database=unavailable;Username=media;Password=round3g-production-database-password",
            ["Storage__Provider"] = "local", ["Media__Auth__UploadTokenSigningKey"] = "round3g-production-upload-signing-key-at-least-32",
            ["Media__Auth__Issuer"] = "round3g-issuer", ["Media__Auth__Audience"] = "round3g-audience",
            ["Delivery__SigningSecret"] = "round3g-production-delivery-signing-secret-at-least-32",
            ["Metrics__AccessKey"] = "round3g-production-metrics-access-key-at-least-32",
            ["Media__Auth__TenantIdPattern"] = "mabiz-strict"
        };
        var previous = settings.Keys.ToDictionary(key => key, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var pair in settings) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            using var production = new Round3gProductionErrorFactory();
            using var productionClient = production.CreateClient();
            var token = MabizMediaUploadTokenIssuer.Create("service", "biz_0123456789abcdef0123456789abcdef", "round3g-production-upload-signing-key-at-least-32", "round3g-issuer", "round3g-audience", 1024, ["image/png"], ["read"]);
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/media?page=1&pageSize=10");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await productionClient.SendAsync(request);
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.Equal("{\"error\":\"internal_error\"}", body);
            Assert.DoesNotContain("Npgsql", body);
            Assert.DoesNotContain("Exception", body);
            Assert.DoesNotContain("/home/", body);
        }
        finally { foreach (var pair in previous) Environment.SetEnvironmentVariable(pair.Key, pair.Value); }
    }

    [Fact]
    public void Production_configuration_rejects_missing_or_default_secrets()
    {
        var missing = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:MediaDb"] = "Host=localhost;Database=media;Username=media;Password=media" }).Build();
        Assert.Throws<InvalidOperationException>(() => ProductionConfiguration.Validate(missing, "Production"));
        var valid = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:MediaDb"] = "Host=localhost;Database=media;Username=media;Password=prod-database-password",
            ["Media:Auth:UploadTokenSigningKey"] = "production-upload-signing-key-32-characters",
            ["Media:Auth:Issuer"] = "production-issuer",
            ["Media:Auth:Audience"] = "production-audience",
            ["Media:Auth:TenantIdPattern"] = "mabiz-strict",
            ["Delivery:SigningSecret"] = "production-delivery-signing-secret-32-characters",
            ["Metrics:AccessKey"] = "production-metrics-access-key-32-characters",
            ["Storage:Provider"] = "local"
        }).Build();
        var missingIssuer = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:MediaDb"] = "Host=localhost;Database=media;Username=media;Password=prod-database-password",
            ["Media:Auth:UploadTokenSigningKey"] = "production-upload-signing-key-32-characters",
            ["Media:Auth:Audience"] = "production-audience",
            ["Delivery:SigningSecret"] = "production-delivery-signing-secret-32-characters",
            ["Metrics:AccessKey"] = "production-metrics-access-key-32-characters",
            ["Storage:Provider"] = "local"
        }).Build();
        Assert.Throws<InvalidOperationException>(() => ProductionConfiguration.Validate(missingIssuer, "Production"));
        ProductionConfiguration.Validate(valid, "Production");
    }

    [Fact]
    public void Upload_tokens_accept_a_previous_signing_key_during_rotation()
    {
        var token = MakeToken("valid");
        var options = new UploadAuthOptions { UploadTokenSigningKey = "production-current-signing-key-32-characters", Issuer = Issuer, Audience = Audience };
        Assert.True(UploadTokenIdentity.ValidateTokenForTests(token, options, Key, out var subject, out _, out _));
        Assert.Equal("owner-a", subject);
        Assert.False(UploadTokenIdentity.ValidateTokenForTests(token, options, null, out _, out _, out _));
    }

    [Fact]
    public async Task Expired_worker_lease_resets_processing_job_to_retryable()
    {
        var asset = new MediaAsset { TenantId = "round3f-stuck-" + Guid.NewGuid().ToString("N"), OwnerId = "owner", OriginalFileName = "stuck.png", DetectedMimeType = "image/png", FileSize = 1, OriginalStorageKey = "stuck" , ProcessingStatus = ProcessingStatus.Running };
        var liveAsset = new MediaAsset { TenantId = "round3f-stuck-live-" + Guid.NewGuid().ToString("N"), OwnerId = "owner", OriginalFileName = "live.png", DetectedMimeType = "image/png", FileSize = 1, OriginalStorageKey = "live", ProcessingStatus = ProcessingStatus.Running };
        await using var scope = factory.Services.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var job = new MediaProcessingJob { MediaAsset = asset, Status = ProcessingStatus.Running, StartedAt = DateTimeOffset.UtcNow.AddHours(-2), LockedUntil = DateTimeOffset.UtcNow.AddHours(-1) };
        var liveJob = new MediaProcessingJob { MediaAsset = liveAsset, Status = ProcessingStatus.Running, StartedAt = DateTimeOffset.UtcNow, LockedUntil = DateTimeOffset.UtcNow.AddHours(1) };
        db.MediaAssets.AddRange(asset, liveAsset); db.MediaProcessingJobs.AddRange(job, liveJob); db.MediaProcessingSteps.Add(new MediaProcessingStep { MediaAssetId = asset.Id, Step = "image", Status = ProcessingStepStatus.Running, LockedUntil = DateTimeOffset.UtcNow.AddHours(-1) }); await db.SaveChangesAsync();
        var recoveredBefore = RuntimeCounters.RecoveredStuckJobs;
        Assert.Equal(1, await StuckProcessingRecoveryWorker.RecoverStuckAsync(db, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(30), CancellationToken.None));
        Assert.Equal(recoveredBefore + 1, RuntimeCounters.RecoveredStuckJobs);
        Assert.Equal(ProcessingStatus.Pending, job.Status); Assert.Equal(ProcessingStatus.Pending, asset.ProcessingStatus); Assert.Equal("worker_lease_expired", job.LastError);
        Assert.Equal(ProcessingStepStatus.Pending, (await db.MediaProcessingSteps.SingleAsync(x => x.MediaAssetId == asset.Id)).Status);
        Assert.Equal(ProcessingStatus.Running, liveJob.Status); Assert.Equal(ProcessingStatus.Running, liveAsset.ProcessingStatus);
        Assert.Equal(0, await db.OutboxEvents.CountAsync(x => x.PayloadJson.Contains(asset.Id.ToString())));
    }

    [Fact]
    public async Task Production_disables_openapi_and_swagger_routes()
    {
        var values = new Dictionary<string, string?>
        {
            ["ConnectionStrings__MediaDb"] = "Host=127.0.0.1;Port=5432;Database=mabiz_media;Username=mabiz;Password=round3f-production-test-database-password",
            ["Storage__Provider"] = "local", ["Media__Auth__UploadTokenSigningKey"] = "round3f-production-upload-signing-key-at-least-32",
            ["Media__Auth__Issuer"] = "integration-issuer", ["Media__Auth__Audience"] = "integration-audience",
            ["Delivery__SigningSecret"] = "round3f-production-delivery-signing-secret-at-least-32",
            ["Metrics__AccessKey"] = "round3f-production-metrics-access-key-at-least-32",
            ["Media__Auth__TenantIdPattern"] = "mabiz-strict"
        };
        var old = values.Keys.ToDictionary(x => x, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var pair in values) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            using var production = new Round3fProductionFactory(); using var productionClient = production.CreateClient();
            using var openapi = await productionClient.GetAsync("/openapi/v1.json"); Assert.Equal(HttpStatusCode.NotFound, openapi.StatusCode);
            using var swagger = await productionClient.GetAsync("/swagger"); Assert.Equal(HttpStatusCode.NotFound, swagger.StatusCode);
        }
        finally { foreach (var pair in old) Environment.SetEnvironmentVariable(pair.Key, pair.Value); }
    }

    private async Task<Guid> SeedAssetAsync(string tenant, string owner)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var asset = new MediaAsset { TenantId = tenant, OwnerId = owner, OriginalFileName = "seed.png", DetectedMimeType = "image/png", FileSize = 10, MediaType = MediaType.Image, OriginalStorageKey = "seed", PosterKeysJson = "[\"poster-1\"]", DefaultPosterStorageKey = "poster-1" };
        db.MediaAssets.Add(asset);
        db.MediaProcessingJobs.Add(new MediaProcessingJob { MediaAsset = asset, Status = ProcessingStatus.Failed });
        await db.SaveChangesAsync();
        return asset.Id;
    }

    private async Task MarkJobFailedAsync(Guid id)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var job = await db.MediaProcessingJobs.SingleAsync(x => x.MediaAssetId == id);
        job.Status = ProcessingStatus.Failed;
        await db.SaveChangesAsync();
    }

    private async Task MarkDeletedAsync(Guid id)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var asset = await db.MediaAssets.SingleAsync(x => x.Id == id);
        asset.IsDeleted = true;
        await db.SaveChangesAsync();
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string route, string token)
    {
        var request = new HttpRequestMessage(method, route);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> PostUploadAsync(HttpClient target, string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/media/uploads") { Content = JsonContent.Create(new { fileName = "x.png", length = 1, contentType = "image/png" }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await target.SendAsync(request);
    }

    private static string MakeToken(string kind, string? jti = null, long maxBytes = 1000, string? business = null, string? user = null, string[]? scopes = null, string? businessClaim = null)
    {
        var now = DateTimeOffset.UtcNow;
        var claims = new List<Claim>();
        if (kind != "missing-sub") claims.Add(new Claim(JwtRegisteredClaimNames.Sub, user ?? "owner-a"));
        if (kind != "missing-biz") claims.Add(new Claim(businessClaim ?? "biz", business ?? "business-a"));
        if (kind != "missing-jti") claims.Add(new Claim(JwtRegisteredClaimNames.Jti, jti ?? Guid.NewGuid().ToString("N")));
        if (kind != "missing-scope") claims.AddRange((scopes ?? ["read", "upload", "manage"]).Select(x => new Claim("scope", x)));
        claims.Add(new Claim("types", kind == "disallowed-type" ? "video/mp4" : "image/png"));
        claims.Add(new Claim("maxBytes", maxBytes.ToString()));
        if (kind != "missing-exp" && kind != "expired") claims.Add(new Claim(JwtRegisteredClaimNames.Exp, now.Add(TimeSpan.FromMinutes(10)).ToUnixTimeSeconds().ToString()));
        claims.Add(new Claim(JwtRegisteredClaimNames.Iat, now.Add(kind == "over-lifetime" ? TimeSpan.FromMinutes(-16) : TimeSpan.Zero).ToUnixTimeSeconds().ToString()));
        if (kind == "alg-none")
        {
            var header = Base64UrlEncoder.Encode("{\"alg\":\"none\",\"typ\":\"JWT\"}");
            var payload = Base64UrlEncoder.Encode(System.Text.Json.JsonSerializer.Serialize(claims.GroupBy(x => x.Type).ToDictionary(x => x.Key, x => x.Last().Value)));
            return $"{header}.{payload}.";
        }
        var issuer = kind == "wrong-issuer" ? "wrong" : Issuer;
        var audience = kind == "wrong-audience" ? "wrong" : Audience;
        var signingKey = kind == "wrong-signature" ? "wrong-signing-key-that-is-at-least-32-chars" : Key;
        var credentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey)), SecurityAlgorithms.HmacSha256);
        var expiry = kind == "expired" ? now.AddMinutes(-1).UtcDateTime : now.AddMinutes(10).UtcDateTime;
        var notBefore = kind == "expired" ? (DateTime?)null : now.UtcDateTime;
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(issuer, audience, claims, notBefore, kind == "missing-exp" ? null : expiry, credentials));
    }
}

public class MediaApiFactory : WebApplicationFactory<Program>
{
    private static readonly object DatabaseGate = new();
    private static string? ownedConnection;
    private static string? ownedDatabase;
    static MediaApiFactory()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => DropOwnedDatabase();
    }

    public MediaApiFactory()
    {
        Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Development");
        lock (DatabaseGate)
        {
            if (ownedConnection is null)
            {
                var configured = Environment.GetEnvironmentVariable("ConnectionStrings__MediaDb");
                if (!string.IsNullOrWhiteSpace(configured))
                {
                    ownedConnection = configured;
                }
                else
                {
                    var baseConnection = new NpgsqlConnectionStringBuilder("Host=127.0.0.1;Port=5432;Database=postgres;Username=mabiz;Password=mabiz");
                    ownedDatabase = "mabiz_media_test_" + Guid.NewGuid().ToString("N");
                    using (var connection = new NpgsqlConnection(baseConnection.ConnectionString))
                    {
                        connection.Open();
                        using var command = connection.CreateCommand();
                        command.CommandText = "CREATE DATABASE \"" + ownedDatabase + "\"";
                        command.ExecuteNonQuery();
                    }
                    baseConnection.Database = ownedDatabase;
                    ownedConnection = baseConnection.ConnectionString;
                }
            }
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("Media:Auth:UploadTokenSigningKey", "integration-test-signing-key-at-least-32-chars");
        builder.UseSetting("Media:Auth:Issuer", "integration-issuer");
        builder.UseSetting("Media:Auth:Audience", "integration-audience");
        builder.UseSetting("Delivery:SigningSecret", "delivery-signing-secret-at-least-32-chars");
        builder.UseSetting("ConnectionStrings:MediaDb", ownedConnection ?? throw new InvalidOperationException("Test database connection was not initialized."));
        builder.ConfigureLogging(logging => logging.AddConsole().SetMinimumLevel(LogLevel.Warning));
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(BaseConfiguration()));
        builder.ConfigureTestServices(services => services.AddCors(options => options.AddPolicy("configured-origins", policy => policy.WithOrigins("https://allowed.test").AllowAnyHeader().AllowAnyMethod())));
        MigrateDatabase();
    }

    private static void DropOwnedDatabase()
    {
        lock (DatabaseGate)
        {
            if (ownedDatabase is null) return;
            try
            {
                var admin = new NpgsqlConnectionStringBuilder("Host=127.0.0.1;Port=5432;Database=postgres;Username=mabiz;Password=mabiz");
                using var connection = new NpgsqlConnection(admin.ConnectionString);
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "DROP DATABASE IF EXISTS \"" + ownedDatabase + "\" WITH (FORCE)";
                command.ExecuteNonQuery();
            }
            catch { }
            ownedDatabase = null;
            ownedConnection = null;
        }
    }

    private static void MigrateDatabase()
    {
        lock (DatabaseGate)
        {
            if (string.IsNullOrWhiteSpace(ownedConnection)) throw new InvalidOperationException("Test database connection was not initialized.");
            var options = new DbContextOptionsBuilder<MediaDb>().UseNpgsql(ownedConnection).Options;
            using var db = new MediaDb(options);
            db.Database.Migrate();
        }
    }

    protected static Dictionary<string, string?> BaseConfiguration() => new()
    {
        ["ConnectionStrings:MediaDb"] = ownedConnection ?? Environment.GetEnvironmentVariable("ConnectionStrings__MediaDb") ?? "Host=127.0.0.1;Port=5432;Database=mabiz_media;Username=mabiz;Password=mabiz",
        ["ASPNETCORE_ENVIRONMENT"] = "Development", ["Storage:Provider"] = "local", ["Storage:RootPath"] = Path.Combine(Path.GetTempPath(), "mabiz-media-integration"), ["ClamAV:Enabled"] = "false", ["Media:Auth:UploadTokenSigningKey"] = "integration-test-signing-key-at-least-32-chars", ["Media:Auth:Issuer"] = "integration-issuer", ["Media:Auth:Audience"] = "integration-audience", ["Delivery:SigningSecret"] = "delivery-signing-secret-at-least-32-chars", ["Metrics:AccessKey"] = "test-metrics-access-key-32-characters", ["Cors:AllowedOrigins:0"] = "https://allowed.test"
    };
}

public class Round3fProductionFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        builder.ConfigureAppConfiguration((_, config) => { config.Sources.Clear(); config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:MediaDb"] = "Host=127.0.0.1;Port=5432;Database=mabiz_media;Username=mabiz;Password=round3f-production-test-database-password",
            ["Storage:Provider"] = "local", ["Storage:RootPath"] = Path.Combine(Path.GetTempPath(), "mabiz-round3f-production"),
            ["Media:Auth:UploadTokenSigningKey"] = "round3f-production-upload-signing-key-at-least-32",
            ["Media:Auth:Issuer"] = "integration-issuer", ["Media:Auth:Audience"] = "integration-audience",
            ["Delivery:SigningSecret"] = "round3f-production-delivery-signing-secret-at-least-32",
            ["Metrics:AccessKey"] = "round3f-production-metrics-access-key-at-least-32",
            ["Cors:AllowedOrigins:0"] = "https://allowed.test",
            ["Processing:Variants:0:Name"] = "small", ["Processing:Variants:0:MaxWidth"] = "640", ["Processing:Variants:0:MaxHeight"] = "640", ["Processing:Variants:0:Format"] = "webp", ["Processing:Variants:0:Quality"] = "80",
            ["Processing:HlsRenditions:0:Name"] = "360p", ["Processing:HlsRenditions:0:Height"] = "360", ["Processing:HlsRenditions:0:MaxWidth"] = "640",
            ["Processing:HlsRenditions:1:Name"] = "720p", ["Processing:HlsRenditions:1:Height"] = "720", ["Processing:HlsRenditions:1:MaxWidth"] = "1280",
            ["Processing:HlsRenditions:2:Name"] = "1080p", ["Processing:HlsRenditions:2:Height"] = "1080", ["Processing:HlsRenditions:2:MaxWidth"] = "1920"
        }); });
    }
}

public sealed class Round3gProductionErrorFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.Sources.Clear();
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:MediaDb"] = "Host=127.0.0.1;Port=1;Database=unavailable;Username=media;Password=round3g-database-password-at-least-32",
                ["Storage:Provider"] = "local", ["Storage:RootPath"] = Path.Combine(Path.GetTempPath(), "round3g-production-error-storage"),
                ["ClamAV:Enabled"] = "false", ["Media:Auth:UploadTokenSigningKey"] = "round3g-production-upload-signing-key-at-least-32",
                ["Media:Auth:Issuer"] = "round3g-issuer", ["Media:Auth:Audience"] = "round3g-audience",
                ["Delivery:SigningSecret"] = "round3g-production-delivery-signing-secret-at-least-32",
                ["Metrics:AccessKey"] = "round3g-production-metrics-access-key-at-least-32",
                ["Processing:Variants:0:Name"] = "small", ["Processing:Variants:0:MaxWidth"] = "640", ["Processing:Variants:0:MaxHeight"] = "640", ["Processing:Variants:0:Format"] = "webp", ["Processing:Variants:0:Quality"] = "80",
                ["Processing:HlsRenditions:0:Name"] = "360p", ["Processing:HlsRenditions:0:Height"] = "360", ["Processing:HlsRenditions:0:MaxWidth"] = "640",
                ["Processing:HlsRenditions:1:Name"] = "720p", ["Processing:HlsRenditions:1:Height"] = "720", ["Processing:HlsRenditions:1:MaxWidth"] = "1280",
                ["Processing:HlsRenditions:2:Name"] = "1080p", ["Processing:HlsRenditions:2:Height"] = "1080", ["Processing:HlsRenditions:2:MaxWidth"] = "1920"
            });
        });
    }
}

public sealed class MissingKeyFactory : MediaApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder) { builder.UseEnvironment("Production"); builder.ConfigureAppConfiguration((_, config) => { var values = BaseConfiguration(); values.Remove("Media:Auth:UploadTokenSigningKey"); values.Remove("Delivery:SigningSecret"); config.AddInMemoryCollection(values); }); }
}

public sealed class ShortKeyFactory : MediaApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder) { builder.UseEnvironment("Production"); builder.ConfigureAppConfiguration((_, config) => { var values = BaseConfiguration(); values["Media:Auth:UploadTokenSigningKey"] = "short"; values["Delivery:SigningSecret"] = "short"; config.AddInMemoryCollection(values); }); }
}

public sealed class Round3dCoverRateLimitFactory : MediaApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?> { ["RateLimiting:UploadSessionsPerMinute"] = "1" }));
        builder.ConfigureTestServices(services => services.AddSingleton<IMalwareScanner, AlwaysCleanScanner>());
    }
}

public sealed class Round3cInfectedCoverFactory : MediaApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services => { services.RemoveAll<IMalwareScanner>(); services.AddSingleton<IMalwareScanner, AlwaysInfectedCoverScanner>(); });
    }
}

public sealed class AlwaysInfectedCoverScanner : IMalwareScanner
{
    public Task<ScanResult> ScanAsync(Stream content, CancellationToken ct) => Task.FromResult(new ScanResult(false, "test infection"));
}
