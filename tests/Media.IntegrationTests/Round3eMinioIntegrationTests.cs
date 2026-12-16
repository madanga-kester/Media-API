using System.Diagnostics;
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
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Xunit;

[Collection("Round3eMinioSharedResources")]
public sealed class Round3eMinioIntegrationTests
{
    const string SigningKey = "integration-test-signing-key-at-least-32-chars";
    const string Issuer = "integration-issuer";
    const string Audience = "integration-audience";

    [MinioFact]
    public async Task Real_minio_40_mib_multipart_video_completes_and_processes_to_hls()
    {
        using var factory = new Round3eMinioFactory(); using var client = factory.CreateClient();
        var video = await CreateVideoAsync(40L * 1024 * 1024);
        try
        {
            var token = Token("video/mp4", 64L * 1024 * 1024);
            var upload = await InitiateAsync(client, token, new FileInfo(video).Length, "video/mp4");
            Assert.Equal(5L * 1024 * 1024, upload.PartSizeBytes);
            Assert.Equal(8, upload.Parts.Count);
            var partList = await PutPartsAsync(upload.Parts, await File.ReadAllBytesAsync(video), upload.PartSizeBytes);
            using var complete = await PostJsonAsync(client, upload.CompleteUrl, token, new MultipartCompleteRequest(partList));
            Assert.Equal(HttpStatusCode.Accepted, complete.StatusCode);
            var mediaId = (await complete.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            await RunProcessingUntilCompletedAsync(factory, mediaId);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            var asset = await db.MediaAssets.AsNoTracking().SingleAsync(x => x.Id == mediaId);
            Assert.Equal(ProcessingStatus.Completed, asset.ProcessingStatus);
            Assert.Contains(await db.MediaVariants.AsNoTracking().Where(x => x.MediaAssetId == mediaId).Select(x => x.Name).ToListAsync(), x => x == "hls-master");
            Assert.True(await scope.ServiceProvider.GetRequiredService<IObjectStorage>().ExistsAsync($"hls/{mediaId:N}/360p/index.m3u8", CancellationToken.None));
        }
        finally { try { File.Delete(video); } catch { } }
    }

    [MinioFact]
    public async Task Real_minio_rejects_wrong_etag_missing_part_and_declared_size_mismatch_and_cleans_objects()
    {
        using var factory = new Round3eMinioFactory(); using var client = factory.CreateClient(); var token = Token("video/mp4", 64L * 1024 * 1024);
        var goodData = await CreateSmallMp4BytesAsync(17L * 1024 * 1024);
        var control = await InitiateAsync(client, token, goodData.Length, "video/mp4");
        var controlParts = await PutPartsAsync(control.Parts, goodData, control.PartSizeBytes);
        using (var positive = await PostJsonAsync(client, control.CompleteUrl, token, new MultipartCompleteRequest(controlParts))) Assert.Equal(HttpStatusCode.Accepted, positive.StatusCode);
        await AssertQuotaPositiveAsync(client, token);

        var wrongToken = Token("video/mp4", 64L * 1024 * 1024); var wrong = await InitiateAsync(client, wrongToken, goodData.Length, "video/mp4");
        var wrongParts = await PutPartsAsync(wrong.Parts, goodData, wrong.PartSizeBytes);
        wrongParts[0] = wrongParts[0] with { ETag = "\"not-the-s3-etag\"" };
        using (var response = await PostJsonAsync(client, wrong.CompleteUrl, wrongToken, new MultipartCompleteRequest(wrongParts))) Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertMultipartObjectRemovedAsync(factory, wrong.SessionId);

        var missingToken = Token("video/mp4", 64L * 1024 * 1024); var missing = await InitiateAsync(client, missingToken, goodData.Length, "video/mp4");
        var missingParts = await PutPartsAsync(missing.Parts, goodData, missing.PartSizeBytes);
        using (var response = await PostJsonAsync(client, missing.CompleteUrl, missingToken, new MultipartCompleteRequest(missingParts.Take(missingParts.Count - 1).ToList()))) Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertMultipartObjectRemovedAsync(factory, missing.SessionId);

        var mismatchToken = Token("video/mp4", 64L * 1024 * 1024); var mismatch = await InitiateAsync(client, mismatchToken, goodData.Length + 1, "video/mp4");
        var mismatchParts = await PutPartsAsync(mismatch.Parts, goodData, mismatch.PartSizeBytes);
        using (var response = await PostJsonAsync(client, mismatch.CompleteUrl, mismatchToken, new MultipartCompleteRequest(mismatchParts))) Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertMultipartObjectRemovedAsync(factory, mismatch.SessionId);
        var remaining = await ListMultipartAsync(factory);
        Assert.DoesNotContain(remaining, x => x.Key.StartsWith("quarantine/", StringComparison.Ordinal) && (x.UploadId == wrong.MultipartUploadId || x.UploadId == missing.MultipartUploadId || x.UploadId == mismatch.MultipartUploadId));
    }

    [MinioFact]
    public async Task Real_minio_infected_and_signature_mismatch_are_rejected_and_quota_is_restored()
    {
        using var factory = new Round3eMinioFactory(); using var client = factory.CreateClient(); var cleanToken = Token("video/mp4", 64L * 1024 * 1024); var clean = await CreateSmallMp4BytesAsync(17L * 1024 * 1024);
        var positive = await InitiateAsync(client, cleanToken, clean.Length, "video/mp4"); var goodParts = await PutPartsAsync(positive.Parts, clean, positive.PartSizeBytes);
        using (var ok = await PostJsonAsync(client, positive.CompleteUrl, cleanToken, new MultipartCompleteRequest(goodParts))) Assert.Equal(HttpStatusCode.Accepted, ok.StatusCode);

        var infectedToken = Token("video/mp4", 64L * 1024 * 1024); var infectedData = Enumerable.Repeat((byte)'X', 17 * 1024 * 1024).ToArray();
        var infected = await InitiateAsync(client, infectedToken, infectedData.Length, "video/mp4"); var infectedParts = await PutPartsAsync(infected.Parts, infectedData, infected.PartSizeBytes);
        using (var result = await PostJsonAsync(client, infected.CompleteUrl, infectedToken, new MultipartCompleteRequest(infectedParts))) Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        await AssertMultipartObjectRemovedAsync(factory, infected.SessionId); await AssertQuotaRestoredAsync(client, infectedToken);

        var signatureToken = Token("video/mp4", 64L * 1024 * 1024); var wrongSignatureData = Enumerable.Repeat((byte)0, 17 * 1024 * 1024).ToArray();
        var signature = await InitiateAsync(client, signatureToken, wrongSignatureData.Length, "video/mp4"); var signatureParts = await PutPartsAsync(signature.Parts, wrongSignatureData, signature.PartSizeBytes);
        using (var result = await PostJsonAsync(client, signature.CompleteUrl, signatureToken, new MultipartCompleteRequest(signatureParts))) Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        await AssertMultipartObjectRemovedAsync(factory, signature.SessionId); await AssertQuotaRestoredAsync(client, signatureToken);
    }

    [MinioFact]
    public async Task Real_minio_upload_scope_max_bytes_and_type_limits_apply_at_initiation_and_small_put_shape_is_preserved()
    {
        using var factory = new Round3eMinioFactory(); using var client = factory.CreateClient();
        using (var deniedScope = await InitiateResponseAsync(client, Token("image/png", 64L * 1024 * 1024, ["read"]), 17L * 1024 * 1024, "image/png")) Assert.Equal(HttpStatusCode.Forbidden, deniedScope.StatusCode);
        using (var tooLarge = await InitiateResponseAsync(client, Token("video/mp4", 1024 * 1024), 17L * 1024 * 1024, "video/mp4")) Assert.Equal(HttpStatusCode.BadRequest, tooLarge.StatusCode);
        using (var disallowed = await InitiateResponseAsync(client, Token("image/png", 64L * 1024 * 1024), 17L * 1024 * 1024, "video/mp4")) Assert.Equal(HttpStatusCode.BadRequest, disallowed.StatusCode);

        var allowedToken = Token("video/mp4", 64L * 1024 * 1024);
        var positive = await InitiateAsync(client, allowedToken, 17L * 1024 * 1024, "video/mp4");
        Assert.NotEmpty(positive.Parts);
        using (var abort = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/media/uploads/{positive.SessionId}/presigned/abort")) { abort.Headers.Authorization = new AuthenticationHeaderValue("Bearer", allowedToken); using var response = await client.SendAsync(abort); Assert.Equal(HttpStatusCode.NoContent, response.StatusCode); }

        var smallToken = Token("image/png", 1024);
        using var small = await InitiateResponseAsync(client, smallToken, 512, "image/png");
        Assert.Equal(HttpStatusCode.Created, small.StatusCode);
        var shape = await small.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("PUT", shape.GetProperty("method").GetString()); Assert.Equal(1, shape.GetProperty("partNumber").GetInt32()); Assert.StartsWith("http", shape.GetProperty("url").GetString());
        var smallId = shape.GetProperty("uploadId").GetGuid(); await CancelAsync(client, smallId, smallToken);
    }

    [MinioFact]
    public async Task Real_minio_expired_cleanup_aborts_upload_restores_quota_and_url_expiry_is_enforced()
    {
        using var factory = new Round3eMinioFactory(); using var client = factory.CreateClient(); var token = Token("video/mp4", 64L * 1024 * 1024);
        var upload = await InitiateAsync(client, token, 17L * 1024 * 1024, "video/mp4");
        await using (var scope = factory.Services.CreateAsyncScope()) { var db = scope.ServiceProvider.GetRequiredService<MediaDb>(); var row = await db.UploadSessions.SingleAsync(x => x.Id == upload.SessionId); row.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1); await db.SaveChangesAsync(); }
        await Task.Delay(1200);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var worker = new ExpiredUploadCleanup(scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(), Options.Create(new StorageOptions { Provider = "s3", IncompleteMultipartMaxAgeSeconds = 1 }), scope.ServiceProvider.GetRequiredService<ILogger<ExpiredUploadCleanup>>());
            using var stop = new CancellationTokenSource(); await worker.StartAsync(stop.Token);
            try { await WaitUntilAsync(async () => { var active = await ListMultipartAsync(factory); var quota = await GetQuotaAsync(client, token); return !active.Any(x => x.UploadId == upload.MultipartUploadId) && quota.usedBytes == 0; }, TimeSpan.FromSeconds(10)); }
            finally { stop.Cancel(); await worker.StopAsync(CancellationToken.None); }
        }
        await AssertQuotaRestoredAsync(client, token);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var multipart = scope.ServiceProvider.GetRequiredService<IMultipartUploadStorage>(); var freshKey = "expiry-control/" + Guid.NewGuid().ToString("N"); var id = await multipart.InitiateMultipartAsync(freshKey, "application/octet-stream", CancellationToken.None);
            var urls = await multipart.CreatePresignedPartsAsync(freshKey, id, 1, TimeSpan.FromSeconds(60), CancellationToken.None);
            using var fresh = await PutOneByteAsync(urls[0].Url); Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
            await multipart.AbortMultipartAsync("expiry-control/" + id, id, CancellationToken.None);
            var key = "expiry-control/expired-" + Guid.NewGuid().ToString("N"); var staleId = await multipart.InitiateMultipartAsync(key, "application/octet-stream", CancellationToken.None);
            var staleUrl = (await multipart.CreatePresignedPartsAsync(key, staleId, 1, TimeSpan.FromSeconds(1), CancellationToken.None))[0].Url;
            await Task.Delay(2200); using var stale = await PutOneByteAsync(staleUrl); Assert.True(stale.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized);
            await multipart.AbortMultipartAsync(key, staleId, CancellationToken.None);
        }
    }

    [MinioFact]
    public async Task Real_minio_other_business_cannot_complete_or_abort_and_owner_can_abort()
    {
        using var factory = new Round3eMinioFactory(); using var client = factory.CreateClient(); var ownerToken = Token("video/mp4", 64L * 1024 * 1024, ["upload"], "round3e-owner");
        var upload = await InitiateAsync(client, ownerToken, 17L * 1024 * 1024, "video/mp4");
        var data = Enumerable.Repeat((byte)0, 17 * 1024 * 1024).ToArray(); var parts = await PutPartsAsync(upload.Parts, data, upload.PartSizeBytes);
        var otherToken = Token("video/mp4", 64L * 1024 * 1024, ["upload"], "round3e-other");
        using (var complete = await PostJsonAsync(client, upload.CompleteUrl, otherToken, new MultipartCompleteRequest(parts))) Assert.Equal(HttpStatusCode.Forbidden, complete.StatusCode);
        using (var abort = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/media/uploads/{upload.SessionId}/presigned/abort")) { abort.Headers.Authorization = new AuthenticationHeaderValue("Bearer", otherToken); using var response = await client.SendAsync(abort); Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode); }
        using (var ownerAbort = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/media/uploads/{upload.SessionId}/presigned/abort")) { ownerAbort.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ownerToken); using var response = await client.SendAsync(ownerAbort); Assert.Equal(HttpStatusCode.NoContent, response.StatusCode); }
        Assert.DoesNotContain(await ListMultipartAsync(factory), x => x.UploadId == upload.MultipartUploadId);
    }

    [MinioFact]
    public async Task Real_minio_download_range_suffix_invalid_range_etag_hls_playlist_and_segment_work()
    {
        using var factory = new Round3eMinioFactory(); using var client = factory.CreateClient(); var tenant = "round3e-delivery-" + Guid.NewGuid().ToString("N"); var token = Token("image/png", 64L * 1024 * 1024, ["read", "upload"], tenant);
        var id = Guid.NewGuid(); var key = "delivery/" + Guid.NewGuid().ToString("N"); var bytes = Enumerable.Range(0, 32).Select(x => (byte)x).ToArray();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>(); await storage.PutAsync(key, new MemoryStream(bytes), "application/octet-stream", CancellationToken.None);
            await storage.PutAsync($"hls/{id:N}/360p/index.m3u8", new MemoryStream(Encoding.UTF8.GetBytes("#EXTM3U\nsegment-00000.ts\n")), "application/vnd.apple.mpegurl", CancellationToken.None);
            await storage.PutAsync($"hls/{id:N}/360p/segment-00000.ts", new MemoryStream([1, 2, 3, 4]), "video/mp2t", CancellationToken.None);
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>(); var asset = new MediaAsset { Id = id, TenantId = tenant, OwnerId = "owner", StorageProvider = "s3", OriginalFileName = "delivery.bin", DetectedMimeType = "application/octet-stream", FileSize = bytes.Length, MediaType = MediaType.Video, IsPublic = true, OriginalStorageKey = key };
            db.MediaAssets.Add(asset); db.MediaVariants.AddRange(new MediaVariant { MediaAssetId = id, Name = "range", ContentType = "application/octet-stream", Size = bytes.Length, StorageKey = key }, new MediaVariant { MediaAssetId = id, Name = "hls-master", ContentType = "application/vnd.apple.mpegurl", Size = 32, StorageKey = $"hls/{id:N}/360p/index.m3u8" }, new MediaVariant { MediaAssetId = id, Name = "hls-360p", ContentType = "video/mp2t", Size = 4, StorageKey = $"hls/{id:N}/360p/segment-00000.ts" }); await db.SaveChangesAsync();
        }
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using (var ranged = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/media/{id}/variants/range")) { ranged.Headers.Range = new RangeHeaderValue(2, 5); using var response = await client.SendAsync(ranged); Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode); Assert.Equal("bytes 2-5/32", response.Content.Headers.ContentRange!.ToString()); Assert.Equal(new byte[] { 2, 3, 4, 5 }, await response.Content.ReadAsByteArrayAsync()); }
        using (var suffix = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/media/{id}/variants/range")) { suffix.Headers.Range = new RangeHeaderValue(null, 4); using var response = await client.SendAsync(suffix); Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode); Assert.Equal(new byte[] { 28, 29, 30, 31 }, await response.Content.ReadAsByteArrayAsync()); }
        using (var invalid = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/media/{id}/variants/range")) { invalid.Headers.Range = new RangeHeaderValue(40, 50); using var response = await client.SendAsync(invalid); Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, response.StatusCode); }
        using var normal = await client.GetAsync($"/api/v1/media/{id}/variants/range"); Assert.Equal(HttpStatusCode.OK, normal.StatusCode); var etag = normal.Headers.ETag!;
        using (var notModified = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/media/{id}/variants/range")) { notModified.Headers.IfNoneMatch.Add(etag); using var response = await client.SendAsync(notModified); Assert.Equal(HttpStatusCode.NotModified, response.StatusCode); }
        using (var playlist = await client.GetAsync($"/api/v1/media/{id}/hls/360p/index.m3u8")) { Assert.Equal(HttpStatusCode.OK, playlist.StatusCode); Assert.Contains("#EXTM3U", await playlist.Content.ReadAsStringAsync()); }
        using (var segment = await client.GetAsync($"/api/v1/media/{id}/hls/360p/segment-00000.ts")) { Assert.Equal(HttpStatusCode.OK, segment.StatusCode); Assert.Equal(new byte[] { 1, 2, 3, 4 }, await segment.Content.ReadAsByteArrayAsync()); }
    }

    [MinioFact]
    public async Task Real_minio_shared_file_purge_respects_reference_counts_and_orphan_listing_paginates_over_1000_keys()
    {
        using var factory = new Round3eMinioFactory();
        var shared = "shared/" + Guid.NewGuid().ToString("N"); var tenant = "round3e-purge-" + Guid.NewGuid().ToString("N");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>(); await storage.PutAsync(shared, new MemoryStream([1, 2, 3]), "application/octet-stream", CancellationToken.None);
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>(); var expired = DateTimeOffset.UtcNow.AddDays(-2);
            var first = new MediaAsset { TenantId = tenant, OwnerId = "owner", OriginalFileName = "one.bin", DetectedMimeType = "application/octet-stream", FileSize = 3, OriginalStorageKey = shared, IsDeleted = true, DeletedAt = expired };
            var second = new MediaAsset { TenantId = tenant, OwnerId = "owner", OriginalFileName = "two.bin", DetectedMimeType = "application/octet-stream", FileSize = 3, OriginalStorageKey = shared };
            db.MediaAssets.AddRange(first, second); await db.SaveChangesAsync();
        }
        await RunPurgeAsync(factory, tenant);
        await using (var scope = factory.Services.CreateAsyncScope()) { Assert.True(await scope.ServiceProvider.GetRequiredService<IObjectStorage>().ExistsAsync(shared, CancellationToken.None)); var db = scope.ServiceProvider.GetRequiredService<MediaDb>(); var active = await db.MediaAssets.SingleAsync(x => x.TenantId == tenant); active.IsDeleted = true; active.DeletedAt = DateTimeOffset.UtcNow.AddDays(-2); await db.SaveChangesAsync(); }
        await RunPurgeAsync(factory, tenant);
        await using (var scope = factory.Services.CreateAsyncScope()) Assert.False(await scope.ServiceProvider.GetRequiredService<IObjectStorage>().ExistsAsync(shared, CancellationToken.None));

        var prefix = "round3e-orphans/" + Guid.NewGuid().ToString("N") + "/";
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
            for (var i = 0; i < 1005; i++) await storage.PutAsync(prefix + i.ToString("D4"), new MemoryStream([1]), "application/octet-stream", CancellationToken.None);
            var keys = await storage.ListKeysAsync(CancellationToken.None); Assert.Equal(1005, keys.Count(x => x.StartsWith(prefix, StringComparison.Ordinal)));
            var worker = new OrphanCleanupWorker(scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(), storage, Options.Create(new LifecycleOptions { OrphanCleanupDryRun = true, OrphanCleanupGraceHours = 24 }), scope.ServiceProvider.GetRequiredService<ILogger<OrphanCleanupWorker>>()); using var stop = new CancellationTokenSource(); await worker.StartAsync(stop.Token);
            try { await WaitUntilAsync(async () => await scope.ServiceProvider.GetRequiredService<MediaDb>().OrphanReports.CountAsync(x => x.StorageKey.StartsWith(prefix)) == 1005, TimeSpan.FromSeconds(60)); }
            finally { stop.Cancel(); await worker.StopAsync(CancellationToken.None); }
            Assert.Equal(1005, (await storage.ListKeysAsync(CancellationToken.None)).Count(x => x.StartsWith(prefix, StringComparison.Ordinal)));
            Assert.Equal(1005, await scope.ServiceProvider.GetRequiredService<MediaDb>().OrphanReports.CountAsync(x => x.StorageKey.StartsWith(prefix) && x.DryRun));
        }
    }

    [MinioFact]
    public async Task Real_minio_storage_health_reports_healthy_and_unavailable_storage_unhealthy()
    {
        using var factory = new Round3eMinioFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var healthy = await new StorageHealthCheck(scope.ServiceProvider.GetRequiredService<IObjectStorage>()).CheckHealthAsync(new Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckContext());
        Assert.Equal(Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Healthy, healthy.Status);
        var down = await new StorageHealthCheck(new UnavailableObjectStorage()).CheckHealthAsync(new Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckContext());
        Assert.Equal(Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Unhealthy, down.Status);
    }

    [Fact]
    public async Task Local_provider_returns_clear_501_for_multipart_and_keeps_resumable_uploads()
    {
        using var factory = new MediaApiFactory(); using var client = factory.CreateClient(); var token = Token("video/mp4", 64L * 1024 * 1024);
        using (var multipart = await InitiateResponseAsync(client, token, 17L * 1024 * 1024, "video/mp4"))
        {
            Assert.Equal(HttpStatusCode.NotImplemented, multipart.StatusCode);
            Assert.Equal("multipart_upload_requires_s3", (await multipart.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        }
        using var control = await PostJsonAsync(client, "/api/v1/media/uploads", token, new { fileName = "local-control.mp4", length = 1024, contentType = "video/mp4" });
        Assert.Equal(HttpStatusCode.Created, control.StatusCode);
        var sessionId = (await control.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid(); await CancelAsync(client, sessionId, token);
    }

    static async Task<MultipartUpload> InitiateAsync(HttpClient client, string token, long length, string type)
    {
        using var response = await InitiateResponseAsync(client, token, length, type); Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        var parts = json.GetProperty("parts").EnumerateArray().Select(x => new PartUpload(x.GetProperty("partNumber").GetInt32(), x.GetProperty("url").GetString()!)).ToList();
        return new MultipartUpload(json.GetProperty("uploadId").GetGuid(), json.GetProperty("multipartUploadId").GetString()!, json.GetProperty("partSizeBytes").GetInt64(), json.GetProperty("completeUrl").GetString()!, parts);
    }

    static async Task<HttpResponseMessage> InitiateResponseAsync(HttpClient client, string token, long length, string type)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/media/uploads/presigned") { Content = JsonContent.Create(new { fileName = "test.mp4", length, contentType = type }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token); return await client.SendAsync(request);
    }

    static async Task<List<MultipartPart>> PutPartsAsync(IReadOnlyList<PartUpload> parts, byte[] data, long partSize)
    {
        using var client = new HttpClient(); var result = new List<MultipartPart>();
        foreach (var part in parts)
        {
            var offset = checked((int)((part.PartNumber - 1) * partSize)); var count = Math.Min(checked((int)partSize), data.Length - offset);
            using var content = new ByteArrayContent(data, offset, count); using var response = await client.PutAsync(part.Url, content);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode); result.Add(new MultipartPart(part.PartNumber, response.Headers.ETag?.Tag ?? throw new InvalidOperationException("MinIO did not return an ETag.")));
        }
        return result;
    }

    static async Task<HttpResponseMessage> PostJsonAsync(HttpClient client, string url, string token, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) }; request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token); return await client.SendAsync(request);
    }

    static async Task AssertMultipartObjectRemovedAsync(Round3eMinioFactory factory, Guid sessionId)
    {
        await using var scope = factory.Services.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<MediaDb>(); var session = await db.UploadSessions.SingleAsync(x => x.Id == sessionId);
        Assert.Equal(UploadStatus.Cancelled, session.Status); Assert.False(await scope.ServiceProvider.GetRequiredService<IObjectStorage>().ExistsAsync(session.TempKey, CancellationToken.None));
    }

    static async Task AssertQuotaRestoredAsync(HttpClient client, string token)
    {
        var quota = await GetQuotaAsync(client, token); Assert.Equal(0, quota.usedBytes); Assert.Equal(0, quota.usedFiles);
    }

    static async Task AssertQuotaPositiveAsync(HttpClient client, string token)
    {
        var quota = await GetQuotaAsync(client, token); Assert.True(quota.usedBytes > 0); Assert.True(quota.usedFiles > 0);
    }

    static async Task<(long usedBytes, long usedFiles)> GetQuotaAsync(HttpClient client, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/media/quota"); request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token); using var response = await client.SendAsync(request); response.EnsureSuccessStatusCode(); var json = await response.Content.ReadFromJsonAsync<JsonElement>(); return (json.GetProperty("usedBytes").GetInt64(), json.GetProperty("usedFiles").GetInt64());
    }

    static async Task CancelAsync(HttpClient client, Guid id, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/media/uploads/{id}/presigned/abort"); request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token); using var response = await client.SendAsync(request); Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    static async Task<IReadOnlyList<IncompleteMultipartUpload>> ListMultipartAsync(Round3eMinioFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope(); return await scope.ServiceProvider.GetRequiredService<IMultipartUploadStorage>().ListIncompleteMultipartUploadsAsync(CancellationToken.None);
    }

    static async Task<HttpResponseMessage> PutOneByteAsync(string url)
    {
        using var client = new HttpClient(); return await client.PutAsync(url, new ByteArrayContent([1]));
    }

    static async Task<string> CreateVideoAsync(long length)
    {
        var path = Path.Combine(Path.GetTempPath(), "round3e-video-" + Guid.NewGuid().ToString("N") + ".mp4");
        using var process = Process.Start(new ProcessStartInfo { FileName = "ffmpeg", ArgumentList = { "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=160x90:rate=25", "-t", "2", "-an", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-movflags", "+faststart", "-y", path }, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false });
        if (process is null) throw new InvalidOperationException("Could not start ffmpeg."); await process.WaitForExitAsync(); if (process.ExitCode != 0) throw new InvalidOperationException(await process.StandardError.ReadToEndAsync()); await using (var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None)) file.SetLength(length); return path;
    }

    static async Task<byte[]> CreateSmallMp4BytesAsync(long length)
    {
        var path = await CreateVideoAsync(length); try { return await File.ReadAllBytesAsync(path); } finally { try { File.Delete(path); } catch { } }
    }

    static async Task RunProcessingUntilCompletedAsync(Round3eMinioFactory factory, Guid mediaId)
    {
        await using var scope = factory.Services.CreateAsyncScope(); var worker = new ProcessingWorker(scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(), scope.ServiceProvider.GetRequiredService<IObjectStorage>(), scope.ServiceProvider.GetRequiredService<ILogger<ProcessingWorker>>()); using var stop = new CancellationTokenSource(); await worker.StartAsync(stop.Token);
        try { await WaitUntilAsync(async () => { await using var check = factory.Services.CreateAsyncScope(); var db = check.ServiceProvider.GetRequiredService<MediaDb>(); return await db.MediaAssets.AnyAsync(x => x.Id == mediaId && x.ProcessingStatus == ProcessingStatus.Completed); }, TimeSpan.FromMinutes(3)); }
        finally { stop.Cancel(); await worker.StopAsync(CancellationToken.None); }
    }

    static async Task RunPurgeAsync(Round3eMinioFactory factory, string tenant)
    {
        await using var scope = factory.Services.CreateAsyncScope(); var worker = new SoftDeletePurgeWorker(scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(), scope.ServiceProvider.GetRequiredService<IObjectStorage>(), Options.Create(new LifecycleOptions { DeletedRetentionDays = 1 }), Options.Create(new ModerationOptions()), scope.ServiceProvider.GetRequiredService<ILogger<SoftDeletePurgeWorker>>()); using var stop = new CancellationTokenSource(); await worker.StartAsync(stop.Token);
        try { await WaitUntilAsync(async () => { await using var check = factory.Services.CreateAsyncScope(); return !await check.ServiceProvider.GetRequiredService<MediaDb>().MediaAssets.AnyAsync(x => x.TenantId == tenant && x.IsDeleted); }, TimeSpan.FromSeconds(10)); }
        finally { stop.Cancel(); await worker.StopAsync(CancellationToken.None); }
    }

    static async Task WaitUntilAsync(Func<Task<bool>> check, TimeSpan timeout)
    {
        var until = DateTimeOffset.UtcNow + timeout; while (DateTimeOffset.UtcNow < until) { if (await check()) return; await Task.Delay(100); } throw new TimeoutException("The expected MinIO integration state was not reached.");
    }

    static string Token(string type, long maxBytes, string[]? scopes = null, string? tenant = null)
    {
        var claims = new List<Claim> { new(JwtRegisteredClaimNames.Sub, "owner"), new("biz", tenant ?? "round3e-" + Guid.NewGuid().ToString("N")), new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")), new("maxBytes", maxBytes.ToString()), new("types", type), new(JwtRegisteredClaimNames.Iat, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString()) };
        claims.AddRange((scopes ?? ["upload", "read", "manage"]).Select(x => new Claim("scope", x)));
        var credentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey)), SecurityAlgorithms.HmacSha256);
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(Issuer, Audience, claims, DateTime.UtcNow, DateTime.UtcNow.AddMinutes(10), credentials));
    }

    sealed record PartUpload(int PartNumber, string Url);
    sealed record MultipartUpload(Guid SessionId, string MultipartUploadId, long PartSizeBytes, string CompleteUrl, List<PartUpload> Parts);
}

