using System.Collections.Concurrent;
using System.Diagnostics;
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
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using SkiaSharp;
using Xunit;

namespace Media.IntegrationTests;

public sealed class Round4a1ModerationTests
{
    private const string Key = "integration-test-signing-key-at-least-32-chars";
    private const string Issuer = "integration-issuer";
    private const string Audience = "integration-audience";
    private const string Secret = "delivery-signing-secret-at-least-32-chars";

    [Fact]
    public async Task Video_above_threshold_is_held_and_no_delivery_route_serves_it_until_approved()
    {
        var tenant = "round4a1-hold-" + Guid.NewGuid().ToString("N");
        var scanner = new RecordingScanner(_ => new ContentSafetyResult([new ContentSafetyScore("violence", 0.95)], false));
        using var factory = new ModerationFactory(scanner, new ModerationSettings { Mode = "Hold", Threshold = 0.8 });
        var root = Path.Combine(Path.GetTempPath(), "round4a1-hold-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var video = Path.Combine(root, "clip.mp4");
            await RunToolAsync("ffmpeg", ["-y", "-f", "lavfi", "-i", "testsrc=size=320x180:rate=12", "-t", "5", "-c:v", "libx264", "-pix_fmt", "yuv420p", video]);
            var id = await SeedAsync(factory, tenant, video, "video/mp4", ".mp4", MediaType.Video, isPublic: true);
            await RunWorkersAsync(factory, [id]);

            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
                var asset = await db.MediaAssets.AsNoTracking().SingleAsync(x => x.Id == id);
                Assert.Equal(ProcessingStatus.Completed, asset.ProcessingStatus);
                Assert.Equal(ModerationState.PendingReview, asset.ModerationState);
                Assert.Equal("safety_threshold", asset.ModerationReason);
                Assert.Equal("risky", asset.ModerationScanVerdict);
                Assert.NotNull(asset.ModerationScannedAt);
                Assert.True(await db.MediaVariants.AnyAsync(x => x.MediaAssetId == id && x.Name == "hls-master"));
                var step = await db.MediaProcessingSteps.AsNoTracking().SingleAsync(x => x.MediaAssetId == id && x.Step == "safety-scan");
                Assert.Equal(ProcessingStepStatus.Completed, step.Status);
                Assert.False(string.IsNullOrWhiteSpace(step.OutputsJson));
                using var outputs = JsonDocument.Parse(step.OutputsJson!);
                Assert.Equal("risky", outputs.RootElement.GetProperty("verdict").GetString());
                Assert.True(outputs.RootElement.GetProperty("frames").GetArrayLength() > 0);
                Assert.Equal(1, await db.MediaModerationEvents.CountAsync(x => x.MediaAssetId == id && x.ToState == ModerationState.PendingReview));
                Assert.Equal(1, await db.MediaAuditLogs.CountAsync(x => x.MediaAssetId == id && x.Action == "moderation_pendingreview"));
                Assert.Equal(1, await db.OutboxEvents.CountAsync(x => x.EventType == "media-held" && x.PayloadJson.Contains(id.ToString())));
            }

            using var client = factory.CreateClient();
            var reader = Token(tenant, "reader", ["read"]);
            var moderator = Token(tenant, "moderator", ["read", "moderate"]);
            foreach (var path in PrivateDeliveryPaths(id))
            {
                using var hidden = await SendAsync(client, HttpMethod.Get, path, reader);
                Assert.True(hidden.StatusCode == HttpStatusCode.NotFound, $"{path} returned {(int)hidden.StatusCode} for a read token");
            }
            foreach (var path in PublicDeliveryPaths(id))
            {
                using var anonymous = await client.GetAsync(path);
                Assert.True(anonymous.StatusCode == HttpStatusCode.NotFound, $"{path} returned {(int)anonymous.StatusCode} without a token");
            }
            using (var detail = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{id}", reader)) Assert.Equal(HttpStatusCode.NotFound, detail.StatusCode);
            using (var listed = await SendAsync(client, HttpMethod.Get, "/api/v1/media", reader))
            {
                using var body = JsonDocument.Parse(await listed.Content.ReadAsStringAsync());
                Assert.DoesNotContain(body.RootElement.GetProperty("items").EnumerateArray(), x => x.GetProperty("id").GetGuid() == id);
            }
            using (var filtered = await SendAsync(client, HttpMethod.Get, "/api/v1/media?moderationState=PendingReview", reader))
            {
                Assert.Equal(HttpStatusCode.OK, filtered.StatusCode);
                using var body = JsonDocument.Parse(await filtered.Content.ReadAsStringAsync());
                Assert.Contains(body.RootElement.GetProperty("items").EnumerateArray(), x => x.GetProperty("id").GetGuid() == id);
            }
            using (var moderated = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{id}", moderator)) Assert.Equal(HttpStatusCode.OK, moderated.StatusCode);
            using (var variant = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{id}/variants/mp4", moderator)) Assert.Equal(HttpStatusCode.OK, variant.StatusCode);
            using (var poster = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{id}/posters/default", moderator)) Assert.Equal(HttpStatusCode.OK, poster.StatusCode);
            using (var master = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{id}/hls/master.m3u8", moderator)) Assert.Equal(HttpStatusCode.OK, master.StatusCode);

            using (var approve = await SendAsync(client, HttpMethod.Post, $"/api/v1/media/{id}/moderation/approve", moderator)) Assert.Equal(HttpStatusCode.OK, approve.StatusCode);
            using (var variant = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{id}/variants/mp4", reader)) Assert.Equal(HttpStatusCode.OK, variant.StatusCode);
            using (var anonymous = await client.GetAsync($"/api/v1/media/{id}/variants/mp4")) Assert.Equal(HttpStatusCode.OK, anonymous.StatusCode);
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
                Assert.Equal(1, await db.MediaModerationEvents.CountAsync(x => x.MediaAssetId == id && x.ToState == ModerationState.Approved));
                Assert.Equal(1, await db.OutboxEvents.CountAsync(x => x.EventType == "media-approved" && x.PayloadJson.Contains(id.ToString())));
            }
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task Below_threshold_scores_are_recorded_and_asset_stays_approved()
    {
        var tenant = "round4a1-clean-" + Guid.NewGuid().ToString("N");
        var scanner = new RecordingScanner(_ => new ContentSafetyResult([new ContentSafetyScore("violence", 0.2)], false));
        using var factory = new ModerationFactory(scanner, new ModerationSettings { Mode = "Scan", Threshold = 0.8 });
        var id = await SeedAsync(factory, tenant, PngBytes(), "image/png", ".png", MediaType.Image);
        await RunWorkersAsync(factory, [id]);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var asset = await db.MediaAssets.AsNoTracking().SingleAsync(x => x.Id == id);
        Assert.Equal(ModerationState.Approved, asset.ModerationState);
        Assert.Equal("clean", asset.ModerationScanVerdict);
        var scores = await db.MediaModerationScores.AsNoTracking().Where(x => x.MediaAssetId == id).ToListAsync();
        Assert.Single(scores);
        Assert.Equal("original", scores[0].Source);
        Assert.Equal("violence", scores[0].Category);
        Assert.Equal(0.2, scores[0].Score, 3);
        Assert.False(scores[0].Risky);
        Assert.Equal(0, await db.MediaModerationEvents.CountAsync(x => x.MediaAssetId == id));
        Assert.Equal(0, await db.OutboxEvents.CountAsync(x => x.EventType == "media-held" && x.PayloadJson.Contains(id.ToString())));
        Assert.Equal(ProcessingStepStatus.Completed, (await db.MediaProcessingSteps.AsNoTracking().SingleAsync(x => x.MediaAssetId == id && x.Step == "safety-scan")).Status);
    }

    [Fact]
    public async Task Provider_failure_holds_by_default_and_allows_when_configured()
    {
        var heldTenant = "round4a1-provider-hold-" + Guid.NewGuid().ToString("N");
        var heldScanner = new RecordingScanner(_ => throw new HttpRequestException("safety provider unreachable"));
        using (var factory = new ModerationFactory(heldScanner, new ModerationSettings { Mode = "Hold", MaxScanAttempts = 1 }))
        {
            var id = await SeedAsync(factory, heldTenant, PngBytes(), "image/png", ".png", MediaType.Image);
            await RunWorkersAsync(factory, [id]);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            var asset = await db.MediaAssets.AsNoTracking().SingleAsync(x => x.Id == id);
            Assert.Equal(ProcessingStatus.Completed, asset.ProcessingStatus);
            Assert.Equal(ModerationState.PendingReview, asset.ModerationState);
            Assert.Equal("safety_provider_failure", asset.ModerationReason);
            Assert.Equal("provider_error", asset.ModerationScanVerdict);
            Assert.Equal(1, await db.MediaModerationEvents.CountAsync(x => x.MediaAssetId == id && x.ToState == ModerationState.PendingReview));
            Assert.Equal(1, await db.OutboxEvents.CountAsync(x => x.EventType == "media-held" && x.PayloadJson.Contains(id.ToString())));
            Assert.Equal(0, await db.MediaModerationScores.CountAsync(x => x.MediaAssetId == id));
            var step = await db.MediaProcessingSteps.AsNoTracking().SingleAsync(x => x.MediaAssetId == id && x.Step == "safety-scan");
            Assert.Equal(ProcessingStepStatus.Completed, step.Status);
            Assert.False(string.IsNullOrWhiteSpace(step.LastError));
            using var client = factory.CreateClient();
            using var hidden = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{id}/variants/320w", Token(heldTenant, "reader", ["read"]));
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        }

        var allowedTenant = "round4a1-provider-allow-" + Guid.NewGuid().ToString("N");
        var allowedScanner = new RecordingScanner(_ => throw new HttpRequestException("safety provider unreachable"));
        using (var factory = new ModerationFactory(allowedScanner, new ModerationSettings { Mode = "Hold", OnProviderFailure = "Allow", MaxScanAttempts = 1 }))
        {
            var id = await SeedAsync(factory, allowedTenant, PngBytes(), "image/png", ".png", MediaType.Image);
            await RunWorkersAsync(factory, [id]);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            var asset = await db.MediaAssets.AsNoTracking().SingleAsync(x => x.Id == id);
            Assert.Equal(ModerationState.Approved, asset.ModerationState);
            Assert.Equal("provider_error", asset.ModerationScanVerdict);
            Assert.Equal(0, await db.MediaModerationEvents.CountAsync(x => x.MediaAssetId == id));
            Assert.Equal(0, await db.OutboxEvents.CountAsync(x => x.EventType == "media-held" && x.PayloadJson.Contains(id.ToString())));
            using var client = factory.CreateClient();
            using var visible = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{id}/variants/320w", Token(allowedTenant, "reader", ["read"]));
            Assert.Equal(HttpStatusCode.OK, visible.StatusCode);
        }
    }

    [Fact]
    public async Task Video_frames_and_posters_are_scanned_and_frame_files_are_removed()
    {
        var tenant = "round4a1-frames-" + Guid.NewGuid().ToString("N");
        var scanner = new RecordingScanner(_ => new ContentSafetyResult([new ContentSafetyScore("violence", 0.1)], false));
        using var factory = new ModerationFactory(scanner, new ModerationSettings { Mode = "Scan", VideoFrameIntervalSeconds = 2, VideoMaxSampledFrames = 3 });
        var root = Path.Combine(Path.GetTempPath(), "round4a1-frames-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var frameRoot = Path.Combine(Path.GetTempPath(), "mabiz-moderation-frames");
        var before = Directory.Exists(frameRoot) ? Directory.GetDirectories(frameRoot).Length : 0;
        try
        {
            var video = Path.Combine(root, "clip.mp4");
            await RunToolAsync("ffmpeg", ["-y", "-f", "lavfi", "-i", "testsrc=size=320x180:rate=12", "-t", "6", "-c:v", "libx264", "-pix_fmt", "yuv420p", video]);
            var id = await SeedAsync(factory, tenant, video, "video/mp4", ".mp4", MediaType.Video);
            await RunWorkersAsync(factory, [id]);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            var sources = await db.MediaModerationScores.AsNoTracking().Where(x => x.MediaAssetId == id).Select(x => x.Source).ToListAsync();
            Assert.Equal(1, sources.Count(x => x == "original"));
            Assert.Equal(3, sources.Count(x => x.StartsWith("poster-", StringComparison.Ordinal)));
            Assert.Equal(3, sources.Count(x => x.StartsWith("frame-", StringComparison.Ordinal)));
            Assert.Equal(7, sources.Count);
            var step = await db.MediaProcessingSteps.AsNoTracking().SingleAsync(x => x.MediaAssetId == id && x.Step == "safety-scan");
            using var outputs = JsonDocument.Parse(step.OutputsJson!);
            Assert.Equal(3, outputs.RootElement.GetProperty("frames").GetArrayLength());
            var after = Directory.Exists(frameRoot) ? Directory.GetDirectories(frameRoot).Length : 0;
            Assert.Equal(before, after);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task Blocklisted_hash_blocks_before_processing_and_never_serves_the_file()
    {
        var tenant = "round4a1-blocklist-" + Guid.NewGuid().ToString("N");
        var scanner = new RecordingScanner(_ => new ContentSafetyResult([], false));
        using var factory = new ModerationFactory(scanner, new ModerationSettings { Mode = "Scan" });
        var blockedBytes = PngBytes();
        var hash = Convert.ToHexString(SHA256.HashData(blockedBytes)).ToLowerInvariant();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            if (!await db.BlockedHashes.AnyAsync(x => x.Sha256 == hash)) { db.BlockedHashes.Add(new BlockedHash { Sha256 = hash, ReasonCode = "known_malicious", AddedBy = "round4a1" }); await db.SaveChangesAsync(); }
        }
        var id = await SeedAsync(factory, tenant, blockedBytes, "image/png", ".png", MediaType.Image);
        var controlId = await SeedAsync(factory, tenant, PngBytes(), "image/png", ".png", MediaType.Image);
        await RunWorkersAsync(factory, [id, controlId]);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            var asset = await db.MediaAssets.AsNoTracking().SingleAsync(x => x.Id == id);
            Assert.Equal(ModerationState.Blocked, asset.ModerationState);
            Assert.Equal("known_malicious", asset.ModerationReason);
            Assert.Equal(0, await db.MediaVariants.CountAsync(x => x.MediaAssetId == id && x.Name != "original"));
            Assert.Equal(1, await db.MediaModerationEvents.CountAsync(x => x.MediaAssetId == id && x.ToState == ModerationState.Blocked && x.Source == "hash_list"));
            Assert.Equal(1, await db.MediaAuditLogs.CountAsync(x => x.MediaAssetId == id && x.Action == "moderation_blocked"));
            Assert.Equal(1, await db.OutboxEvents.CountAsync(x => x.EventType == "media-blocked" && x.PayloadJson.Contains(id.ToString())));
            Assert.Equal(0, await db.MediaModerationScores.CountAsync(x => x.MediaAssetId == id));
            Assert.Equal(ProcessingStatus.Completed, (await db.MediaAssets.AsNoTracking().SingleAsync(x => x.Id == controlId)).ProcessingStatus);
        }
        using var client = factory.CreateClient();
        var reader = Token(tenant, "reader", ["read"]);
        var moderator = Token(tenant, "moderator", ["read", "moderate"]);
        foreach (var path in new[] { $"/api/v1/media/{id}", $"/api/v1/media/{id}/variants/original", $"/api/v1/media/{id}/variants/320w", SignedDownloadPath(id, "original"), $"/api/v1/media/{id}/status" })
        {
            using var response = await SendAsync(client, HttpMethod.Get, path, reader);
            Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{path} returned {(int)response.StatusCode}");
        }
        using (var detail = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{id}/moderation", moderator))
        {
            Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
            using var body = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
            Assert.Equal(nameof(ModerationState.Blocked), body.RootElement.GetProperty("moderationState").GetString());
        }
        using (var control = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{controlId}/variants/320w", reader)) Assert.Equal(HttpStatusCode.OK, control.StatusCode);
        using (var blocked = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{id}/variants/320w", reader)) Assert.Equal(HttpStatusCode.NotFound, blocked.StatusCode);
    }

    [Fact]
    public async Task Moderation_endpoints_require_moderate_scope_and_tenant_isolation()
    {
        var tenant = "round4a1-scope-" + Guid.NewGuid().ToString("N");
        var other = tenant + "-other";
        var scanner = new RecordingScanner(_ => new ContentSafetyResult([new ContentSafetyScore("violence", 0.1)], false));
        using var factory = new ModerationFactory(scanner, new ModerationSettings { Mode = "Scan" });
        var id = await SeedAsync(factory, tenant, PngBytes(), "image/png", ".png", MediaType.Image);
        await RunWorkersAsync(factory, [id]);
        using var client = factory.CreateClient();
        var reader = Token(tenant, "reader", ["read"]);
        var manager = Token(tenant, "manager", ["manage"]);
        var uploader = Token(tenant, "uploader", ["upload"]);
        var moderator = Token(tenant, "moderator", ["read", "moderate"]);
        var foreignModerator = Token(other, "moderator", ["read", "moderate"]);

        foreach (var token in new[] { reader, manager, uploader })
        {
            using var queue = await SendAsync(client, HttpMethod.Get, "/api/v1/media/moderation", token);
            Assert.Equal(HttpStatusCode.Forbidden, queue.StatusCode);
            using var detail = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{id}/moderation", token);
            Assert.Equal(HttpStatusCode.Forbidden, detail.StatusCode);
            using var approve = await SendAsync(client, HttpMethod.Post, $"/api/v1/media/{id}/moderation/approve", token);
            Assert.Equal(HttpStatusCode.Forbidden, approve.StatusCode);
            using var hold = await SendAsync(client, HttpMethod.Post, $"/api/v1/media/{id}/moderation/hold", token);
            Assert.Equal(HttpStatusCode.Forbidden, hold.StatusCode);
            using var block = await SendAsync(client, HttpMethod.Post, $"/api/v1/media/{id}/moderation/block", token);
            Assert.Equal(HttpStatusCode.Forbidden, block.StatusCode);
        }
        using (var foreign = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{id}/moderation", foreignModerator)) Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        using (var foreignApprove = await SendAsync(client, HttpMethod.Post, $"/api/v1/media/{id}/moderation/approve", foreignModerator)) Assert.Equal(HttpStatusCode.NotFound, foreignApprove.StatusCode);
        using (var detail = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{id}/moderation", moderator))
        {
            Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
            using var body = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
            Assert.Equal("clean", body.RootElement.GetProperty("scanVerdict").GetString());
            var scores = body.RootElement.GetProperty("scores").EnumerateArray().ToList();
            Assert.Single(scores);
            Assert.Equal("original", scores[0].GetProperty("source").GetString());
            Assert.Equal("violence", scores[0].GetProperty("category").GetString());
        }
        using (var hold = await SendAsync(client, HttpMethod.Post, $"/api/v1/media/{id}/moderation/hold", moderator)) Assert.Equal(HttpStatusCode.OK, hold.StatusCode);
        using (var detail = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{id}/moderation", moderator))
        {
            using var body = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
            Assert.Equal(nameof(ModerationState.PendingReview), body.RootElement.GetProperty("moderationState").GetString());
            Assert.Single(body.RootElement.GetProperty("history").EnumerateArray());
        }
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            Assert.Equal(1, await db.MediaModerationEvents.CountAsync(x => x.MediaAssetId == id));
            Assert.Equal(1, await db.MediaAuditLogs.CountAsync(x => x.MediaAssetId == id));
            Assert.Equal(1, await db.OutboxEvents.CountAsync(x => x.EventType == "media-held" && x.PayloadJson.Contains(id.ToString())));
        }
        using (var block = await SendAsync(client, HttpMethod.Post, $"/api/v1/media/{id}/moderation/block", moderator)) Assert.Equal(HttpStatusCode.OK, block.StatusCode);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            Assert.Equal(2, await db.MediaModerationEvents.CountAsync(x => x.MediaAssetId == id));
            Assert.Equal(2, await db.MediaAuditLogs.CountAsync(x => x.MediaAssetId == id));
            Assert.Equal(1, await db.OutboxEvents.CountAsync(x => x.EventType == "media-blocked" && x.PayloadJson.Contains(id.ToString())));
        }
    }

    [Fact]
    public async Task Hold_new_uploads_starts_every_new_asset_in_pending_review_and_keeps_quota()
    {
        var tenant = "round4a1-newupload-" + Guid.NewGuid().ToString("N");
        var scanner = new RecordingScanner(_ => new ContentSafetyResult([], false));
        using var factory = new ModerationFactory(scanner, new ModerationSettings { Mode = "Off", HoldNewUploads = true });
        using var client = factory.CreateClient();
        var bytes = PngBytes();
        var token = Token(tenant, "owner", ["upload", "read", "moderate"]);
        using var created = await SendJsonAsync(client, HttpMethod.Post, "/api/v1/media/uploads", new { fileName = "new.png", length = bytes.Length, contentType = "image/png" }, token);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var uploadId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        using (var patch = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/media/uploads/{uploadId}") { Content = new ByteArrayContent(bytes) })
        {
            patch.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            patch.Headers.Add("Upload-Offset", "0");
            using var patched = await client.SendAsync(patch);
            Assert.Equal(HttpStatusCode.OK, patched.StatusCode);
        }
        using var complete = await SendJsonAsync(client, HttpMethod.Post, $"/api/v1/media/uploads/{uploadId}/complete", new { }, token);
        Assert.Equal(HttpStatusCode.Accepted, complete.StatusCode);
        var id = (await complete.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            var asset = await db.MediaAssets.AsNoTracking().SingleAsync(x => x.Id == id);
            Assert.Equal(ModerationState.PendingReview, asset.ModerationState);
            Assert.Equal("new_upload_review", asset.ModerationReason);
            var quota = await db.StoreQuotas.AsNoTracking().SingleAsync(x => x.TenantId == tenant);
            Assert.Equal(1, quota.UsedFiles);
            Assert.Equal(bytes.Length, quota.UsedBytes);
        }
        await RunWorkersAsync(factory, [id]);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            var asset = await db.MediaAssets.AsNoTracking().SingleAsync(x => x.Id == id);
            Assert.Equal(ModerationState.PendingReview, asset.ModerationState);
            Assert.Equal(ProcessingStatus.Completed, asset.ProcessingStatus);
            var quota = await db.StoreQuotas.AsNoTracking().SingleAsync(x => x.TenantId == tenant);
            Assert.Equal(1, quota.UsedFiles);
            Assert.Equal(bytes.Length, quota.UsedBytes);
            var step = await db.MediaProcessingSteps.AsNoTracking().SingleAsync(x => x.MediaAssetId == id && x.Step == "safety-scan");
            Assert.Equal(ProcessingStepStatus.Completed, step.Status);
            using var outputs = JsonDocument.Parse(step.OutputsJson!);
            Assert.Equal("mode_off", outputs.RootElement.GetProperty("skipped").GetString());
        }
        var reader = Token(tenant, "reader", ["read"]);
        using (var listed = await SendAsync(client, HttpMethod.Get, "/api/v1/media", reader))
        {
            using var body = JsonDocument.Parse(await listed.Content.ReadAsStringAsync());
            Assert.DoesNotContain(body.RootElement.GetProperty("items").EnumerateArray(), x => x.GetProperty("id").GetGuid() == id);
        }
        using (var hidden = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{id}/variants/320w", reader)) Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        using (var approve = await SendAsync(client, HttpMethod.Post, $"/api/v1/media/{id}/moderation/approve", token)) Assert.Equal(HttpStatusCode.OK, approve.StatusCode);
        using (var visible = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{id}/variants/320w", reader)) Assert.Equal(HttpStatusCode.OK, visible.StatusCode);
    }

    [Fact]
    public async Task Blocked_retention_purge_removes_rows_and_files_and_respects_references_and_quota()
    {
        var tenant = "round4a1-purge-" + Guid.NewGuid().ToString("N");
        var scanner = new RecordingScanner(_ => new ContentSafetyResult([], false));
        using var factory = new ModerationFactory(scanner, new ModerationSettings { Mode = "Off" });
        var blockedId = Guid.NewGuid();
        var sharedId = Guid.NewGuid();
        var sharedKey = $"originals/round4a1/{blockedId:N}.png";
        var variantKey = $"variants/{blockedId:N}/small.webp";
        var sharedBytes = PngBytes();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
            await using (var content = new MemoryStream(sharedBytes)) await storage.PutAsync(sharedKey, content, "image/png", default);
            await using (var content = new MemoryStream(sharedBytes)) await storage.PutAsync(variantKey, content, "image/webp", default);
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            db.MediaAssets.Add(new MediaAsset { Id = blockedId, TenantId = tenant, OwnerId = "owner", OriginalFileName = "blocked.png", DetectedMimeType = "image/png", Extension = ".png", FileSize = sharedBytes.Length, MediaType = MediaType.Image, OriginalStorageKey = sharedKey, ProcessingStatus = ProcessingStatus.Completed, ModerationState = ModerationState.Blocked, ModerationReason = "manual", ModeratedAt = DateTimeOffset.UtcNow.AddDays(-31), ModeratedBy = "moderator" });
            db.MediaVariants.Add(new MediaVariant { MediaAssetId = blockedId, Name = "small", ContentType = "image/webp", Size = sharedBytes.Length, StorageKey = variantKey });
            db.MediaAssets.Add(new MediaAsset { Id = sharedId, TenantId = tenant, OwnerId = "owner", OriginalFileName = "shared.png", DetectedMimeType = "image/png", Extension = ".png", FileSize = sharedBytes.Length, MediaType = MediaType.Image, OriginalStorageKey = sharedKey, ProcessingStatus = ProcessingStatus.Completed });
            db.StoreQuotas.Add(new StoreQuota { TenantId = tenant, MaxBytes = 1_000_000, MaxFiles = 10, UsedBytes = sharedBytes.Length * 2, UsedFiles = 2 });
            await db.SaveChangesAsync();
        }
        await RunPurgeAsync(factory, blockedId);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
            Assert.False(await db.MediaAssets.AnyAsync(x => x.Id == blockedId));
            Assert.False(await db.MediaVariants.AnyAsync(x => x.MediaAssetId == blockedId));
            Assert.True(await db.MediaAssets.AnyAsync(x => x.Id == sharedId));
            Assert.True(await storage.ExistsAsync(sharedKey, default));
            Assert.False(await storage.ExistsAsync(variantKey, default));
            var quota = await db.StoreQuotas.AsNoTracking().SingleAsync(x => x.TenantId == tenant);
            Assert.Equal(1, quota.UsedFiles);
            Assert.Equal(sharedBytes.Length, quota.UsedBytes);
        }
        await RunPurgeOnceAsync(factory);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            var quota = await db.StoreQuotas.AsNoTracking().SingleAsync(x => x.TenantId == tenant);
            Assert.Equal(1, quota.UsedFiles);
            Assert.Equal(sharedBytes.Length, quota.UsedBytes);
        }
    }

    [Fact]
    public async Task Safety_scan_resumes_after_a_forced_failure_without_duplicate_scores()
    {
        var tenant = "round4a1-resume-" + Guid.NewGuid().ToString("N");
        var scanner = new RecordingScanner(call => call == 1 ? throw new HttpRequestException("transient provider failure") : new ContentSafetyResult([new ContentSafetyScore("violence", 0.1)], false));
        using var factory = new ModerationFactory(scanner, new ModerationSettings { Mode = "Hold", MaxScanAttempts = 3 });
        var id = await SeedAsync(factory, tenant, PngBytes(), "image/png", ".png", MediaType.Image);
        await RunWorkersAsync(factory, [id], TimeSpan.FromSeconds(60));
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var asset = await db.MediaAssets.AsNoTracking().SingleAsync(x => x.Id == id);
        Assert.Equal(ProcessingStatus.Completed, asset.ProcessingStatus);
        Assert.Equal(ModerationState.Approved, asset.ModerationState);
        Assert.Equal("clean", asset.ModerationScanVerdict);
        var job = await db.MediaProcessingJobs.AsNoTracking().SingleAsync(x => x.MediaAssetId == id);
        Assert.Equal(2, job.Attempts);
        Assert.Equal(2, scanner.Calls);
        Assert.Single(await db.MediaModerationScores.AsNoTracking().Where(x => x.MediaAssetId == id).ToListAsync());
        Assert.Equal(0, await db.MediaModerationEvents.CountAsync(x => x.MediaAssetId == id));
        Assert.Equal(1, await db.OutboxEvents.CountAsync(x => x.EventType == "media-ready" && x.PayloadJson.Contains(id.ToString())));
        var step = await db.MediaProcessingSteps.AsNoTracking().SingleAsync(x => x.MediaAssetId == id && x.Step == "safety-scan");
        Assert.Equal(ProcessingStepStatus.Completed, step.Status);
    }

    [Fact]
    public async Task Two_workers_never_scan_the_same_asset_twice()
    {
        var tenant = "round4a1-concurrent-" + Guid.NewGuid().ToString("N");
        var scanner = new BlockingScanner();
        using var factory = new ModerationFactory(scanner, new ModerationSettings { Mode = "Hold", Threshold = 0.8 });
        var id = await SeedAsync(factory, tenant, PngBytes(), "image/png", ".png", MediaType.Image);
        await using var firstScope = factory.Services.CreateAsyncScope();
        await using var secondScope = factory.Services.CreateAsyncScope();
        var firstDb = firstScope.ServiceProvider.GetRequiredService<MediaDb>();
        var firstAsset = await firstDb.MediaAssets.SingleAsync(x => x.Id == id);
        var firstTask = firstScope.ServiceProvider.GetRequiredService<SafetyScanService>().RunAsync(firstDb, firstAsset, [], 1, CancellationToken.None);
        await scanner.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var secondDb = secondScope.ServiceProvider.GetRequiredService<MediaDb>();
        var secondAsset = await secondDb.MediaAssets.SingleAsync(x => x.Id == id);
        var second = await secondScope.ServiceProvider.GetRequiredService<SafetyScanService>().RunAsync(secondDb, secondAsset, [], 1, CancellationToken.None);
        Assert.False(second.Owned);
        Assert.True(second.Skipped || second.Sources == 0);
        scanner.Release.TrySetResult();
        var first = await firstTask;
        Assert.True(first.Owned);
        Assert.Equal(1, scanner.Calls);
        await using var checkScope = factory.Services.CreateAsyncScope();
        var checkDb = checkScope.ServiceProvider.GetRequiredService<MediaDb>();
        Assert.Single(await checkDb.MediaModerationScores.AsNoTracking().Where(x => x.MediaAssetId == id).ToListAsync());
        var step = await checkDb.MediaProcessingSteps.AsNoTracking().SingleAsync(x => x.MediaAssetId == id && x.Step == "safety-scan");
        Assert.Equal(ProcessingStepStatus.Completed, step.Status);
    }

    [Fact]
    public async Task Mode_off_leaves_assets_approved_and_marks_the_step_skipped()
    {
        var tenant = "round4a1-off-" + Guid.NewGuid().ToString("N");
        var scanner = new RecordingScanner(_ => new ContentSafetyResult([new ContentSafetyScore("violence", 0.99)], false));
        using var factory = new ModerationFactory(scanner, new ModerationSettings { Mode = "Off", Threshold = 0.1 });
        var id = await SeedAsync(factory, tenant, PngBytes(), "image/png", ".png", MediaType.Image);
        await RunWorkersAsync(factory, [id]);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var asset = await db.MediaAssets.AsNoTracking().SingleAsync(x => x.Id == id);
        Assert.Equal(ProcessingStatus.Completed, asset.ProcessingStatus);
        Assert.Equal(ModerationState.Approved, asset.ModerationState);
        Assert.Null(asset.ModerationScanVerdict);
        Assert.Equal(0, scanner.Calls);
        Assert.Equal(0, await db.MediaModerationScores.CountAsync(x => x.MediaAssetId == id));
        var step = await db.MediaProcessingSteps.AsNoTracking().SingleAsync(x => x.MediaAssetId == id && x.Step == "safety-scan");
        Assert.Equal(ProcessingStepStatus.Completed, step.Status);
        using var outputs = JsonDocument.Parse(step.OutputsJson!);
        Assert.Equal("mode_off", outputs.RootElement.GetProperty("skipped").GetString());
        using var client = factory.CreateClient();
        using var visible = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/{id}/variants/320w", Token(tenant, "reader", ["read"]));
        Assert.Equal(HttpStatusCode.OK, visible.StatusCode);
    }

    private static IEnumerable<string> PrivateDeliveryPaths(Guid id)
    {
        yield return $"/api/v1/media/{id}/variants/320w";
        yield return $"/api/v1/media/{id}/variants/mp4";
        yield return $"/api/v1/media/{id}/variants";
        yield return $"/api/v1/media/{id}/download/original";
        yield return $"/api/v1/media/{id}/signed-url";
        yield return $"/api/v1/media/{id}/hls/master.m3u8";
        yield return $"/api/v1/media/{id}/hls/360p/index.m3u8";
        yield return $"/api/v1/media/{id}/hls/360p/segment-00000.ts";
        yield return $"/api/v1/media/{id}/playback";
        yield return $"/api/v1/media/{id}/posters";
        yield return $"/api/v1/media/{id}/posters/default";
        yield return $"/api/v1/media/{id}/status";
        yield return SignedDownloadPath(id, "original");
    }

    private static IEnumerable<string> PublicDeliveryPaths(Guid id)
    {
        yield return $"/api/v1/media/{id}/variants/320w";
        yield return $"/api/v1/media/{id}/variants/mp4";
        yield return $"/api/v1/media/{id}/hls/master.m3u8";
        yield return $"/api/v1/media/{id}/hls/360p/index.m3u8";
        yield return $"/api/v1/media/{id}/hls/360p/segment-00000.ts";
        yield return $"/api/v1/media/{id}/playback";
        yield return $"/api/v1/media/{id}/posters";
        yield return $"/api/v1/media/{id}/posters/default";
        yield return SignedDownloadPath(id, "original");
    }

    private static string SignedDownloadPath(Guid id, string name)
    {
        var expires = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
        var path = $"/api/v1/media/download/{id}/{name}";
        var signature = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes($"{path}|{expires}"))).ToLowerInvariant();
        return $"{path}?expires={expires}&signature={signature}";
    }

    private static async Task<Guid> SeedAsync(MediaApiFactory factory, string tenant, byte[] bytes, string mime, string extension, MediaType type, bool isPublic = false)
    {
        var id = Guid.NewGuid();
        var key = $"originals/round4a1/{id:N}{extension}";
        await using var scope = factory.Services.CreateAsyncScope();
        var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
        await using (var content = new MemoryStream(bytes)) await storage.PutAsync(key, content, mime, default);
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var asset = new MediaAsset { Id = id, TenantId = tenant, OwnerId = "owner", OriginalFileName = "seed" + extension, DetectedMimeType = mime, Extension = extension, FileSize = bytes.Length, MediaType = type, OriginalStorageKey = key, IsPublic = isPublic };
        db.MediaAssets.Add(asset);
        db.MediaProcessingJobs.Add(new MediaProcessingJob { MediaAssetId = id, MediaAsset = asset });
        db.MediaProcessingSteps.AddRange(Steps(id));
        await db.SaveChangesAsync();
        return id;
    }

    private static async Task<Guid> SeedAsync(MediaApiFactory factory, string tenant, string path, string mime, string extension, MediaType type, bool isPublic = false) => await SeedAsync(factory, tenant, await File.ReadAllBytesAsync(path), mime, extension, type, isPublic);

    private static IEnumerable<MediaProcessingStep> Steps(Guid id) => new[] { "validate", "hash", "scan", "transcode-ladder", "hls", "posters", "placeholders", "safety-scan" }.Select(step => new MediaProcessingStep { MediaAssetId = id, Step = step });

    private static async Task RunWorkersAsync(MediaApiFactory factory, IReadOnlyCollection<Guid> ids, TimeSpan? timeout = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var worker = new ProcessingWorker(scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(), scope.ServiceProvider.GetRequiredService<IObjectStorage>(), scope.ServiceProvider.GetRequiredService<ILogger<ProcessingWorker>>());
        using var cts = new CancellationTokenSource();
        await worker.StartAsync(cts.Token);
        var limit = (int)((timeout ?? TimeSpan.FromSeconds(120)).TotalMilliseconds / 100);
        try
        {
            for (var i = 0; i < limit; i++)
            {
                await Task.Delay(100);
                await using var check = factory.Services.CreateAsyncScope();
                var db = check.ServiceProvider.GetRequiredService<MediaDb>();
                var states = await db.MediaAssets.Where(x => ids.Contains(x.Id)).Select(x => x.ProcessingStatus).ToListAsync();
                if (states.Count == ids.Count && states.All(x => x is ProcessingStatus.Completed or ProcessingStatus.Failed)) return;
            }
            throw new TimeoutException("Round 4a1 worker did not finish");
        }
        finally { cts.Cancel(); await worker.StopAsync(CancellationToken.None); }
    }

    private static async Task RunPurgeAsync(MediaApiFactory factory, Guid id)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var worker = new SoftDeletePurgeWorker(scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(), scope.ServiceProvider.GetRequiredService<IObjectStorage>(), Options.Create(new LifecycleOptions { DeletedRetentionDays = 30 }), Options.Create(new ModerationOptions { BlockedRetentionDays = 30 }), scope.ServiceProvider.GetRequiredService<ILogger<SoftDeletePurgeWorker>>());
        using var cts = new CancellationTokenSource();
        await worker.StartAsync(cts.Token);
        try
        {
            for (var i = 0; i < 100; i++)
            {
                await Task.Delay(100);
                await using var check = factory.Services.CreateAsyncScope();
                if (!await check.ServiceProvider.GetRequiredService<MediaDb>().MediaAssets.AnyAsync(x => x.Id == id)) return;
            }
            throw new TimeoutException("Round 4a1 purge did not remove the blocked asset");
        }
        finally { cts.Cancel(); await worker.StopAsync(CancellationToken.None); }
    }

    private static async Task RunPurgeOnceAsync(MediaApiFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var worker = new SoftDeletePurgeWorker(scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(), scope.ServiceProvider.GetRequiredService<IObjectStorage>(), Options.Create(new LifecycleOptions { DeletedRetentionDays = 30 }), Options.Create(new ModerationOptions { BlockedRetentionDays = 30 }), scope.ServiceProvider.GetRequiredService<ILogger<SoftDeletePurgeWorker>>());
        using var cts = new CancellationTokenSource();
        await worker.StartAsync(cts.Token);
        await Task.Delay(1500);
        cts.Cancel();
        await worker.StopAsync(CancellationToken.None);
    }

    private static byte[] PngBytes()
    {
        var seed = Random.Shared.Next(1, 1_000_000);
        using var bitmap = new SKBitmap(64, 48);
        for (var y = 0; y < bitmap.Height; y++) for (var x = 0; x < bitmap.Width; x++) bitmap.SetPixel(x, y, new SKColor((byte)((x * 4 + seed) % 255), (byte)((y * 5 + seed / 7) % 255), (byte)((x + y + seed / 13) % 255)));
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 90);
        return encoded.ToArray();
    }

    private static async Task RunToolAsync(string executable, IReadOnlyList<string> arguments)
    {
        using var process = new Process { StartInfo = new ProcessStartInfo { FileName = executable, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true } };
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        process.Start();
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        var stdout = await stdoutTask;
        var error = await errorTask;
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new InvalidOperationException($"{executable} failed: {error} {stdout}");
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

public sealed class ModerationSettings
{
    public string Mode { get; set; } = "Off";
    public string OnProviderFailure { get; set; } = "Hold";
    public bool HoldNewUploads { get; set; }
    public int VideoFrameIntervalSeconds { get; set; } = 10;
    public int VideoMaxSampledFrames { get; set; } = 5;
    public int MaxScanAttempts { get; set; } = 3;
    public double? Threshold { get; set; }
}

public sealed class ModerationFactory(IContentSafetyScanner scanner, ModerationSettings settings) : ManualWorkerFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Moderation:Mode"] = settings.Mode,
            ["Moderation:OnProviderFailure"] = settings.OnProviderFailure,
            ["Moderation:HoldNewUploads"] = settings.HoldNewUploads ? "true" : "false",
            ["Moderation:VideoFrameIntervalSeconds"] = settings.VideoFrameIntervalSeconds.ToString(),
            ["Moderation:VideoMaxSampledFrames"] = settings.VideoMaxSampledFrames.ToString(),
            ["Moderation:ScanMaxAttempts"] = settings.MaxScanAttempts.ToString()
        }));
        builder.ConfigureTestServices(services =>
        {
            services.Configure<ModerationOptions>(options =>
            {
                options.Mode = settings.Mode;
                options.OnProviderFailure = settings.OnProviderFailure;
                options.HoldNewUploads = settings.HoldNewUploads;
                options.VideoFrameIntervalSeconds = settings.VideoFrameIntervalSeconds;
                options.VideoMaxSampledFrames = settings.VideoMaxSampledFrames;
                options.ScanMaxAttempts = settings.MaxScanAttempts;
                options.Thresholds.Clear();
                if (settings.Threshold is not null) options.Thresholds["violence"] = settings.Threshold.Value;
            });
            services.Configure<ModerationUploadOptions>(options => options.HoldNewUploads = settings.HoldNewUploads);
            services.RemoveAll<IContentSafetyScanner>();
            services.AddSingleton(scanner);
            services.RemoveAll<IMalwareScanner>();
            services.AddSingleton<IMalwareScanner, AlwaysCleanScanner>();
        });
    }
}

public sealed class RecordingScanner(Func<int, ContentSafetyResult> behavior) : IContentSafetyScanner
{
    private int calls;
    public int Calls => Volatile.Read(ref calls);
    public Task<ContentSafetyResult> ScanAsync(Stream content, string mediaType, CancellationToken ct) => Task.FromResult(behavior(Interlocked.Increment(ref calls)));
}

public sealed class BlockingScanner : IContentSafetyScanner
{
    private int calls;
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int Calls => Volatile.Read(ref calls);
    public async Task<ContentSafetyResult> ScanAsync(Stream content, string mediaType, CancellationToken ct)
    {
        Interlocked.Increment(ref calls);
        Entered.TrySetResult();
        await Release.Task.WaitAsync(ct);
        return new ContentSafetyResult([new ContentSafetyScore("violence", 0.1)], false);
    }
}
