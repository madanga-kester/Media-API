using System.Security.Cryptography;
using Media.Application;
using Media.Domain;
using Media.Infrastructure;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

public sealed class Round2dIntegrationTests
{
    static readonly byte[] Image = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    [Fact]
    public async Task Five_identical_assets_one_worker_share_original_and_purge_by_reference_count()
    {
        using var factory = new ManualWorkerFactory();
        var tenant = "round2d-one-" + Guid.NewGuid().ToString("N");
        var ids = await SeedAssetsAsync(factory, tenant, 5);
        await RunWorkersAsync(factory, ids, 1);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var assets = await db.MediaAssets.Include(x => x.Variants).Where(x => ids.Contains(x.Id)).ToListAsync();
        Assert.Equal(5, assets.Count);
        Assert.All(assets, x => Assert.Equal(ProcessingStatus.Completed, x.ProcessingStatus));
        Assert.Single(assets.Select(x => x.OriginalStorageKey).Distinct());
        Assert.Single(assets.Select(x => x.ContentHash).Distinct());
        var originalKey = assets[0].OriginalStorageKey;
        var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
        await MarkDeletedOldAsync(factory, ids[0]);
        await RunPurgeAsync(factory, ids[0]);
        Assert.True(await storage.ExistsAsync(originalKey, CancellationToken.None));
        await MarkDeletedOldAsync(factory, ids[1]);
        await RunPurgeAsync(factory, ids[1]);
        Assert.True(await storage.ExistsAsync(originalKey, CancellationToken.None));
        for (var i = 2; i < ids.Count; i++) { await MarkDeletedOldAsync(factory, ids[i]); await RunPurgeAsync(factory, ids[i]); }
        Assert.False(await storage.ExistsAsync(originalKey, CancellationToken.None));
    }

    [Fact]
    public async Task Five_identical_assets_two_workers_complete_once_with_shared_variants()
    {
        using var factory = new ManualWorkerFactory();
        var tenant = "round2d-two-" + Guid.NewGuid().ToString("N");
        var ids = await SeedAssetsAsync(factory, tenant, 5);
        await RunWorkersAsync(factory, ids, 2);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var assets = await db.MediaAssets.Include(x => x.Variants).Where(x => ids.Contains(x.Id)).ToListAsync();
        Assert.Equal(5, assets.Count);
        Assert.All(assets, x => Assert.Equal(ProcessingStatus.Completed, x.ProcessingStatus));
        Assert.Single(assets.Select(x => x.OriginalStorageKey).Distinct());
        Assert.Single(assets.Select(x => string.Join('|', x.Variants.OrderBy(v => v.Name).Select(v => v.Name + '=' + v.StorageKey))).Distinct());
        Assert.Equal(5, await db.MediaProcessingJobs.CountAsync(x => ids.Contains(x.MediaAssetId) && x.Status == ProcessingStatus.Completed));
        Assert.Equal(5, await db.OutboxEvents.CountAsync(x => x.EventType == "media-ready" && ids.Any(id => x.PayloadJson.Contains(id.ToString()))));
    }

    [Fact]
    public async Task Identical_bytes_in_different_tenants_do_not_share_original_storage()
    {
        using var factory = new ManualWorkerFactory();
        var ids = await SeedAssetsAsync(factory, "round2d-a-" + Guid.NewGuid().ToString("N"), 1);
        ids.AddRange(await SeedAssetsAsync(factory, "round2d-b-" + Guid.NewGuid().ToString("N"), 1));
        await RunWorkersAsync(factory, ids, 2);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var assets = await db.MediaAssets.Where(x => ids.Contains(x.Id)).ToListAsync();
        Assert.Equal(2, assets.Count);
        Assert.All(assets, x => Assert.Equal(ProcessingStatus.Completed, x.ProcessingStatus));
        Assert.NotEqual(assets[0].OriginalStorageKey, assets[1].OriginalStorageKey);
        Assert.Equal(assets[0].ContentHash, assets[1].ContentHash);
    }

    [Fact]
    public async Task Two_workers_finalize_at_least_fifty_duplicate_jobs_once()
    {
        using var factory = new ManualWorkerFactory();
        var ids = await SeedAssetsAsync(factory, "round2d-fifty-" + Guid.NewGuid().ToString("N"), 50);
        await RunWorkersAsync(factory, ids, 2);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        Assert.Equal(50, await db.MediaProcessingJobs.CountAsync(x => ids.Contains(x.MediaAssetId) && x.Status == ProcessingStatus.Completed));
        Assert.Equal(50, await db.MediaAssets.CountAsync(x => ids.Contains(x.Id) && x.ProcessingStatus == ProcessingStatus.Completed));
        Assert.Equal(50, await db.OutboxEvents.CountAsync(x => x.EventType == "media-ready" && ids.Any(id => x.PayloadJson.Contains(id.ToString()))));
    }

