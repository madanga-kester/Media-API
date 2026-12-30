using System.Data;
using System.Net.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Media.Application;
using Media.Domain;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Media.Infrastructure;

public sealed class ProcessingWorker(IServiceScopeFactory scopes, IObjectStorage storage, ILogger<ProcessingWorker> log, IOptions<DuplicateDetectionOptions> duplicateOptions) : BackgroundService
{
    public ProcessingWorker(IServiceScopeFactory scopes, IObjectStorage storage, ILogger<ProcessingWorker> log) : this(scopes, storage, log, Options.Create(new DuplicateDetectionOptions())) { }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<MediaDb>(); var processor = scope.ServiceProvider.GetRequiredService<IMediaProcessor>();
                var jobs = await ClaimJobsAsync(db, stoppingToken);
                foreach (var job in jobs)
                {
                    try
                    {
                        var asset = job.MediaAsset!; await using var source = await storage.OpenReadAsync(asset.OriginalStorageKey, stoppingToken); using var hashAlgorithm = System.Security.Cryptography.SHA256.Create(); var hash = Convert.ToHexString(await hashAlgorithm.ComputeHashAsync(source, stoppingToken)).ToLowerInvariant(); asset.ContentHash = hash;
                        var knownHash = await scope.ServiceProvider.GetRequiredService<IKnownHashList>().FindAsync(hash, stoppingToken);
                        if (knownHash is not null)
                        {
                            asset.ModerationState = ModerationState.Blocked; asset.ModerationReason = knownHash.ReasonCode; asset.ModeratedAt = DateTimeOffset.UtcNow; asset.ModeratedBy = knownHash.AddedBy; asset.ProcessingStatus = ProcessingStatus.Completed; asset.UpdatedAt = DateTimeOffset.UtcNow; job.Status = ProcessingStatus.Completed; job.CompletedAt = DateTimeOffset.UtcNow; job.LockedUntil = null;
                            db.MediaModerationEvents.Add(new MediaModerationEvent { MediaAssetId = asset.Id, TenantId = asset.TenantId ?? "", ToState = ModerationState.Blocked, ReasonCode = knownHash.ReasonCode, Actor = knownHash.AddedBy, Source = "hash_list" });
                            db.MediaAuditLogs.Add(new MediaAuditLog { OwnerId = asset.OwnerId, TenantId = asset.TenantId, Action = "moderation_blocked", MediaAssetId = asset.Id, DetailsJson = $"{{\"source\":\"hash_list\",\"reasonCode\":\"{knownHash.ReasonCode}\"}}" });
                            var hashPayload = $"{{\"id\":\"{asset.Id}\",\"reasonCode\":\"{knownHash.ReasonCode}\"}}";
                            if (!await db.OutboxEvents.AnyAsync(x => x.EventType == "media-blocked" && x.PayloadJson == hashPayload, stoppingToken)) db.OutboxEvents.Add(new OutboxEvent { EventType = "media-blocked", TenantId = asset.TenantId, PayloadJson = hashPayload });
                            CdnPurge.Enqueue(db, asset.TenantId, asset.Id);
                            await db.SaveChangesAsync(stoppingToken);
                            continue;
                        }
                        var originalKey = asset.OriginalStorageKey;
                        await using var dedupTransaction = await db.Database.BeginTransactionAsync(stoppingToken);
                        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtext({asset.TenantId + ":" + hash}))", stoppingToken);
                        var duplicate = await db.MediaAssets.AsNoTracking().Include(x => x.Variants).Where(x => x.Id != asset.Id && x.TenantId == asset.TenantId && x.ContentHash == hash && x.ProcessingStatus == ProcessingStatus.Completed && !x.IsDeleted).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).FirstOrDefaultAsync(stoppingToken);
                        var oldVariants = await db.MediaVariants.Where(x => x.MediaAssetId == asset.Id).ToListAsync(stoppingToken); IReadOnlyList<MediaVariant> generated;
                        if (duplicate is not null)
                        {
                            asset.OriginalStorageKey = duplicate.OriginalStorageKey;
                            asset.Width = duplicate.Width; asset.Height = duplicate.Height; asset.DurationSeconds = duplicate.DurationSeconds; asset.HasAudio = duplicate.HasAudio; asset.AudioLoudnessDb = duplicate.AudioLoudnessDb; asset.AspectRatio = duplicate.AspectRatio; asset.Placeholder = duplicate.Placeholder; asset.DominantColor = duplicate.DominantColor; asset.HlsMasterStorageKey = duplicate.HlsMasterStorageKey; asset.DefaultPosterStorageKey = duplicate.DefaultPosterStorageKey; asset.PosterKeysJson = duplicate.PosterKeysJson; asset.VideoCodec = duplicate.VideoCodec; asset.ImageFormat = duplicate.ImageFormat;
                            generated = duplicate.Variants.Select(x => new MediaVariant { MediaAssetId = asset.Id, Name = x.Name, ContentType = x.ContentType, Size = x.Size, Width = x.Width, Height = x.Height, StorageKey = x.StorageKey }).ToList();
                        }
                        else generated = await processor.ProcessAsync(asset, asset.OriginalStorageKey, stoppingToken);
                        if (duplicateOptions.Value.Mode.Equals("Hold", StringComparison.OrdinalIgnoreCase) && asset.PerceptualHash is not null) { var near = await db.MediaAssets.Where(x => x.Id != asset.Id && x.TenantId == asset.TenantId && x.OwnerId != asset.OwnerId && x.PerceptualHash != null && x.ProcessingStatus == ProcessingStatus.Completed && !x.IsDeleted).AsNoTracking().ToListAsync(stoppingToken); if (near.Any(x => Hamming(asset.PerceptualHash, x.PerceptualHash!) <= duplicateOptions.Value.HoldDistance)) { asset.ModerationState = ModerationState.PendingReview; asset.ModerationReason = "near_duplicate"; db.MediaModerationEvents.Add(new MediaModerationEvent { MediaAssetId = asset.Id, TenantId = asset.TenantId ?? "", ToState = ModerationState.PendingReview, ReasonCode = "near_duplicate", Actor = "system", Source = "duplicate_detection" }); db.MediaAuditLogs.Add(new MediaAuditLog { MediaAssetId = asset.Id, TenantId = asset.TenantId, OwnerId = asset.OwnerId, Action = "moderation_pendingreview", DetailsJson = "{\"reasonCode\":\"near_duplicate\"}" }); } }
                        var safetyScan = scope.ServiceProvider.GetRequiredService<SafetyScanService>();
                        await safetyScan.RunAsync(db, asset, generated, job.Attempts, stoppingToken);
                        db.MediaVariants.RemoveRange(oldVariants); var finalizedVariants = generated.Where(x => !string.IsNullOrWhiteSpace(x.Name)).GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Select(x => x.First()).ToList(); foreach (var variant in finalizedVariants) { variant.MediaAssetId = asset.Id; db.MediaVariants.Add(variant); } asset.ProcessingStatus = ProcessingStatus.Completed; asset.UpdatedAt = DateTimeOffset.UtcNow; job.Status = ProcessingStatus.Completed; job.CompletedAt = DateTimeOffset.UtcNow; job.LockedUntil = null; var steps = await db.MediaProcessingSteps.Where(x => x.MediaAssetId == asset.Id && x.Step != SafetyScanService.StepName).ToListAsync(stoppingToken); foreach (var step in steps) { step.Status = ProcessingStepStatus.Completed; step.CompletedAt = DateTimeOffset.UtcNow; step.LockedUntil = null; } var readyPayload = $"{{\"id\":\"{asset.Id}\"}}";
                        if (!await db.OutboxEvents.AnyAsync(x => x.EventType == "media-ready" && x.PayloadJson == readyPayload, stoppingToken)) db.OutboxEvents.Add(new OutboxEvent { EventType = "media-ready", TenantId = asset.TenantId, PayloadJson = readyPayload });
                        await db.SaveChangesAsync(stoppingToken);
                        await dedupTransaction.CommitAsync(stoppingToken);
                        foreach (var oldVariant in oldVariants.Where(x => generated.All(y => y.StorageKey != x.StorageKey))) if (!await db.MediaVariants.AsNoTracking().AnyAsync(x => x.MediaAssetId != asset.Id && x.StorageKey == oldVariant.StorageKey, stoppingToken)) try { await storage.DeleteAsync(oldVariant.StorageKey, stoppingToken); } catch (Exception ex) { log.LogWarning(ex, "Could not delete replaced variant {StorageKey}", oldVariant.StorageKey); }
                        if (duplicate is not null && originalKey != asset.OriginalStorageKey && !await db.MediaAssets.AsNoTracking().AnyAsync(x => x.Id != asset.Id && x.OriginalStorageKey == originalKey, stoppingToken) && !await db.MediaVariants.AsNoTracking().AnyAsync(x => x.MediaAssetId != asset.Id && x.StorageKey == originalKey, stoppingToken)) try { await storage.DeleteAsync(originalKey, stoppingToken); } catch (Exception ex) { log.LogWarning(ex, "Could not delete duplicate original {StorageKey}", originalKey); }
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        job.Status = ProcessingStatus.Pending; job.MediaAsset!.ProcessingStatus = ProcessingStatus.Pending; job.LockedUntil = null; job.LastError = null;
                        var activeSteps = await db.MediaProcessingSteps.Where(x => x.MediaAssetId == job.MediaAssetId && x.Status == ProcessingStepStatus.Running).ToListAsync(CancellationToken.None);
                        foreach (var step in activeSteps) { step.Status = ProcessingStepStatus.Pending; step.LockedUntil = null; }
                        await db.SaveChangesAsync(CancellationToken.None);
                        throw;
                    }
                    catch (Exception ex)
                    {
                        var failureCode = ex is MediaValidationException validationException ? validationException.Code : ex.Message;
                        job.LastError = failureCode; job.Status = job.Attempts >= 5 ? ProcessingStatus.Failed : ProcessingStatus.Pending; job.MediaAsset!.ProcessingStatus = job.Attempts >= 5 ? ProcessingStatus.Failed : ProcessingStatus.Pending; job.LockedUntil = null; var failedSteps = await db.MediaProcessingSteps.Where(x => x.MediaAssetId == job.MediaAssetId && x.Status != ProcessingStepStatus.Completed).ToListAsync(stoppingToken); foreach (var step in failedSteps) { step.Status = job.Attempts >= 5 ? ProcessingStepStatus.Failed : ProcessingStepStatus.Pending; if (step.Step is not ("transcode-ladder" or "hls" or "posters" or SafetyScanService.StepName)) step.Attempts++; step.LastError = failureCode; step.LockedUntil = null; } db.MediaProcessingErrors.Add(new MediaProcessingError { MediaProcessingJobId = job.Id, Message = failureCode.Length > 2048 ? failureCode[^2048..] : failureCode, StackTrace = ex.ToString() });
                        if (job.Attempts >= 5)
                        {
                            var failedPayload = $"{{\"id\":\"{job.MediaAssetId}\",\"error\":\"processing_failed\"}}";
                            await using var terminalTransaction = await db.Database.BeginTransactionAsync(stoppingToken);
                            if (!await db.OutboxEvents.AnyAsync(x => x.EventType == "processing-failed" && x.PayloadJson == failedPayload, stoppingToken))
                            {
                                if (job.MediaAsset.TenantId is not null)
                                {
                                    var quota = await db.StoreQuotas.FromSqlInterpolated($"SELECT * FROM \"StoreQuotas\" WHERE \"TenantId\" = {job.MediaAsset.TenantId} FOR UPDATE").SingleOrDefaultAsync(stoppingToken);
                                    if (quota is not null) { quota.UsedBytes = Math.Max(0, quota.UsedBytes - job.MediaAsset.FileSize); quota.UsedFiles = Math.Max(0, quota.UsedFiles - 1); quota.UpdatedAt = DateTimeOffset.UtcNow; }
                                }
                                db.OutboxEvents.Add(new OutboxEvent { EventType = "processing-failed", TenantId = job.MediaAsset.TenantId, PayloadJson = failedPayload });
                            }
                            log.LogError(ex, "Media job {JobId} failed", job.Id); await db.SaveChangesAsync(stoppingToken); await terminalTransaction.CommitAsync(stoppingToken);
                            continue;
                        }
                        log.LogError(ex, "Media job {JobId} failed", job.Id); await db.SaveChangesAsync(stoppingToken);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogError(ex, "Processing loop error"); }
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
        }
    }

    private static int Hamming(string left, string right) => System.Numerics.BitOperations.PopCount(Convert.ToUInt64(left, 16) ^ Convert.ToUInt64(right, 16));

    private static async Task<List<MediaProcessingJob>> ClaimJobsAsync(MediaDb db, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct); var now = DateTimeOffset.UtcNow;
                var jobs = await db.MediaProcessingJobs.FromSqlInterpolated($"SELECT * FROM \"MediaProcessingJobs\" WHERE (\"Status\" = {(int)ProcessingStatus.Pending} OR (\"Status\" = {(int)ProcessingStatus.Running} AND \"LockedUntil\" < {now})) AND \"Attempts\" < 5 ORDER BY \"CreatedAt\" LIMIT 4 FOR UPDATE SKIP LOCKED").Include(x => x.MediaAsset).ToListAsync(ct);
                foreach (var job in jobs) { job.Status = ProcessingStatus.Running; job.Attempts++; job.StartedAt = now; job.LockedUntil = now.AddMinutes(15); }
                await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); return jobs;
            }
            catch (Exception ex) when (attempt < 5 && (ex is DbUpdateConcurrencyException || ex is Npgsql.PostgresException { SqlState: "40001" }))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50 * (attempt + 1)), ct);
                db.ChangeTracker.Clear();
            }
        }
    }
}

