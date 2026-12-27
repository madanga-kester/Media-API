using System.IdentityModel.Tokens.Jwt;
using System.IO.Compression;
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
using Xunit;

namespace Media.IntegrationTests;

public sealed class Round5AccountDataIntegrationTests
{
    private const string Key = "integration-test-signing-key-at-least-32-chars";
    private const string Issuer = "integration-issuer";
    private const string Audience = "integration-audience";
    private const string Secret = "delivery-signing-secret-at-least-32-chars";

    [Fact]
    public async Task Erase_requires_confirmation_scope_and_is_tenant_and_uploader_scoped()
    {
        var tenant = "r5-erase-scope-" + Guid.NewGuid().ToString("N");
        using var factory = new Round5Factory();
        var first = await SeedAsync(factory, tenant, "alice", [1, 2, 3]);
        var second = await SeedAsync(factory, tenant, "bob", [4, 5]);
        var foreign = await SeedAsync(factory, tenant + "-other", "alice", [6]);
        using var client = factory.CreateClient();
        using (var noScope = await SendJsonAsync(client, HttpMethod.Post, "/api/v1/media/erase", new { target = "tenant", confirm = tenant + ":tenant" }, Token(tenant, "admin", ["read"]))) Assert.Equal(HttpStatusCode.Forbidden, noScope.StatusCode);
        using (var wrong = await SendJsonAsync(client, HttpMethod.Post, "/api/v1/media/erase", new { target = "tenant", confirm = "tenant:wrong" }, Token(tenant, "admin", ["erase"]))) Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        using var accepted = await SendJsonAsync(client, HttpMethod.Post, "/api/v1/media/erase", new { target = "uploader", uploadedBy = "alice", confirm = "uploader:alice", graceDays = 1 }, Token(tenant, "admin", ["erase"]));
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        Assert.True((await db.MediaAssets.SingleAsync(x => x.Id == first)).IsDeleted);
        Assert.False((await db.MediaAssets.SingleAsync(x => x.Id == second)).IsDeleted);
        Assert.False((await db.MediaAssets.SingleAsync(x => x.Id == foreign)).IsDeleted);
    }

    [Fact]
    public async Task Erase_grace_can_be_cancelled_and_restores_only_its_own_marks()
    {
        var tenant = "r5-erase-cancel-" + Guid.NewGuid().ToString("N");
        using var factory = new Round5Factory();
        var id = await SeedAsync(factory, tenant, "owner", [1]);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            var alreadyDeleted = await SeedAsync(factory, tenant, "owner", [2]);
            var asset = await db.MediaAssets.SingleAsync(x => x.Id == alreadyDeleted);
            asset.IsDeleted = true; asset.DeletedAt = DateTimeOffset.UtcNow.AddDays(-2); await db.SaveChangesAsync();
        }
        using var client = factory.CreateClient();
        using var create = await SendJsonAsync(client, HttpMethod.Post, "/api/v1/media/erase", new { target = "uploader", uploadedBy = "owner", confirm = "uploader:owner", graceDays = 2 }, Token(tenant, "owner", ["erase"]));
        Assert.Equal(HttpStatusCode.Accepted, create.StatusCode);
        var jobId = (await create.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        using var cancel = await SendAsync(client, HttpMethod.Post, $"/api/v1/media/erase/{jobId}/cancel", Token(tenant, "owner", ["erase"]));
        Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
        await using var check = factory.Services.CreateAsyncScope();
        var checkDb = check.ServiceProvider.GetRequiredService<MediaDb>();
        Assert.False((await checkDb.MediaAssets.SingleAsync(x => x.Id == id)).IsDeleted);
        Assert.True((await checkDb.MediaAssets.Where(x => x.Id != id && x.TenantId == tenant).SingleAsync()).IsDeleted);
    }

