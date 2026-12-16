using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text;
using Mabiz.Api.MediaIntegration;
using Media.Application;
using Media.Domain;
using Media.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Xunit;

public sealed class Round2cIntegrationTests
{
    const string Key = "integration-test-signing-key-at-least-32-chars";
    const string Issuer = "integration-issuer";
    const string Audience = "integration-audience";

    [Theory, InlineData("Local"), InlineData("Database")]
    public async Task Patch_rate_limit_returns_429_retry_after_and_is_tenant_partitioned(string store)
    {
        using var factory = new LowRateFactory(store); using var client = factory.CreateClient();
        var a = "patch-a-" + Guid.NewGuid().ToString("N"); var b = "patch-b-" + Guid.NewGuid().ToString("N");
        var session = await CreateSessionAsync(client, a, 1);
        using var first = await PatchAsync(client, session, a, 0); Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var limited = await PatchAsync(client, session, a, 1); Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode); Assert.False(string.IsNullOrWhiteSpace(limited.Headers.RetryAfter?.ToString())); Assert.Contains("rate_limit_exceeded", await limited.Content.ReadAsStringAsync());
        var otherSession = await CreateSessionAsync(client, b, 1); using var other = await PatchAsync(client, otherSession, b, 0); Assert.Equal(HttpStatusCode.OK, other.StatusCode);
    }

    [Fact]
    public async Task Development_signed_url_route_returns_503_when_delivery_secret_is_missing()
    {
        using var factory = new DevelopmentMissingDeliveryFactory(); using var client = factory.CreateClient(); var id = Guid.NewGuid();
        await using (var scope = factory.Services.CreateAsyncScope()) { var db = scope.ServiceProvider.GetRequiredService<MediaDb>(); db.MediaAssets.Add(new MediaAsset { Id = id, TenantId = "dev-secret", OwnerId = "owner", OriginalFileName = "x.png", DetectedMimeType = "image/png", FileSize = 1, MediaType = MediaType.Image, OriginalStorageKey = "originals/missing", ProcessingStatus = ProcessingStatus.Completed }); await db.SaveChangesAsync(); }
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/media/{id}/signed-url"); request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token("dev-secret", "owner", ["read"])); using var response = await client.SendAsync(request); Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task Malformed_image_and_video_fail_with_error_and_processing_failed_event()
    {
        using var factory = new MediaApiFactory(); var image = await SeedQueuedAsync(factory, MediaType.Image, "bad-image", "bad.png", [1, 2, 3]); var video = await SeedQueuedAsync(factory, MediaType.Video, "bad-video", "bad.mp4", [1, 2, 3]); await RunWorkerAsync(factory, [image, video], true);
        await using var scope = factory.Services.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        foreach (var id in new[] { image, video }) { var asset = await db.MediaAssets.SingleAsync(x => x.Id == id); Assert.Equal(ProcessingStatus.Failed, asset.ProcessingStatus); var job = await db.MediaProcessingJobs.SingleAsync(x => x.MediaAssetId == id); Assert.NotEmpty(await db.MediaProcessingErrors.Where(x => x.MediaProcessingJobId == job.Id).ToListAsync()); Assert.Equal(1, await db.OutboxEvents.CountAsync(x => x.EventType == "processing-failed" && x.PayloadJson.Contains(id.ToString()))); }
    }

    static async Task<Guid> CreateSessionAsync(HttpClient client, string tenant, long length) { using var r = new HttpRequestMessage(HttpMethod.Post, "/api/v1/media/uploads") { Content = JsonContent.Create(new { fileName = "x.png", length, contentType = "image/png" }) }; r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(tenant, "owner", ["read", "upload", "manage"])); using var response = await client.SendAsync(r); Assert.Equal(HttpStatusCode.Created, response.StatusCode); return (await response.Content.ReadFromJsonAsync<UploadResponse>())!.Id; }
    static async Task<HttpResponseMessage> PatchAsync(HttpClient client, Guid id, string tenant, long offset) { using var r = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/media/uploads/{id}") { Content = new ByteArrayContent([7]) }; r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(tenant, "owner", ["read", "upload", "manage"])); r.Headers.Add("Upload-Offset", offset.ToString()); return await client.SendAsync(r); }
    static async Task<Guid> SeedQueuedAsync(MediaApiFactory factory, MediaType type, string tenant, string name, byte[] bytes) { var id = Guid.NewGuid(); var key = "originals/round2c-" + id.ToString("N") + Path.GetExtension(name); await using var scope = factory.Services.CreateAsyncScope(); var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>(); await storage.PutAsync(key, new MemoryStream(bytes), type == MediaType.Image ? "image/png" : "video/mp4", CancellationToken.None); var db = scope.ServiceProvider.GetRequiredService<MediaDb>(); var old = DateTimeOffset.UtcNow.AddDays(-500); var asset = new MediaAsset { Id = id, TenantId = tenant, OwnerId = "owner", OriginalFileName = name, DetectedMimeType = type == MediaType.Image ? "image/png" : "video/mp4", Extension = Path.GetExtension(name), FileSize = bytes.Length, MediaType = type, OriginalStorageKey = key, CreatedAt = old, UpdatedAt = old }; db.MediaAssets.Add(asset); db.MediaProcessingJobs.Add(new MediaProcessingJob { MediaAssetId = id, MediaAsset = asset, Status = ProcessingStatus.Pending, Attempts = 4, CreatedAt = old }); await db.SaveChangesAsync(); return id; }
    static async Task<Guid> UploadBytesAsync(HttpClient client, string tenant, byte[] bytes) { var token = Token(tenant, "owner", ["read", "upload", "manage"]); using var c = new HttpRequestMessage(HttpMethod.Post, "/api/v1/media/uploads") { Content = JsonContent.Create(new { fileName = "duplicate.png", length = bytes.Length, contentType = "image/png" }) }; c.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token); using var created = await client.SendAsync(c); Assert.Equal(HttpStatusCode.Created, created.StatusCode); var upload = (await created.Content.ReadFromJsonAsync<UploadResponse>())!.Id; using var p = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/media/uploads/{upload}") { Content = new ByteArrayContent(bytes) }; p.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token); p.Headers.Add("Upload-Offset", "0"); using var patched = await client.SendAsync(p); Assert.Equal(HttpStatusCode.OK, patched.StatusCode); using var done = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/media/uploads/{upload}/complete"); done.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token); using var completed = await client.SendAsync(done); Assert.True(completed.StatusCode == HttpStatusCode.Accepted, await completed.Content.ReadAsStringAsync()); return (await completed.Content.ReadFromJsonAsync<CompleteResponse>())!.Id; }
    static async Task MarkJobsOldAsync(MediaApiFactory factory, IReadOnlyCollection<Guid> ids) { await using var scope = factory.Services.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<MediaDb>(); foreach (var j in await db.MediaProcessingJobs.Where(x => ids.Contains(x.MediaAssetId)).ToListAsync()) j.CreatedAt = DateTimeOffset.UtcNow.AddDays(-500); await db.SaveChangesAsync(); }
    static async Task PrepareReadyReferenceAsync(MediaApiFactory factory, Guid id, byte[] bytes) { await using var scope = factory.Services.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<MediaDb>(); var asset = await db.MediaAssets.Include(x => x.Variants).SingleAsync(x => x.Id == id); asset.ContentHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant(); asset.ProcessingStatus = ProcessingStatus.Completed; db.MediaProcessingJobs.RemoveRange(db.MediaProcessingJobs.Where(x => x.MediaAssetId == id)); db.MediaVariants.Add(new MediaVariant { MediaAssetId = id, Name = "original", ContentType = asset.DetectedMimeType, Size = asset.FileSize, StorageKey = asset.OriginalStorageKey }); await db.SaveChangesAsync(); }
    static async Task ClearQueuedJobsAsync(MediaApiFactory factory) { await using var scope = factory.Services.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<MediaDb>(); await db.MediaProcessingJobs.Where(x => x.Status == ProcessingStatus.Pending || x.Status == ProcessingStatus.Running).ExecuteDeleteAsync(); }
    static async Task MarkDeletedOldAsync(MediaApiFactory factory, Guid id) { await using var scope = factory.Services.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<MediaDb>(); var a = await db.MediaAssets.SingleAsync(x => x.Id == id); a.IsDeleted = true; a.DeletedAt = DateTimeOffset.UtcNow.AddDays(-500); await db.SaveChangesAsync(); }
    static async Task RunWorkerAsync(MediaApiFactory factory, IReadOnlyCollection<Guid> ids, bool failed) { await using var scope = factory.Services.CreateAsyncScope(); var worker = new ProcessingWorker(scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(), scope.ServiceProvider.GetRequiredService<IObjectStorage>(), scope.ServiceProvider.GetRequiredService<ILogger<ProcessingWorker>>()); using var cts = new CancellationTokenSource(); await worker.StartAsync(cts.Token); try { for (var i = 0; i < 150; i++) { await Task.Delay(200); await using var check = factory.Services.CreateAsyncScope(); var db = check.ServiceProvider.GetRequiredService<MediaDb>(); var states = await db.MediaAssets.Where(x => ids.Contains(x.Id)).Select(x => x.ProcessingStatus).ToListAsync(); if (states.Count == ids.Count && states.All(x => failed ? x == ProcessingStatus.Failed : x == ProcessingStatus.Completed)) return; } throw new TimeoutException("worker did not reach final state"); } finally { cts.Cancel(); await worker.StopAsync(CancellationToken.None); } }
    static async Task RunPurgeAsync(MediaApiFactory factory, Guid id) { await using var scope = factory.Services.CreateAsyncScope(); var worker = new SoftDeletePurgeWorker(scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(), scope.ServiceProvider.GetRequiredService<IObjectStorage>(), Microsoft.Extensions.Options.Options.Create(new LifecycleOptions { DeletedRetentionDays = 1 }), Microsoft.Extensions.Options.Options.Create(new ModerationOptions()), scope.ServiceProvider.GetRequiredService<ILogger<SoftDeletePurgeWorker>>()); using var cts = new CancellationTokenSource(); await worker.StartAsync(cts.Token); try { for (var i = 0; i < 50; i++) { await Task.Delay(100); await using var check = factory.Services.CreateAsyncScope(); if (!await check.ServiceProvider.GetRequiredService<MediaDb>().MediaAssets.AnyAsync(x => x.Id == id)) return; } throw new TimeoutException("purge did not remove asset"); } finally { cts.Cancel(); await worker.StopAsync(CancellationToken.None); } }
    static string Token(string tenant, string user, string[] scopes) { var now = DateTimeOffset.UtcNow; var claims = new List<Claim> { new(JwtRegisteredClaimNames.Sub, user), new("biz", tenant), new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")), new("types", "image/png"), new("maxBytes", "1000000"), new(JwtRegisteredClaimNames.Iat, now.ToUnixTimeSeconds().ToString()) }; claims.AddRange(scopes.Select(x => new Claim("scope", x))); return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(Issuer, Audience, claims, now.UtcDateTime, now.AddMinutes(10).UtcDateTime, new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)), SecurityAlgorithms.HmacSha256))); }
    sealed record UploadResponse(Guid Id); sealed record CompleteResponse(Guid Id, ProcessingStatus Status);
}

public sealed class DevelopmentMissingDeliveryFactory : MediaApiFactory { protected override void ConfigureWebHost(IWebHostBuilder builder) { base.ConfigureWebHost(builder); builder.UseEnvironment("Development"); builder.UseSetting("Delivery:SigningSecret", ""); builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?> { ["Delivery:SigningSecret"] = "" })); } }