public sealed class ExpiredUploadCleanup(IServiceScopeFactory scopes, IOptions<StorageOptions> storageOptions, ILogger<ExpiredUploadCleanup> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<MediaDb>(); var media = scope.ServiceProvider.GetRequiredService<MediaService>(); var now = DateTimeOffset.UtcNow;
                var expired = await db.UploadSessions.Where(x => x.ExpiresAt < now && (x.Status == UploadStatus.Uploading || x.Status == UploadStatus.Pending)).Select(x => x.Id).ToListAsync(ct);
                foreach (var id in expired) await media.ExpireAsync(id, ct);
                if (storageOptions.Value.Provider.Equals("s3", StringComparison.OrdinalIgnoreCase))
                {
                    var multipart = scope.ServiceProvider.GetRequiredService<IMultipartUploadStorage>(); var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>(); var cutoff = DateTime.UtcNow.AddSeconds(-Math.Max(1, storageOptions.Value.IncompleteMultipartMaxAgeSeconds));
                    foreach (var upload in await multipart.ListIncompleteMultipartUploadsAsync(ct))
                    {
                        if (upload.InitiatedAt > cutoff) continue;
                        await multipart.AbortMultipartAsync(upload.Key, upload.UploadId, ct); try { await storage.DeleteAsync(upload.Key, ct); } catch { }
                        var session = await db.UploadSessions.SingleOrDefaultAsync(x => x.MultipartUploadId == upload.UploadId, ct);
                        if (session is not null && session.Status is UploadStatus.Uploading or UploadStatus.Pending) { session.ExpiresAt = DateTimeOffset.UtcNow; await db.SaveChangesAsync(ct); await media.ExpireAsync(session.Id, ct); }
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Upload cleanup failed"); }
            await Task.Delay(TimeSpan.FromMinutes(10), ct);
        }
    }
}

