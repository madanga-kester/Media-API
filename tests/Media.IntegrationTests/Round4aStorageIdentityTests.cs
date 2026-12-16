using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Mabiz.Api.MediaIntegration;
using Media.Application;
using Media.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Media.IntegrationTests;

public sealed class Round4aStorageIdentityTests(MediaApiFactory factory) : IClassFixture<MediaApiFactory>
{
    [Fact]
    public async Task Variant_delivery_for_wrong_storage_provider_returns_not_found()
    {
        var tenant = "round4a-storage-" + Guid.NewGuid().ToString("N");
        var id = Guid.NewGuid();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            db.MediaAssets.Add(new MediaAsset
            {
                Id = id,
                TenantId = tenant,
                OwnerId = "round4a-owner",
                StorageProvider = "s3",
                OriginalFileName = "provider-mismatch.png",
                DetectedMimeType = "image/png",
                Extension = ".png",
                FileSize = 1,
                MediaType = MediaType.Image,
                OriginalStorageKey = "round4a/not-present"
            });
            db.MediaVariants.Add(new MediaVariant
            {
                MediaAssetId = id,
                Name = "small",
                ContentType = "image/png",
                Size = 1,
                StorageKey = "round4a/not-present-variant"
            });
            await db.SaveChangesAsync();
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/media/{id}/variants/small");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", MabizMediaUploadTokenIssuer.Create(
            "round4a-owner", tenant, "integration-test-signing-key-at-least-32-chars", "integration-issuer", "integration-audience", 1000, ["image/png"], ["read"]));
        using var response = await factory.CreateClient().SendAsync(request);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Moderation_block_requires_scope_and_writes_one_tenant_scoped_history_audit_and_outbox_event()
    {
        var tenant = "round4a-moderation-" + Guid.NewGuid().ToString("N");
        var id = Guid.NewGuid();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            db.MediaAssets.Add(new MediaAsset { Id = id, TenantId = tenant, OwnerId = "moderator", OriginalFileName = "review.png", DetectedMimeType = "image/png", Extension = ".png", FileSize = 1, MediaType = MediaType.Image, OriginalStorageKey = "round4a/review" });
            await db.SaveChangesAsync();
        }
        var client = factory.CreateClient();
        using (var denied = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/media/{id}/moderation/block") { Content = JsonContent.Create(new { reasonCode = "manual_review" }) })
        {
            denied.Headers.Authorization = new AuthenticationHeaderValue("Bearer", MabizMediaUploadTokenIssuer.Create("moderator", tenant, "integration-test-signing-key-at-least-32-chars", "integration-issuer", "integration-audience", 1000, ["image/png"], ["read", "manage"]));
            using var response = await client.SendAsync(denied);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
        using (var isolated = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/media/{id}/moderation/block") { Content = JsonContent.Create(new { reasonCode = "manual_review" }) })
        {
            isolated.Headers.Authorization = new AuthenticationHeaderValue("Bearer", MabizMediaUploadTokenIssuer.Create("moderator", tenant + "-other", "integration-test-signing-key-at-least-32-chars", "integration-issuer", "integration-audience", 1000, ["image/png"], ["moderate"]));
            using var response = await client.SendAsync(isolated);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        using (var allowed = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/media/{id}/moderation/block") { Content = JsonContent.Create(new { reasonCode = "manual_review" }) })
        {
            allowed.Headers.Authorization = new AuthenticationHeaderValue("Bearer", MabizMediaUploadTokenIssuer.Create("moderator", tenant, "integration-test-signing-key-at-least-32-chars", "integration-issuer", "integration-audience", 1000, ["image/png"], ["moderate"]));
            using var response = await client.SendAsync(allowed);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            var asset = await db.MediaAssets.SingleAsync(x => x.Id == id);
            Assert.Equal(ModerationState.Blocked, asset.ModerationState);
            Assert.Equal(1, await db.MediaModerationEvents.CountAsync(x => x.MediaAssetId == id && x.TenantId == tenant));
            Assert.Equal(1, await db.MediaAuditLogs.CountAsync(x => x.MediaAssetId == id && x.Action == "moderation_blocked"));
            Assert.Equal(1, await db.OutboxEvents.CountAsync(x => x.EventType == "media-blocked" && x.TenantId == tenant));
        }
    }
}