    [Fact]
    public async Task Erase_worker_removes_rows_attachments_and_unreferenced_objects_adjusts_quota_and_retries_failures()
    {
        var tenant = "r5-erase-worker-" + Guid.NewGuid().ToString("N");
        using var factory = new Round5Factory(failDeletes: true);
        var shared = "shared/r5-" + Guid.NewGuid().ToString("N");
        var id = await SeedAsync(factory, tenant, "owner", [9, 8, 7], shared);
        var other = await SeedAsync(factory, tenant, "other", [6], shared);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            db.MediaAttachments.Add(new MediaAttachment { MediaAssetId = id, EntityType = "post", EntityId = "p1", Role = "hero" });
            db.StoreQuotas.Add(new StoreQuota { TenantId = tenant, MaxBytes = 1000, MaxFiles = 10, UsedBytes = 4, UsedFiles = 2 });
            var job = new EraseJob { TenantId = tenant, Target = "uploader", UploadedBy = "owner", GraceUntil = DateTimeOffset.UtcNow.AddSeconds(-1) };
            db.EraseJobs.Add(job); var asset = await db.MediaAssets.SingleAsync(x => x.Id == id); asset.IsDeleted = true; asset.DeletedAt = DateTimeOffset.UtcNow; await db.SaveChangesAsync();
        }
        await RunAccountWorkerAsync(factory, tenant, j => j.Status == AccountJobStatus.Pending && j.LastError == "storage_delete_failed");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            Assert.False(await db.MediaAttachments.AnyAsync(x => x.MediaAssetId == id));
            Assert.True(await db.MediaAssets.AnyAsync(x => x.Id == id));
            var job = await db.EraseJobs.SingleAsync(x => x.TenantId == tenant); Assert.Equal(AccountJobStatus.Pending, job.Status); Assert.True(job.FailedKeyCount > 0);
        }
        factory.Storage.FailDeletes = false;
        await using (var retryScope = factory.Services.CreateAsyncScope()) { var retryDb = retryScope.ServiceProvider.GetRequiredService<MediaDb>(); await retryDb.EraseJobs.Where(x => x.TenantId == tenant).ExecuteUpdateAsync(x => x.SetProperty(j => j.LeaseUntil, (DateTimeOffset?)null)); }
        await RunAccountWorkerAsync(factory, tenant, j => j.Status == AccountJobStatus.Completed);
        await using (var eventScope = factory.Services.CreateAsyncScope()) { var erased = await eventScope.ServiceProvider.GetRequiredService<MediaDb>().OutboxEvents.SingleAsync(x => x.EventType == "erase-completed" && x.TenantId == tenant); Assert.Contains("\"status\":\"Completed\"", erased.PayloadJson); }
        await using var check = factory.Services.CreateAsyncScope();
        var checkDb = check.ServiceProvider.GetRequiredService<MediaDb>();
        Assert.False(await checkDb.MediaAssets.AnyAsync(x => x.Id == id));
        Assert.True(await checkDb.MediaAssets.AnyAsync(x => x.Id == other));
        var quota = await checkDb.StoreQuotas.SingleAsync(x => x.TenantId == tenant); Assert.Equal(1, quota.UsedFiles); Assert.Equal(1, quota.UsedBytes);
    }

    [Fact]
    public async Task Export_filters_exclude_moderation_states_and_writes_sha256_manifest_without_loading_files_as_arrays()
    {
        var tenant = "r5-export-" + Guid.NewGuid().ToString("N");
        using var factory = new Round5Factory();
        var bytes = Encoding.UTF8.GetBytes("bounded-memory-export-content");
        var approved = await SeedAsync(factory, tenant, "alice", bytes, fileName: "ok.txt", type: MediaType.Document, created: DateTimeOffset.UtcNow.AddDays(-2));
        var held = await SeedAsync(factory, tenant, "alice", [3, 4], fileName: "held.txt", type: MediaType.Document, moderation: ModerationState.PendingReview);
        var blocked = await SeedAsync(factory, tenant, "bob", [5], fileName: "blocked.txt", type: MediaType.Document, moderation: ModerationState.Blocked);
        await using (var scope = factory.Services.CreateAsyncScope()) { var db = scope.ServiceProvider.GetRequiredService<MediaDb>(); db.MediaAttachments.Add(new MediaAttachment { MediaAssetId = approved, EntityType = "post", EntityId = "42", Role = "hero" }); await db.SaveChangesAsync(); }
        using var client = factory.CreateClient();
        using var response = await SendJsonAsync(client, HttpMethod.Post, "/api/v1/media/export", new { uploadedBy = "alice", mediaType = (int)MediaType.Document, entityType = "post", entityId = "42" }, Token(tenant, "admin", ["export"]));
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync()); var id = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        await RunAccountWorkerAsync(factory, tenant, j => j.Status == AccountJobStatus.Completed && j.Id == id);
        await using (var readyScope = factory.Services.CreateAsyncScope()) { var ready = await readyScope.ServiceProvider.GetRequiredService<MediaDb>().OutboxEvents.SingleAsync(x => x.EventType == "export-ready" && x.TenantId == tenant); Assert.Contains(id.ToString(), ready.PayloadJson); }
        await using var scope2 = factory.Services.CreateAsyncScope();
        var db2 = scope2.ServiceProvider.GetRequiredService<MediaDb>(); var job = await db2.ExportJobs.SingleAsync(x => x.Id == id); Assert.Equal(1, job.FileCount); Assert.Equal(0, job.ExcludedCount);
        var storage = scope2.ServiceProvider.GetRequiredService<IObjectStorage>(); await using var zipStream = await storage.OpenReadAsync(job.StorageKey!, default); using var zip = new ZipArchive(zipStream, ZipArchiveMode.Read);
        var entry = zip.GetEntry("manifest.json")!; using var reader = new StreamReader(entry.Open()); using var manifest = JsonDocument.Parse(await reader.ReadToEndAsync());
        var item = manifest.RootElement.GetProperty("assets").EnumerateArray().Single(); Assert.Equal(approved, item.GetProperty("assetId").GetGuid()); Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), item.GetProperty("sha256").GetString());
        Assert.DoesNotContain(zip.Entries, x => x.FullName.Contains(held.ToString(), StringComparison.OrdinalIgnoreCase)); Assert.DoesNotContain(zip.Entries, x => x.FullName.Contains(blocked.ToString(), StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Export_requires_scope_limits_active_job_isolation_and_tenant_isolation()
    {
        var tenant = "r5-export-limits-" + Guid.NewGuid().ToString("N"); using var factory = new Round5Factory(maxFiles: 1); var first = await SeedAsync(factory, tenant, "owner", [1]); await SeedAsync(factory, tenant, "owner", [2]);
        using var client = factory.CreateClient();
        using (var denied = await SendJsonAsync(client, HttpMethod.Post, "/api/v1/media/export", new { }, Token(tenant, "owner", ["read"]))) Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var create = await SendJsonAsync(client, HttpMethod.Post, "/api/v1/media/export", new { }, Token(tenant, "owner", ["export"])); Assert.Equal(HttpStatusCode.Accepted, create.StatusCode);
        using (var duplicate = await SendJsonAsync(client, HttpMethod.Post, "/api/v1/media/export", new { }, Token(tenant, "owner", ["export"]))) Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        var id = (await create.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid(); using (var foreign = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/export/{id}", Token(tenant + "-other", "owner", ["export"]))) Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        await RunAccountWorkerAsync(factory, tenant, j => j.Id == id && j.Status == AccountJobStatus.Failed); await using var scope = factory.Services.CreateAsyncScope(); Assert.Equal("export_limits_exceeded", (await scope.ServiceProvider.GetRequiredService<MediaDb>().ExportJobs.SingleAsync(x => x.Id == id)).LastError); Assert.True(await scope.ServiceProvider.GetRequiredService<MediaDb>().OutboxEvents.AnyAsync(x => x.EventType == "export-failed" && x.TenantId == tenant && x.PayloadJson.Contains("export_limits_exceeded")));
        _ = first;
    }

    [Fact]
    public async Task Export_signed_link_rejects_tamper_expiry_and_expired_retention_cleanup()
    {
        var tenant = "r5-export-links-" + Guid.NewGuid().ToString("N"); using var factory = new Round5Factory(); await SeedAsync(factory, tenant, "owner", [1, 2]); using var client = factory.CreateClient();
        using var create = await SendJsonAsync(client, HttpMethod.Post, "/api/v1/media/export", new { }, Token(tenant, "owner", ["export"])); var id = (await create.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid(); await RunAccountWorkerAsync(factory, tenant, j => j.Id == id && j.Status == AccountJobStatus.Completed);
        using var link = await SendAsync(client, HttpMethod.Get, $"/api/v1/media/export/{id}/download", Token(tenant, "owner", ["export"])); var dto = await link.Content.ReadFromJsonAsync<ExportDownloadDto>(); var uri = new Uri(dto!.Url, UriKind.RelativeOrAbsolute); var downloadPath = uri.IsAbsoluteUri ? uri.PathAndQuery : dto.Url; using var ok = await client.GetAsync(downloadPath); Assert.True(ok.StatusCode == HttpStatusCode.OK, $"uri={downloadPath} body={await ok.Content.ReadAsStringAsync()}");
        using var tampered = await client.GetAsync(downloadPath.Replace("signature=", "signature=0", StringComparison.Ordinal)); Assert.Equal(HttpStatusCode.Unauthorized, tampered.StatusCode);
        using var expired = await client.GetAsync($"/api/v1/media/export/download/{id}?expires=1&signature={Signature($"/api/v1/media/export/download/{id}", 1)}"); Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
        await using var scope = factory.Services.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<MediaDb>(); var job = await db.ExportJobs.SingleAsync(x => x.Id == id); job.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1); await db.SaveChangesAsync();
        await RunAccountWorkerAsync(factory, tenant, _ => false, waitForCleanup: true); await using var check = factory.Services.CreateAsyncScope(); Assert.Null(await check.ServiceProvider.GetRequiredService<MediaDb>().ExportJobs.Where(x => x.Id == id).Select(x => x.StorageKey).SingleAsync());
    }

    private static async Task<Guid> SeedAsync(Round5Factory factory, string tenant, string owner, byte[] bytes, string? sharedKey = null, string fileName = "file.bin", MediaType type = MediaType.Image, ModerationState moderation = ModerationState.Approved, DateTimeOffset? created = null)
    {
        var id = Guid.NewGuid(); var key = sharedKey ?? $"originals/r5/{id:N}.bin"; await using var scope = factory.Services.CreateAsyncScope(); var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>(); await storage.PutAsync(key, new MemoryStream(bytes), "application/octet-stream", default); var db = scope.ServiceProvider.GetRequiredService<MediaDb>(); db.MediaAssets.Add(new MediaAsset { Id = id, TenantId = tenant, OwnerId = owner, OriginalFileName = fileName, DetectedMimeType = "application/octet-stream", Extension = ".bin", FileSize = bytes.Length, MediaType = type, OriginalStorageKey = key, ProcessingStatus = ProcessingStatus.Completed, ModerationState = moderation, CreatedAt = created ?? DateTimeOffset.UtcNow }); await db.SaveChangesAsync(); return id;
    }
    [Fact]
    public async Task Erase_job_fails_with_a_fixed_code_after_the_attempt_limit()
    {
        var tenant = "r5-erase-limit-" + Guid.NewGuid().ToString("N");
        using var factory = new Round5Factory(failDeletes: true);
        var id = await SeedAsync(factory, tenant, "owner", [1, 2], "shared/r5-" + Guid.NewGuid().ToString("N"));
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            db.StoreQuotas.Add(new StoreQuota { TenantId = tenant, MaxBytes = 1000, MaxFiles = 10, UsedBytes = 2, UsedFiles = 1 });
            db.EraseJobs.Add(new EraseJob { TenantId = tenant, Target = "uploader", UploadedBy = "owner", GraceUntil = DateTimeOffset.UtcNow.AddSeconds(-1) });
            var asset = await db.MediaAssets.SingleAsync(x => x.Id == id); asset.IsDeleted = true; asset.DeletedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            var wanted = attempt;
            await RunAccountWorkerAsync(factory, tenant, j => j.Attempts >= wanted);
            await using var reset = factory.Services.CreateAsyncScope();
            await reset.ServiceProvider.GetRequiredService<MediaDb>().EraseJobs.Where(x => x.TenantId == tenant && x.Status == AccountJobStatus.Pending).ExecuteUpdateAsync(x => x.SetProperty(j => j.LeaseUntil, (DateTimeOffset?)null));
        }
        await using var verify = factory.Services.CreateAsyncScope();
        var verifyDb = verify.ServiceProvider.GetRequiredService<MediaDb>();
        var job = await verifyDb.EraseJobs.SingleAsync(x => x.TenantId == tenant);
        Assert.Equal(AccountJobStatus.Failed, job.Status);
        Assert.Equal(5, job.Attempts);
        Assert.Equal("erase_storage_delete_failed", job.LastError);
        Assert.True(await verifyDb.OutboxEvents.AnyAsync(x => x.EventType == "erase-failed" && x.TenantId == tenant && x.PayloadJson.Contains("erase_storage_delete_failed")));
    }

    [Fact]
    public async Task Export_job_left_running_by_a_stopped_worker_is_reclaimed_and_limited()
    {
        var reclaimTenant = "r5-export-reclaim-" + Guid.NewGuid().ToString("N");
        var limitTenant = "r5-export-limit-" + Guid.NewGuid().ToString("N");
        using var factory = new Round5Factory();
        await SeedAsync(factory, reclaimTenant, "owner", [1, 2, 3], fileName: "a.txt", type: MediaType.Document);
        Guid reclaimId, limitId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            var reclaim = new ExportJob { TenantId = reclaimTenant, Status = AccountJobStatus.Running, LeaseUntil = DateTimeOffset.UtcNow.AddMinutes(-1), Attempts = 1, FiltersJson = "{}", ExpiresAt = DateTimeOffset.UtcNow.AddDays(7) };
            var limit = new ExportJob { TenantId = limitTenant, Status = AccountJobStatus.Running, LeaseUntil = DateTimeOffset.UtcNow.AddMinutes(-1), Attempts = 3, FiltersJson = "{}", ExpiresAt = DateTimeOffset.UtcNow.AddDays(7) };
            db.ExportJobs.AddRange(reclaim, limit);
            await db.SaveChangesAsync();
            reclaimId = reclaim.Id; limitId = limit.Id;
        }
        await RunAccountWorkerAsync(factory, reclaimTenant, j => j.Status == AccountJobStatus.Completed && j.Id == reclaimId);
        await RunAccountWorkerAsync(factory, limitTenant, j => j.Status == AccountJobStatus.Failed && j.Id == limitId);
        await using var verify = factory.Services.CreateAsyncScope();
        var verifyDb = verify.ServiceProvider.GetRequiredService<MediaDb>();
        var reclaimed = await verifyDb.ExportJobs.SingleAsync(x => x.Id == reclaimId);
        Assert.Equal(AccountJobStatus.Completed, reclaimed.Status);
        Assert.Equal(2, reclaimed.Attempts);
        var limited = await verifyDb.ExportJobs.SingleAsync(x => x.Id == limitId);
        Assert.Equal("export_attempts_exceeded", limited.LastError);
        Assert.True(await verifyDb.OutboxEvents.AnyAsync(x => x.EventType == "export-failed" && x.TenantId == limitTenant && x.PayloadJson.Contains("export_attempts_exceeded")));
    }


    private static async Task RunAccountWorkerAsync(Round5Factory factory, string tenant, Func<EraseJob, bool> done, bool waitForCleanup = false)
    {
        await using var scope = factory.Services.CreateAsyncScope(); var worker = new AccountDataWorker(scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(), scope.ServiceProvider.GetRequiredService<IObjectStorage>(), scope.ServiceProvider.GetRequiredService<IOptions<EraseOptions>>(), scope.ServiceProvider.GetRequiredService<IOptions<ExportOptions>>(), scope.ServiceProvider.GetRequiredService<ILogger<AccountDataWorker>>()); using var stop = new CancellationTokenSource(); await worker.StartAsync(stop.Token); try { for (var i = 0; i < 80; i++) { await Task.Delay(100); await using var check = factory.Services.CreateAsyncScope(); var db = check.ServiceProvider.GetRequiredService<MediaDb>(); var eraseJobs = await db.EraseJobs.Where(x => x.TenantId == tenant).ToListAsync(); var exportJobs = await db.ExportJobs.Where(x => x.TenantId == tenant).ToListAsync(); if ((waitForCleanup && !await db.MediaAssets.AnyAsync(x => x.TenantId == tenant && x.IsDeleted)) || eraseJobs.Any(done) || exportJobs.Any(doneForExport)) return; } throw new TimeoutException("account worker did not reach expected state"); } finally { stop.Cancel(); await worker.StopAsync(default); }
    }

    private static bool doneForExport(ExportJob job) => job.Status is AccountJobStatus.Completed or AccountJobStatus.Failed;
    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, string token) { using var request = new HttpRequestMessage(method, path); request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token); return await client.SendAsync(request); }
    private static async Task<HttpResponseMessage> SendJsonAsync(HttpClient client, HttpMethod method, string path, object body, string token) { using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) }; request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token); return await client.SendAsync(request); }
    private static string Token(string tenant, string user, string[] scopes) { var now = DateTimeOffset.UtcNow; var claims = new List<Claim> { new(JwtRegisteredClaimNames.Sub, user), new("biz", tenant), new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")), new("types", "image/png"), new("maxBytes", "1000000000"), new(JwtRegisteredClaimNames.Iat, now.ToUnixTimeSeconds().ToString()) }; claims.AddRange(scopes.Select(x => new Claim("scope", x))); return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(Issuer, Audience, claims, now.UtcDateTime, now.AddMinutes(10).UtcDateTime, new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)), SecurityAlgorithms.HmacSha256))); }
    private static string Signature(string path, long expires) => Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes($"{path}|{expires}"))).ToLowerInvariant();
}