public sealed class UploadTokenReplayCleanup(IServiceScopeFactory scopes, ILogger<UploadTokenReplayCleanup> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var store = scope.ServiceProvider.GetRequiredService<PostgresUploadTokenReplayStore>();
                await store.RemoveExpiredAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Upload-token replay cleanup failed"); }
            await Task.Delay(TimeSpan.FromMinutes(10), ct);
        }
    }
}

public sealed class DuplicateDetectionOptions { public string Mode { get; set; } = "Off"; public int HoldDistance { get; set; } = 8; }

public sealed class LifecycleOptions
{
    public int DeletedRetentionDays { get; set; } = 30;
    public string? WebhookUrl { get; set; }
    public string WebhookSecret { get; set; } = "";
    public bool OrphanCleanupDryRun { get; set; } = true;
    public int OrphanCleanupGraceHours { get; set; } = 24;
    public int WebhookMaxAttempts { get; set; } = 8;
    public double WebhookRetryBaseSeconds { get; set; } = 2;
    public double OutboxPollIntervalSeconds { get; set; } = 10;
    public int StuckProcessingTimeoutMinutes { get; set; } = 30;
    public int StuckProcessingPollSeconds { get; set; } = 60;
}

public sealed class StuckProcessingRecoveryWorker(IServiceScopeFactory scopes, IOptions<LifecycleOptions> options, ILogger<StuckProcessingRecoveryWorker> log) : BackgroundService
{
    public static async Task<int> RecoverStuckAsync(MediaDb db, DateTimeOffset now, TimeSpan timeout, CancellationToken ct)
    {
        var cutoff = now - timeout;
        var jobs = await db.MediaProcessingJobs.Include(x => x.MediaAsset).Where(x => x.Status == ProcessingStatus.Running && x.StartedAt < cutoff && (x.LockedUntil == null || x.LockedUntil < now)).ToListAsync(ct);
        foreach (var job in jobs)
        {
            job.Status = ProcessingStatus.Pending;
            job.LockedUntil = null;
            job.LastError = "worker_lease_expired";
            job.MediaAsset!.ProcessingStatus = ProcessingStatus.Pending;
            job.MediaAsset.UpdatedAt = now;
            var steps = await db.MediaProcessingSteps.Where(x => x.MediaAssetId == job.MediaAssetId && x.Status == ProcessingStepStatus.Running).ToListAsync(ct);
            foreach (var step in steps) { step.Status = ProcessingStepStatus.Pending; step.LockedUntil = null; }
        }
        if (jobs.Count > 0) await db.SaveChangesAsync(ct);
        RuntimeCounters.RecordRecoveredStuckJobs(jobs.Count);
        return jobs.Count;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
                var count = await RecoverStuckAsync(db, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(Math.Max(1, options.Value.StuckProcessingTimeoutMinutes)), ct);
                if (count > 0) log.LogWarning("Recovered {JobCount} processing jobs with expired worker leases", count);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Stuck processing recovery failed"); }
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(5, options.Value.StuckProcessingPollSeconds)), ct);
        }
    }
}

