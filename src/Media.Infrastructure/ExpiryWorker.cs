using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Media.Application;
using Media.Domain;

namespace Media.Infrastructure;

public sealed class ExpiryWorker(IServiceScopeFactory scopes, IObjectStorage storage, IOptions<MediaExpiryOptions> options, ILogger<ExpiryWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
                var now = DateTimeOffset.UtcNow;
                var assets = await db.MediaAssets
                    .Include(x => x.Variants)
                    .Include(x => x.ProcessingSteps)
                    .Where(x => !x.IsDeleted && x.ExpiresAt != null && x.ExpiresAt <= now)
                    .ToListAsync(ct);

                foreach (var asset in assets)
                {
                    var keys = asset.Variants.Select(x => x.StorageKey)
                        .Append(asset.OriginalStorageKey)
                        .Append(asset.HlsMasterStorageKey)
                        .Append(asset.DefaultPosterStorageKey)
                        .OfType<string>()
                        .Concat(asset.ProcessingSteps
                            .Where(x => x.OutputsJson != null)
                            .SelectMany(x => ParseKeys(x.OutputsJson!)))
                        .Distinct(StringComparer.Ordinal)
                        .ToList();
                    var failed = new List<string>();

                    foreach (var key in keys)
                    {
                        var referenced = await db.MediaAssets.AsNoTracking().AnyAsync(x => x.Id != asset.Id && x.OriginalStorageKey == key, ct)
                            || await db.MediaVariants.AsNoTracking().AnyAsync(x => x.MediaAssetId != asset.Id && x.StorageKey == key, ct);
                        if (referenced) continue;
                        try { await storage.DeleteAsync(key, ct); }
                        catch (Exception ex) { failed.Add(key); log.LogWarning(ex, "Could not delete expired media object {StorageKey}", key); }
                    }

                    foreach (var prefix in new[]
                    {
                        $"hls/{asset.Id:N}/",
                        $"posters/{asset.Id:N}/",
                        $"quarantine/{asset.Id:N}/"
                    })
                    {
                        try { await storage.DeletePrefixAsync(prefix, ct); }
                        catch (Exception ex) { failed.Add(prefix); log.LogWarning(ex, "Could not delete expired media prefix {StoragePrefix}", prefix); }
                    }

                    asset.IsDeleted = true;
                    asset.DeletedAt = now;
                    var quota = await db.StoreQuotas.SingleOrDefaultAsync(x => x.TenantId == asset.TenantId, ct);
                    if (quota != null)
                    {
                        quota.UsedBytes = Math.Max(0, quota.UsedBytes - asset.FileSize);
                        quota.UsedFiles = Math.Max(0, quota.UsedFiles - 1);
                        quota.UpdatedAt = now;
                        var state = await db.QuotaWarningStates.SingleOrDefaultAsync(x => x.TenantId == quota.TenantId, ct);
                        if (state != null)
                        {
                            var percent = Math.Max(quota.MaxBytes <= 0 ? 0 : (int)(quota.UsedBytes * 100 / quota.MaxBytes), quota.MaxFiles <= 0 ? 0 : (int)(quota.UsedFiles * 100 / quota.MaxFiles));
                            if (percent < 80) state.LastWarningPercent = 0;
                        }
                    }

                    if (asset.TenantId != null && !await db.OutboxEvents.AnyAsync(x => x.EventType == "media-expired" && x.PayloadJson.Contains(asset.Id.ToString()), ct))
                    {
                        db.OutboxEvents.Add(new OutboxEvent { EventType = "media-expired", TenantId = asset.TenantId, PayloadJson = $"{{\"id\":\"{asset.Id}\"}}" });
                    }

                    CdnPurge.Enqueue(db, asset.TenantId, asset.Id);
                    if (failed.Count > 0) log.LogWarning("Expired media {MediaId} was marked deleted with {FailedKeyCount} storage cleanup failures", asset.Id, failed.Count);
                }

                if (assets.Count > 0) await db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Media expiry pass failed");
            }

            await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, options.Value.PollSeconds)), ct);
        }
    }

    private static IEnumerable<string> ParseKeys(string json)
    {
        try { return JsonSerializer.Deserialize<List<string>>(json) ?? []; }
        catch (JsonException) { return []; }
    }
}