public sealed class CleanClamdFactory(int port) : MediaApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?> { ["ClamAV:Enabled"] = "true", ["ClamAV:Host"] = "127.0.0.1", ["ClamAV:Port"] = port.ToString(), ["ClamAV:TimeoutSeconds"] = "3" }));
        builder.ConfigureTestServices(services => services.AddSingleton<IMalwareScanner, AlwaysCleanScanner>());
    }
}

public sealed class AlwaysCleanScanner : IMalwareScanner
{
    public Task<ScanResult> ScanAsync(Stream content, CancellationToken ct) => Task.FromResult(new ScanResult(true));
}

public sealed class CleanClamd : IAsyncDisposable
{
    readonly TcpListener listener = new(System.Net.IPAddress.Loopback, 0); readonly CancellationTokenSource stop = new(); readonly Task loop;
    public int Port => ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    public CleanClamd() { listener.Start(); loop = Task.Run(ServeAsync); }
    async Task ServeAsync() { try { while (!stop.IsCancellationRequested) { using var client = await listener.AcceptTcpClientAsync(stop.Token); await using var stream = client.GetStream(); var buffer = new byte[4096]; var received = new List<byte>(); int read; while ((read = await stream.ReadAsync(buffer, stop.Token)) > 0) { received.AddRange(buffer.AsSpan(0, read).ToArray()); if (received.Count >= 4 && received[^4..].All(x => x == 0)) { await stream.WriteAsync(Encoding.ASCII.GetBytes("stream: OK\0"), stop.Token); break; } } } } catch (OperationCanceledException) when (stop.IsCancellationRequested) { } catch (ObjectDisposedException) { } }
    public async ValueTask DisposeAsync() { stop.Cancel(); listener.Stop(); try { await loop; } catch (OperationCanceledException) { } stop.Dispose(); }
}