public class Round3eMinioFactory : MediaApiFactory
{
    readonly string bucket = "round3e-" + Guid.NewGuid().ToString("N");
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        var endpoint = Environment.GetEnvironmentVariable("MINIO_TEST_ENDPOINT") ?? throw new InvalidOperationException("MINIO_TEST_ENDPOINT must point to a real MinIO server for Round 3e tests.");
        var values = BaseConfiguration();
        values["Storage:Provider"] = "s3";
        values["Storage:Endpoint"] = endpoint.Replace("http://", "", StringComparison.OrdinalIgnoreCase).Replace("https://", "", StringComparison.OrdinalIgnoreCase);
        values["Storage:Bucket"] = bucket;
        values["Storage:AccessKey"] = Environment.GetEnvironmentVariable("MINIO_TEST_ACCESS_KEY") ?? "round3eadmin";
        values["Storage:SecretKey"] = Environment.GetEnvironmentVariable("MINIO_TEST_SECRET_KEY") ?? "round3e-secret-test-password";
        values["Storage:MultipartThresholdBytes"] = (16L * 1024 * 1024).ToString();
        values["Storage:MultipartPartSizeBytes"] = (5L * 1024 * 1024).ToString();
        values["Storage:MultipartUrlExpiryMinutes"] = "15";
        values["Storage:IncompleteMultipartMaxAgeSeconds"] = "86400";
        values["StoreQuota:DefaultMaxBytes"] = (5L * 1024 * 1024 * 1024).ToString();
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(values));
        builder.ConfigureTestServices(services =>
        {
            services.Configure<StorageOptions>(options =>
            {
                options.Provider = "s3"; options.Endpoint = endpoint.Replace("http://", "", StringComparison.OrdinalIgnoreCase).Replace("https://", "", StringComparison.OrdinalIgnoreCase); options.Bucket = bucket;
                options.AccessKey = Environment.GetEnvironmentVariable("MINIO_TEST_ACCESS_KEY") ?? "round3eadmin"; options.SecretKey = Environment.GetEnvironmentVariable("MINIO_TEST_SECRET_KEY") ?? "round3e-secret-test-password"; options.UseSsl = false;
                options.MultipartThresholdBytes = 16L * 1024 * 1024; options.MultipartPartSizeBytes = 5L * 1024 * 1024; options.MultipartUrlExpiryMinutes = 15; options.IncompleteMultipartMaxAgeSeconds = 86400;
            });
            services.AddSingleton<S3ObjectStorage>();
            services.RemoveAll<IObjectStorage>(); services.AddSingleton<IObjectStorage>(sp => sp.GetRequiredService<S3ObjectStorage>());
            services.RemoveAll<IPresignedUploadStorage>(); services.AddSingleton<IPresignedUploadStorage>(sp => sp.GetRequiredService<S3ObjectStorage>());
            services.RemoveAll<IMultipartUploadStorage>(); services.AddSingleton<IMultipartUploadStorage>(sp => sp.GetRequiredService<S3ObjectStorage>());
            services.RemoveAll<IMalwareScanner>(); services.AddSingleton<IMalwareScanner, Round3eMarkerScanner>();
        });
    }
}

public sealed class Round3eMarkerScanner : IMalwareScanner
{
    public async Task<ScanResult> ScanAsync(Stream content, CancellationToken ct)
    {
        var buffer = new byte[8]; var read = await content.ReadAsync(buffer.AsMemory(), ct); content.Position = 0;
        return new ScanResult(read < 1 || buffer[0] != (byte)'X', "test infection marker");
    }
}

[CollectionDefinition("Round3eMinioSharedResources", DisableParallelization = true)]
public sealed class Round3eMinioCollection : ICollectionFixture<object> { }