    static async Task<List<Guid>> SeedAssetsAsync(MediaApiFactory factory, string tenant, int count)
    {
        var ids = new List<Guid>();
        await using var scope = factory.Services.CreateAsyncScope();
        var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        for (var i = 0; i < count; i++)
        {
            var id = Guid.NewGuid(); ids.Add(id); var key = "originals/round2d/" + id.ToString("N") + ".png";
            await storage.PutAsync(key, new MemoryStream(Image), "image/png", CancellationToken.None);
            var asset = new MediaAsset { Id = id, TenantId = tenant, OwnerId = "owner", OriginalFileName = "same.png", DetectedMimeType = "image/png", Extension = ".png", FileSize = Image.Length, MediaType = MediaType.Image, OriginalStorageKey = key, CreatedAt = DateTimeOffset.UtcNow.AddSeconds(i), UpdatedAt = DateTimeOffset.UtcNow };
            db.MediaAssets.Add(asset); db.MediaProcessingJobs.Add(new MediaProcessingJob { MediaAssetId = id, MediaAsset = asset, Status = ProcessingStatus.Pending, CreatedAt = asset.CreatedAt });
        }
        await db.SaveChangesAsync();
        return ids;
    }

    static async Task RunWorkersAsync(MediaApiFactory factory, IReadOnlyCollection<Guid> ids, int count)
    {
        var workers = new List<(ProcessingWorker Worker, CancellationTokenSource Cts)>();
        for (var i = 0; i < count; i++) { var scope = factory.Services.CreateScope(); var worker = new ProcessingWorker(scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(), scope.ServiceProvider.GetRequiredService<IObjectStorage>(), scope.ServiceProvider.GetRequiredService<ILogger<ProcessingWorker>>()); var cts = new CancellationTokenSource(); workers.Add((worker, cts)); await worker.StartAsync(cts.Token); }
        try
        {
            for (var i = 0; i < 900; i++) { await Task.Delay(100); await using var scope = factory.Services.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<MediaDb>(); var states = await db.MediaAssets.Where(x => ids.Contains(x.Id)).Select(x => x.ProcessingStatus).ToListAsync(); if (states.Count == ids.Count && states.All(x => x == ProcessingStatus.Completed)) return; }
            throw new TimeoutException("duplicate worker jobs did not complete");
        }
        finally { foreach (var item in workers) { item.Cts.Cancel(); await item.Worker.StopAsync(CancellationToken.None); item.Cts.Dispose(); } }
    }

    static async Task MarkDeletedOldAsync(MediaApiFactory factory, Guid id)
    {
        await using var scope = factory.Services.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<MediaDb>(); var asset = await db.MediaAssets.SingleAsync(x => x.Id == id); asset.IsDeleted = true; asset.DeletedAt = DateTimeOffset.UtcNow.AddDays(-500); await db.SaveChangesAsync();
    }

    static async Task RunPurgeAsync(MediaApiFactory factory, Guid id)
    {
        await using var scope = factory.Services.CreateAsyncScope(); var worker = new SoftDeletePurgeWorker(scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(), scope.ServiceProvider.GetRequiredService<IObjectStorage>(), Microsoft.Extensions.Options.Options.Create(new LifecycleOptions { DeletedRetentionDays = 1 }), Microsoft.Extensions.Options.Options.Create(new ModerationOptions()), scope.ServiceProvider.GetRequiredService<ILogger<SoftDeletePurgeWorker>>()); using var cts = new CancellationTokenSource(); await worker.StartAsync(cts.Token); try { for (var i = 0; i < 50; i++) { await Task.Delay(100); await using var check = factory.Services.CreateAsyncScope(); if (!await check.ServiceProvider.GetRequiredService<MediaDb>().MediaAssets.AnyAsync(x => x.Id == id)) return; } throw new TimeoutException("purge did not remove duplicate asset"); } finally { cts.Cancel(); await worker.StopAsync(CancellationToken.None); }
    }
}

public class ManualWorkerFactory : MediaApiFactory
{
    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
    }
}