public sealed class SoftDeletePurgeWorker(IServiceScopeFactory scopes, IObjectStorage storage, IOptions<LifecycleOptions> options, IOptions<ModerationOptions> moderationOptions, ILogger<SoftDeletePurgeWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<MediaDb>(); var cutoff = DateTimeOffset.UtcNow.AddDays(-Math.Max(1, options.Value.DeletedRetentionDays)); var blockedCutoff = DateTimeOffset.UtcNow.AddDays(-Math.Max(0, moderationOptions.Value.BlockedRetentionDays)); var assets = await db.MediaAssets.Include(x => x.Variants).Where(x => (x.IsDeleted && x.DeletedAt < cutoff) || (!x.IsDeleted && x.ModerationState == ModerationState.Blocked && x.ModeratedAt < blockedCutoff)).Take(100).ToListAsync(ct);
                var storedKeys = await storage.ListKeysAsync(ct);
                foreach (var asset in assets)
                {
                    var blockedPurge = !asset.IsDeleted && asset.ModerationState == ModerationState.Blocked;
                    if (blockedPurge && asset.TenantId is not null)
                    {
                        var quota = await db.StoreQuotas.SingleOrDefaultAsync(x => x.TenantId == asset.TenantId, ct);
                        if (quota is not null) { quota.UsedBytes = Math.Max(0, quota.UsedBytes - asset.FileSize); quota.UsedFiles = Math.Max(0, quota.UsedFiles - 1); quota.UpdatedAt = DateTimeOffset.UtcNow; }
                    }
                    foreach (var prefix in new[] { $"hls/{asset.Id:N}/", $"posters/{asset.Id:N}/", $"quarantine/{asset.Id:N}/", $"variants/{asset.Id:N}/" }) await storage.DeletePrefixAsync(prefix, ct);
                    var prefixKeys = storedKeys.Where(x => x.StartsWith($"hls/{asset.Id:N}/", StringComparison.Ordinal) || x.StartsWith($"posters/{asset.Id:N}/", StringComparison.Ordinal));
                    var objectKeys = asset.Variants.Select(x => x.StorageKey).Append(asset.OriginalStorageKey).Concat(new[] { asset.HlsMasterStorageKey, asset.DefaultPosterStorageKey }.OfType<string>()).Concat(prefixKeys).Distinct(StringComparer.Ordinal);
                    foreach (var key in objectKeys)
                    {
                        var referenced = await db.MediaAssets.AsNoTracking().AnyAsync(x => x.Id != asset.Id && x.OriginalStorageKey == key, ct) || await db.MediaVariants.AsNoTracking().AnyAsync(x => x.MediaAssetId != asset.Id && x.StorageKey == key, ct);
                        if (!referenced) await storage.DeleteAsync(key, ct);
                    }
                    db.MediaAssets.Remove(asset);
                }
                if (assets.Count > 0) await db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Soft delete purge failed"); }
            await Task.Delay(TimeSpan.FromHours(1), ct);
        }
    }
}

