using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Media.Application;
using Media.Domain;
using Media.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

[Collection("Round2eSharedResources")]
public sealed class Round2eIntegrationTests
{
    const string Secret = "round2e-webhook-secret";

    [Fact]
    public async Task Webhook_receiver_verifies_hmac_and_retries_500_then_200()
    {
        using var factory = new Round2eFactory();
        var id = Guid.NewGuid();
        await SeedOutboxAsync(factory, id, "media-ready");
        var receiver = new RecordingWebhookHandler([HttpStatusCode.InternalServerError, HttpStatusCode.OK]);
        var dispatcher = CreateDispatcher(factory, receiver);
        using var cts = new CancellationTokenSource();
        await dispatcher.StartAsync(cts.Token);
        try
        {
            await WaitForAsync(async () => receiver.Requests.Count(x => x.Body.Contains(id.ToString())) >= 2 && await IsDeliveredAsync(factory, id));
            var requests = receiver.Requests.Where(x => x.Body.Contains(id.ToString())).ToList();
            Assert.Equal(2, requests.Count);
            var request = requests[0];
            var expected = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes(request.Body))).ToLowerInvariant();
            Assert.Equal(expected, request.Signature);
            Assert.True((requests[1].At - requests[0].At).TotalSeconds >= 2);
        }
        finally { cts.Cancel(); await dispatcher.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task Two_dispatchers_claim_one_event_and_deliver_once()
    {
        using var factory = new Round2eFactory();
        var id = Guid.NewGuid();
        await SeedOutboxAsync(factory, id, "media-deleted");
        var receiver = new RecordingWebhookHandler([HttpStatusCode.OK]);
        var first = CreateDispatcher(factory, receiver); var second = CreateDispatcher(factory, receiver);
        using var cts = new CancellationTokenSource();
        await first.StartAsync(cts.Token); await second.StartAsync(cts.Token);
        try { await WaitForAsync(async () => receiver.Requests.Count(x => x.Body.Contains(id.ToString())) >= 1 && await IsDeliveredAsync(factory, id)); Assert.Single(receiver.Requests, x => x.Body.Contains(id.ToString())); }
        finally { cts.Cancel(); await first.StopAsync(CancellationToken.None); await second.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task Orphan_cleanup_reports_missing_and_unreferenced_files_then_deletes_only_old_unreferenced_file()
    {
        using var factory = new Round2eFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var orphanKey = "orphans/round2e-" + Guid.NewGuid().ToString("N");
        await storage.PutAsync(orphanKey, new MemoryStream([1, 2, 3]), "application/octet-stream", CancellationToken.None);
        var missingKey = "missing/round2e-" + Guid.NewGuid().ToString("N");
        db.MediaAssets.Add(new MediaAsset { TenantId = "round2e-orphan", OwnerId = "owner", OriginalFileName = "missing.bin", DetectedMimeType = "application/octet-stream", FileSize = 3, OriginalStorageKey = missingKey });
        await db.SaveChangesAsync();
        Assert.Contains(orphanKey, await storage.ListKeysAsync(CancellationToken.None));
        await RunOrphanAsync(factory, true, orphanKey, missingKey);
        await using (var check = factory.Services.CreateAsyncScope()) { var reports = await check.ServiceProvider.GetRequiredService<MediaDb>().OrphanReports.Where(x => x.StorageKey == orphanKey || x.StorageKey == missingKey).ToListAsync(); Assert.Equal(2, reports.Count); Assert.All(reports, x => Assert.True(x.DryRun)); }
        Assert.True(await storage.ExistsAsync(orphanKey, CancellationToken.None));
        await using (var update = factory.Services.CreateAsyncScope()) { var reports = await update.ServiceProvider.GetRequiredService<MediaDb>().OrphanReports.Where(x => x.StorageKey == orphanKey).ToListAsync(); foreach (var report in reports) report.EligibleAfter = DateTimeOffset.UtcNow.AddDays(-2); await update.ServiceProvider.GetRequiredService<MediaDb>().SaveChangesAsync(); }
        await RunOrphanAsync(factory, false, orphanKey, missingKey);
        Assert.False(await storage.ExistsAsync(orphanKey, CancellationToken.None));
        Assert.False(await ExistsAsync(storage, missingKey));
    }

    [Fact]
    public async Task Failed_step_retry_preserves_completed_steps_and_writes_one_failure_event()
    {
        using var factory = new Round2eFactory(); var id = Guid.NewGuid(); var key = "originals/round2e-failed-" + id.ToString("N") + ".png";
        await using (var cleanup = factory.Services.CreateAsyncScope()) await cleanup.ServiceProvider.GetRequiredService<MediaDb>().MediaProcessingJobs.Where(x => x.Status == ProcessingStatus.Pending || x.Status == ProcessingStatus.Running).ExecuteDeleteAsync();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>(); await storage.PutAsync(key, new MemoryStream([1, 2, 3]), "image/png", CancellationToken.None);
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>(); var asset = new MediaAsset { Id = id, TenantId = "round2e-failed", OwnerId = "owner", OriginalFileName = "bad.png", DetectedMimeType = "image/png", Extension = ".png", FileSize = 3, MediaType = MediaType.Image, OriginalStorageKey = key }; db.MediaAssets.Add(asset); db.MediaProcessingJobs.Add(new MediaProcessingJob { Id = Guid.NewGuid(), MediaAssetId = id, MediaAsset = asset, Status = ProcessingStatus.Pending, Attempts = 3 }); db.MediaProcessingSteps.AddRange(new MediaProcessingStep { MediaAssetId = id, Step = "validate", Status = ProcessingStepStatus.Completed, Attempts = 1, CompletedAt = DateTimeOffset.UtcNow }, new MediaProcessingStep { MediaAssetId = id, Step = "transcode", Status = ProcessingStepStatus.Pending }); await db.SaveChangesAsync();
        }
        await RunFailureWorkerAsync(factory, id);
        await using var check = factory.Services.CreateAsyncScope(); var result = check.ServiceProvider.GetRequiredService<MediaDb>(); var completed = await result.MediaProcessingSteps.SingleAsync(x => x.MediaAssetId == id && x.Step == "validate"); var failed = await result.MediaProcessingSteps.SingleAsync(x => x.MediaAssetId == id && x.Step == "transcode"); Assert.Equal(ProcessingStepStatus.Completed, completed.Status); Assert.Equal(1, completed.Attempts); Assert.Equal(ProcessingStepStatus.Failed, failed.Status); Assert.Equal(2, failed.Attempts); var job = await result.MediaProcessingJobs.SingleAsync(x => x.MediaAssetId == id); Assert.Equal(2, await result.MediaProcessingErrors.CountAsync(x => x.MediaProcessingJobId == job.Id)); Assert.Equal(1, await result.OutboxEvents.CountAsync(x => x.EventType == "processing-failed" && x.PayloadJson.Contains(id.ToString())));
    }

    static OutboxDispatcher CreateDispatcher(MediaApiFactory factory, RecordingWebhookHandler receiver)
    {
        var scope = factory.Services.CreateScope();
        return new OutboxDispatcher(scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(), new HttpClient(receiver), Options.Create(new LifecycleOptions { WebhookUrl = "http://round2e.test/hook", WebhookSecret = Secret }), scope.ServiceProvider.GetRequiredService<ILogger<OutboxDispatcher>>());
    }

    static async Task SeedOutboxAsync(MediaApiFactory factory, Guid id, string type)
    {
        await using var scope = factory.Services.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<MediaDb>(); db.OutboxEvents.Add(new OutboxEvent { EventType = type, TenantId = "round2e", PayloadJson = JsonSerializer.Serialize(new { id }) }); await db.SaveChangesAsync();
    }

    static async Task<bool> IsDeliveredAsync(MediaApiFactory factory, Guid id)
    {
        await using var scope = factory.Services.CreateAsyncScope(); return await scope.ServiceProvider.GetRequiredService<MediaDb>().OutboxEvents.AnyAsync(x => x.PayloadJson.Contains(id.ToString()) && x.Delivered);
    }

    static async Task RunOrphanAsync(MediaApiFactory factory, bool dryRun, string orphanKey, string missingKey)
    {
        await using var scope = factory.Services.CreateAsyncScope(); var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>(); var worker = new OrphanCleanupWorker(scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(), storage, Options.Create(new LifecycleOptions { OrphanCleanupDryRun = dryRun, OrphanCleanupGraceHours = 1 }), scope.ServiceProvider.GetRequiredService<ILogger<OrphanCleanupWorker>>()); using var cts = new CancellationTokenSource(); await worker.StartAsync(cts.Token);
        try
        {
            for (var i = 0; i < 600; i++)
            {
                await using var check = factory.Services.CreateAsyncScope();
                var db = check.ServiceProvider.GetRequiredService<MediaDb>();
                var reported = await db.OrphanReports.CountAsync(x => x.StorageKey == orphanKey || x.StorageKey == missingKey);
                if (dryRun ? reported == 2 : !await storage.ExistsAsync(orphanKey, CancellationToken.None)) return;
                await Task.Delay(100);
            }
            await using var finalCheck = factory.Services.CreateAsyncScope();
            var finalDb = finalCheck.ServiceProvider.GetRequiredService<MediaDb>();
            var finalCount = await finalDb.OrphanReports.CountAsync(x => x.StorageKey == orphanKey || x.StorageKey == missingKey);
            throw new TimeoutException($"orphan cleanup did not reach the expected state: reports={finalCount}, orphanExists={await storage.ExistsAsync(orphanKey, CancellationToken.None)}");
        }
        finally { cts.Cancel(); await worker.StopAsync(CancellationToken.None); }
    }

    static async Task RunFailureWorkerAsync(MediaApiFactory factory, Guid id)
    {
        await using var scope = factory.Services.CreateAsyncScope(); var worker = new ProcessingWorker(scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(), scope.ServiceProvider.GetRequiredService<IObjectStorage>(), scope.ServiceProvider.GetRequiredService<ILogger<ProcessingWorker>>()); using var cts = new CancellationTokenSource(); await worker.StartAsync(cts.Token); try { for (var i = 0; i < 100; i++) { await Task.Delay(100); await using var check = factory.Services.CreateAsyncScope(); if (await check.ServiceProvider.GetRequiredService<MediaDb>().MediaAssets.AnyAsync(x => x.Id == id && x.ProcessingStatus == ProcessingStatus.Failed)) return; } throw new TimeoutException("failed worker job did not finalize"); } finally { cts.Cancel(); await worker.StopAsync(CancellationToken.None); }
    }

    static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 150; i++) { if (await condition()) return; await Task.Delay(200); } throw new TimeoutException("condition did not complete");
    }

    static async Task<bool> ExistsAsync(IObjectStorage storage, string key) => await storage.ExistsAsync(key, CancellationToken.None);

    sealed record RequestRecord(string Body, string Signature, DateTimeOffset At);

    sealed class RecordingWebhookHandler(IEnumerable<HttpStatusCode> statuses) : HttpMessageHandler
    {
        readonly ConcurrentQueue<HttpStatusCode> results = new(statuses); public List<RequestRecord> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken); var signature = request.Headers.GetValues("X-Mabiz-Signature").Single(); lock (Requests) Requests.Add(new RequestRecord(body, signature, DateTimeOffset.UtcNow)); return new HttpResponseMessage(results.TryDequeue(out var status) ? status : HttpStatusCode.OK);
        }
    }
}

public sealed class Round2eFactory : ManualWorkerFactory
{
    readonly string root = Path.Combine(Path.GetTempPath(), "mabiz-media-round2e-" + Guid.NewGuid().ToString("N"));

    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Storage:RootPath", root);
    }
}

[CollectionDefinition("Round2eSharedResources", DisableParallelization = true)]
public sealed class Round2eSharedResourcesCollection : ICollectionFixture<object> { }