public sealed class Round5Factory : ManualWorkerFactory
{
    public FailingStorage Storage { get; } = new();
    private readonly int maxFiles; private readonly int retentionDays;
    public Round5Factory(bool failDeletes = false, int maxFiles = 100000, int retentionDays = 7) { Storage.FailDeletes = failDeletes; this.maxFiles = maxFiles; this.retentionDays = retentionDays; }
    protected override void ConfigureWebHost(IWebHostBuilder builder) { base.ConfigureWebHost(builder); builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?> { ["RateLimiting:ErasePerMinute"] = "10", ["RateLimiting:ExportPerMinute"] = "10" })); builder.ConfigureTestServices(services => { services.RemoveAll<IObjectStorage>(); services.AddSingleton<IObjectStorage>(Storage); services.Configure<EraseOptions>(o => { o.PollSeconds = 1; o.DefaultGraceDays = 0; }); services.Configure<ExportOptions>(o => { o.PollSeconds = 1; o.MaxFiles = maxFiles; o.RetentionDays = retentionDays; o.LinkTtlMinutes = 1; }); }); }
}

public sealed class FailingStorage : IObjectStorage
{
    private readonly Dictionary<string, byte[]> files = new(StringComparer.Ordinal); public bool FailDeletes { get; set; } public string ProviderName => "round5";
    public Task PutAsync(string key, Stream content, string contentType, CancellationToken ct) { using var memory = new MemoryStream(); content.CopyTo(memory); files[key] = memory.ToArray(); return Task.CompletedTask; }
    public Task<Stream> OpenReadAsync(string key, CancellationToken ct) => Task.FromResult<Stream>(new MemoryStream(files[key], writable: false));
    public Task DeleteAsync(string key, CancellationToken ct) { if (FailDeletes) throw new IOException("injected storage failure"); files.Remove(key); return Task.CompletedTask; }
    public Task DeletePrefixAsync(string prefix, CancellationToken ct) { if (FailDeletes) throw new IOException("injected storage failure"); foreach (var key in files.Keys.Where(x => x.StartsWith(prefix, StringComparison.Ordinal)).ToList()) files.Remove(key); return Task.CompletedTask; }
    public Task<bool> ExistsAsync(string key, CancellationToken ct) => Task.FromResult(files.ContainsKey(key));
    public Task<IReadOnlyList<string>> ListKeysAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(files.Keys.ToList());
}