public sealed class OrphanCleanupWorker(IServiceScopeFactory scopes, IObjectStorage storage, IOptions<LifecycleOptions> options, ILogger<OrphanCleanupWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<MediaDb>(); var keys = await storage.ListKeysAsync(ct); var referenced = await db.MediaAssets.AsNoTracking().Select(x => x.OriginalStorageKey).Concat(db.MediaVariants.AsNoTracking().Select(x => x.StorageKey)).Distinct().ToListAsync(ct); var present = keys.ToHashSet(StringComparer.Ordinal); var cutoff = DateTimeOffset.UtcNow.AddHours(-Math.Max(1, options.Value.OrphanCleanupGraceHours));
                var assetIds = (await db.MediaAssets.AsNoTracking().Select(x => x.Id).ToListAsync(ct)).Select(x => x.ToString("N")).ToHashSet(StringComparer.Ordinal);
                foreach (var key in keys.Where(x => !referenced.Contains(x, StringComparer.Ordinal) && !(x.Split('/') is ["hls" or "watermarked-hls" or "posters", var assetId, _, ..] && assetIds.Contains(assetId)) && !x.StartsWith("exports/", StringComparison.Ordinal)).Concat(referenced.Where(x => !present.Contains(x))).Distinct(StringComparer.Ordinal).OrderBy(x => x))
                {
                    var existsInStorage = present.Contains(key); var existing = await db.OrphanReports.OrderByDescending(x => x.FoundAt).FirstOrDefaultAsync(x => x.StorageKey == key && !x.Deleted, ct); if (existing is null) { db.OrphanReports.Add(new OrphanReport { StorageKey = key, Provider = storage.ProviderName, EligibleAfter = DateTimeOffset.UtcNow.AddHours(Math.Max(1, options.Value.OrphanCleanupGraceHours)), DryRun = options.Value.OrphanCleanupDryRun }); log.LogWarning("Orphan storage key reported: {StorageKey}", key); }
                    else if (existsInStorage && !options.Value.OrphanCleanupDryRun && existing.EligibleAfter <= cutoff) { await storage.DeleteAsync(key, ct); existing.Deleted = true; log.LogInformation("Orphan storage key deleted: {StorageKey}", key); }
                }
                await db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Orphan cleanup failed"); }
            await Task.Delay(TimeSpan.FromHours(1), ct);
        }
    }
}

