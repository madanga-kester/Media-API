using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Media.Application;
using Media.Domain;
namespace Media.Infrastructure;
public sealed class AccountDataWorker(IServiceScopeFactory scopes, IObjectStorage storage, IOptions<EraseOptions> eraseOptions, IOptions<ExportOptions> exportOptions, ILogger<AccountDataWorker> log) : BackgroundService
{
 protected override async Task ExecuteAsync(CancellationToken ct) { while (!ct.IsCancellationRequested) { try { using var scope=scopes.CreateScope(); var db=scope.ServiceProvider.GetRequiredService<MediaDb>(); await ProcessEraseAsync(db,ct); await ProcessExportAsync(db,ct); await CleanupExportsAsync(db,ct); } catch(Exception ex) when(ex is not OperationCanceledException) { log.LogError(ex,"Account-data worker iteration failed"); } await Task.Delay(TimeSpan.FromSeconds(Math.Max(1,Math.Min(60,eraseOptions.Value.PollSeconds))),ct); } }
 async Task ProcessEraseAsync(MediaDb db,CancellationToken ct) { var now=DateTimeOffset.UtcNow; await using var leaseTx=await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted,ct); var leaseUntil=now.AddMinutes(15); var jobs=await db.EraseJobs.FromSqlInterpolated($"SELECT * FROM \"EraseJobs\" WHERE ((\"Status\"={(int)AccountJobStatus.Pending} AND (\"LeaseUntil\" IS NULL OR \"LeaseUntil\" < {now})) OR (\"Status\"={(int)AccountJobStatus.Running} AND \"LeaseUntil\" < {now})) AND \"GraceUntil\" <= {now} ORDER BY \"CreatedAt\" LIMIT 4 FOR UPDATE SKIP LOCKED").ToListAsync(ct); foreach(var job in jobs){job.Status=AccountJobStatus.Running;job.Attempts++;job.StartedAt ??= now;job.LeaseId=Guid.NewGuid().ToString("N");job.LeaseUntil=leaseUntil;} await db.SaveChangesAsync(ct); await leaseTx.CommitAsync(ct); foreach(var job in jobs) { if(job.GraceUntil>now||job.Status==AccountJobStatus.Cancelled)continue; try { var q=db.MediaAssets.Where(x=>x.TenantId==job.TenantId);if(job.Target=="uploader")q=q.Where(x=>x.OwnerId==job.UploadedBy);var assets=await q.Include(x=>x.Variants).ToListAsync(ct);job.AssetCount=assets.Count;job.DeletedAssetCount=assets.Count;job.DeletedBytes=assets.Sum(x=>x.FileSize);foreach(var asset in assets){ if(!asset.IsDeleted){asset.IsDeleted=true;asset.DeletedAt=now;} asset.EraseJobId=job.Id; } var ids=assets.Select(x=>x.Id).ToHashSet(); await db.MediaAttachments.Where(x=>ids.Contains(x.MediaAssetId)).ExecuteDeleteAsync(ct);var keys=assets.SelectMany(a=>a.Variants.Select(v=>v.StorageKey).Append(a.OriginalStorageKey).Append(a.HlsMasterStorageKey).Append(a.DefaultPosterStorageKey).OfType<string>()).Distinct().ToList();var failed=new List<string>();foreach(var key in keys){var referenced=await db.MediaAssets.AnyAsync(x=>!ids.Contains(x.Id)&&x.OriginalStorageKey==key,ct)||await db.MediaVariants.AnyAsync(x=>!ids.Contains(x.MediaAssetId)&&x.StorageKey==key,ct);if(!referenced)try{await storage.DeleteAsync(key,ct);}catch{failed.Add(key);}}foreach(var asset in assets){foreach(var prefix in new[]{"hls/"+asset.Id.ToString("N")+"/","posters/"+asset.Id.ToString("N")+"/","quarantine/"+asset.Id.ToString("N")+"/"})try{await storage.DeletePrefixAsync(prefix,ct);}catch{failed.Add(prefix);}foreach(var step in await db.MediaProcessingSteps.AsNoTracking().Where(x=>x.MediaAssetId==asset.Id&&x.OutputsJson!=null).ToListAsync(ct)){try{foreach(var output in JsonSerializer.Deserialize<List<string>>(step.OutputsJson!)??[])await storage.DeleteAsync(output,ct);}catch{failed.Add("processing:"+asset.Id);}}}job.FailedKeyCount=failed.Count;job.FailedKeysJson=JsonSerializer.Serialize(failed);if(failed.Count==0){db.MediaAssets.RemoveRange(assets);var quota=await db.StoreQuotas.SingleOrDefaultAsync(x=>x.TenantId==job.TenantId,ct);if(quota!=null){quota.UsedBytes=Math.Max(0,quota.UsedBytes-job.DeletedBytes);quota.UsedFiles=Math.Max(0,quota.UsedFiles-job.DeletedAssetCount);quota.UpdatedAt=now;}db.MediaAuditLogs.Add(new MediaAuditLog{TenantId=job.TenantId,Action="account_erase_completed",DetailsJson=JsonSerializer.Serialize(new{job.Id,job.Target,job.UploadedBy,job.DeletedAssetCount,job.DeletedBytes})});}if(failed.Count==0){job.Status=AccountJobStatus.Completed;job.LastError=null;job.CompletedAt=now;job.LeaseUntil=null;db.OutboxEvents.Add(AccountEvents.EraseCompleted(job));}
else if(job.Attempts>=Math.Max(1,eraseOptions.Value.MaxAttempts)){job.Status=AccountJobStatus.Failed;job.LastError="erase_storage_delete_failed";job.CompletedAt=now;job.LeaseUntil=null;db.OutboxEvents.Add(AccountEvents.EraseFailed(job));log.LogWarning("erase_job_failed job_id={JobId} error_code={ErrorCode} attempts={Attempts}",job.Id,job.LastError,job.Attempts);}
else{job.Status=AccountJobStatus.Pending;job.LastError="storage_delete_failed";job.CompletedAt=null;job.LeaseUntil=now.AddMinutes(Math.Max(1,eraseOptions.Value.RetryDelayMinutes));}
await db.SaveChangesAsync(ct);}catch(Exception ex){log.LogError(ex,"Erase job {Id} failed",job.Id);job.Status=AccountJobStatus.Failed;job.LastError="erase_failed";job.CompletedAt=DateTimeOffset.UtcNow;job.LeaseUntil=null;db.OutboxEvents.Add(AccountEvents.EraseFailed(job));await db.SaveChangesAsync(ct);}} }
 async Task ProcessExportAsync(MediaDb db, CancellationToken ct)
 {
  await using var tx=await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted,ct); var claimNow=DateTimeOffset.UtcNow; var job=await db.ExportJobs.FromSqlInterpolated($"SELECT * FROM \"ExportJobs\" WHERE (\"Status\"={(int)AccountJobStatus.Pending} OR (\"Status\"={(int)AccountJobStatus.Running} AND \"LeaseUntil\" < {claimNow})) ORDER BY \"CreatedAt\" LIMIT 1 FOR UPDATE SKIP LOCKED").FirstOrDefaultAsync(ct); if(job==null){await tx.CommitAsync(ct);return;} job.Attempts++;
  if(job.Attempts>Math.Max(1,exportOptions.Value.MaxAttempts)){job.Status=AccountJobStatus.Failed;job.LastError="export_attempts_exceeded";job.CompletedAt=claimNow;job.LeaseUntil=null;db.OutboxEvents.Add(AccountEvents.ExportFailed(job));await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);log.LogWarning("export_job_failed job_id={JobId} error_code={ErrorCode}",job.Id,job.LastError);return;}
  job.Status=AccountJobStatus.Running;job.StartedAt=claimNow;job.LeaseId=Guid.NewGuid().ToString("N");job.LeaseUntil=claimNow.AddMinutes(Math.Clamp(exportOptions.Value.LeaseMinutes,1,240));job.FileCount=0;job.ExcludedCount=0;job.ExportBytes=0;job.TotalBytes=0;job.StorageKey=null;job.LastError=null;await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);
  var temp = Path.Combine(Path.GetTempPath(), "mabiz-export-" + job.Id + ".zip");
  try
  {
   var q = db.MediaAssets.AsNoTracking().Where(x => x.TenantId == job.TenantId && !x.IsDeleted);
   if (job.UploadedBy != null) q = q.Where(x => x.OwnerId == job.UploadedBy);
   if (job.CreatedFrom != null) q = q.Where(x => x.CreatedAt >= job.CreatedFrom);
   if (job.CreatedTo != null) q = q.Where(x => x.CreatedAt <= job.CreatedTo);
   if (job.MediaType != null) q = q.Where(x => x.MediaType == job.MediaType);
   if (job.EntityType != null && job.EntityId != null) q = q.Where(x => x.Attachments.Any(a => a.EntityType == job.EntityType && a.EntityId == job.EntityId));
   var assets = await q.Include(x => x.Attachments).OrderBy(x => x.CreatedAt).Take(exportOptions.Value.MaxFiles + 1).ToListAsync(ct);
   job.TotalBytes = assets.Sum(x => x.FileSize);
   if (assets.Count > exportOptions.Value.MaxFiles || job.TotalBytes > exportOptions.Value.MaxBytes) throw new InvalidOperationException("export_limits_exceeded");
   var manifest = new List<object>();
   using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1024 * 1024, FileOptions.SequentialScan))
   {
    using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, true))
    {
     foreach (var a in assets)
     {
      if (a.ModerationState != ModerationState.Approved) { job.ExcludedCount++; manifest.Add(new { assetId = a.Id, excluded = true, reason = a.ModerationState.ToString() }); continue; }
      await using var input = await storage.OpenReadAsync(a.OriginalStorageKey, ct);
      var entry = zip.CreateEntry(a.Id + "/" + Safe(a.OriginalFileName), CompressionLevel.Fastest);
      long size = 0; using var sha = SHA256.Create();
      await using (var output = entry.Open())
      {
       var buffer = new byte[1024 * 1024]; int n;
       while ((n = await input.ReadAsync(buffer, ct)) > 0) { await output.WriteAsync(buffer.AsMemory(0, n), ct); sha.TransformBlock(buffer, 0, n, null, 0); size += n; }
      }
      sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0); job.FileCount++; job.ExportBytes += size;
     manifest.Add(new { assetId = a.Id, originalFileName = a.OriginalFileName, contentType = a.DetectedMimeType, size, sha256 = Convert.ToHexString(sha.Hash!).ToLowerInvariant(), uploadedBy = a.OwnerId, createdAt = a.CreatedAt, title = a.Title, altText = a.AltText, tags = a.TagsJson, attachments = a.Attachments.Select(x => new { x.EntityType, x.EntityId, x.Role, x.SortOrder }), moderationState = a.ModerationState.ToString() });
     }
     var me = zip.CreateEntry("manifest.json"); await using var mw = new StreamWriter(me.Open()); await mw.WriteAsync(JsonSerializer.Serialize(new { manifestVersion = 2, assets = manifest, excludedCount = job.ExcludedCount }));
    }
    fs.Position = 0; job.StorageKey = "exports/t-" + TenantPartition(job.TenantId) + "/" + job.Id + ".zip"; await storage.PutAsync(job.StorageKey, fs, "application/zip", ct);
   }
   job.Status = AccountJobStatus.Completed; job.CompletedAt = DateTimeOffset.UtcNow; job.ExpiresAt = DateTimeOffset.UtcNow.AddDays(exportOptions.Value.RetentionDays); job.LastError = null; job.LeaseUntil = null; db.OutboxEvents.Add(AccountEvents.ExportReady(job)); await db.SaveChangesAsync(ct);
  }
  catch (Exception ex) { log.LogError(ex, "Export job {Id} failed", job.Id); job.Status = AccountJobStatus.Failed; job.LastError = ex.Message == "export_limits_exceeded" ? "export_limits_exceeded" : "export_failed"; job.CompletedAt = DateTimeOffset.UtcNow; job.LeaseUntil = null; db.OutboxEvents.Add(AccountEvents.ExportFailed(job)); await db.SaveChangesAsync(ct); try { File.Delete(temp); } catch { } }
  finally { try { File.Delete(temp); } catch { } }
 }
 async Task CleanupExportsAsync(MediaDb db,CancellationToken ct){var expired=await db.ExportJobs.Where(x=>x.ExpiresAt!=null&&x.ExpiresAt<DateTimeOffset.UtcNow&&x.StorageKey!=null).Take(50).ToListAsync(ct);foreach(var x in expired){try{await storage.DeleteAsync(x.StorageKey!,ct);}catch{}x.StorageKey=null;}if(expired.Count>0)await db.SaveChangesAsync(ct);}
 static string Safe(string n)=>new string(Path.GetFileName(n).Select(c=>char.IsLetterOrDigit(c)||c is '.' or '-' or '_'?c:'_').ToArray());
 static string TenantPartition(string tenantId) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(tenantId))).ToLowerInvariant();
}