public sealed class OutboxDispatcher(IServiceScopeFactory scopes, HttpClient client, IOptions<LifecycleOptions> options, ILogger<OutboxDispatcher> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var endpoint = options.Value.WebhookUrl;
                if (!string.IsNullOrWhiteSpace(endpoint))
                {
                    using var scope = scopes.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
                    await using var claimTransaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
                    var claimNow = DateTimeOffset.UtcNow;
                    var events = await db.OutboxEvents.FromSqlInterpolated($"SELECT * FROM \"OutboxEvents\" WHERE \"Delivered\" = FALSE AND \"DeadLetter\" = FALSE AND \"EventType\" <> 'cdn-purge' AND (\"DeliveryClaimed\" = FALSE OR \"NextAttemptAt\" IS NULL OR \"NextAttemptAt\" <= {claimNow}) ORDER BY \"CreatedAt\" LIMIT 20 FOR UPDATE SKIP LOCKED").ToListAsync(ct);
                    foreach (var item in events) { item.DeliveryClaimed = true; item.NextAttemptAt = claimNow.AddMinutes(5); }
                    await db.SaveChangesAsync(ct); await claimTransaction.CommitAsync(ct);
                    foreach (var item in events)
                    {
                        try
                        {
                            var webhookPayload = CreateWebhookPayload(item);
                            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StringContent(webhookPayload, System.Text.Encoding.UTF8, "application/json") };
                            using var h = new System.Security.Cryptography.HMACSHA256(System.Text.Encoding.UTF8.GetBytes(options.Value.WebhookSecret));
                            request.Headers.Add("X-Mabiz-Signature", Convert.ToHexString(h.ComputeHash(System.Text.Encoding.UTF8.GetBytes(webhookPayload))).ToLowerInvariant());
                            request.Headers.Add("X-Mabiz-Event-Id", item.Id.ToString());
                            request.Headers.Add("X-Mabiz-Timestamp", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
                            using var response = await client.SendAsync(request, ct);
                            if (response.IsSuccessStatusCode) { item.Delivered = true; item.DeliveryClaimed = false; item.NextAttemptAt = null; } else throw new InvalidOperationException("Webhook returned " + (int)response.StatusCode);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { item.DeliveryClaimed = false; item.NextAttemptAt = null; break; }
                        catch (Exception ex)
                        {
                            item.Attempts++; item.DeliveryClaimed = false; item.NextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(Math.Min(3600, Math.Pow(options.Value.WebhookRetryBaseSeconds, item.Attempts))); item.DeadLetter = item.Attempts >= options.Value.WebhookMaxAttempts; log.LogWarning(ex, "Outbox event {Id} delivery failed at attempt {Attempts}", item.Id, item.Attempts); if (item.DeadLetter) log.LogWarning("Outbox event {Id} dead-lettered after {Attempts} attempts", item.Id, item.Attempts);
                        }
                    }
                    await db.SaveChangesAsync(ct);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Outbox dispatcher failed"); }
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(0.05, options.Value.OutboxPollIntervalSeconds)), ct);
        }
    }

    private static string CreateWebhookPayload(OutboxEvent item)
    {
        JsonObject payload;
        try { payload = JsonNode.Parse(item.PayloadJson) as JsonObject ?? new JsonObject(); }
        catch (JsonException) { payload = new JsonObject { ["rawPayload"] = item.PayloadJson }; }
        payload["eventId"] ??= item.Id.ToString();
        payload["eventType"] ??= item.EventType;
        payload["occurredAt"] ??= item.CreatedAt;
        payload["tenantId"] ??= item.TenantId;
        if (payload["mediaId"] is null && payload["id"] is JsonValue id && id.TryGetValue<Guid>(out var mediaId)) payload["mediaId"] = mediaId;
        return payload.ToJsonString();
    }
}
