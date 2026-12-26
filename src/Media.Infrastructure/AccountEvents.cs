using System.Text.Json;
using Media.Domain;

namespace Media.Infrastructure;

public static class AccountEvents
{
    public static OutboxEvent EraseCompleted(EraseJob job) => Create("erase-completed", job.TenantId, new { jobId = job.Id, target = job.Target, uploadedBy = job.UploadedBy, status = AccountJobStatus.Completed.ToString(), assetCount = job.DeletedAssetCount, deletedBytes = job.DeletedBytes });
    public static OutboxEvent EraseFailed(EraseJob job) => Create("erase-failed", job.TenantId, new { jobId = job.Id, target = job.Target, uploadedBy = job.UploadedBy, status = AccountJobStatus.Failed.ToString(), errorCode = job.LastError });
    public static OutboxEvent ExportReady(ExportJob job) => Create("export-ready", job.TenantId, new { jobId = job.Id, status = AccountJobStatus.Completed.ToString(), fileCount = job.FileCount, excludedCount = job.ExcludedCount, exportBytes = job.ExportBytes, totalBytes = job.TotalBytes, expiresAt = job.ExpiresAt });
    public static OutboxEvent ExportFailed(ExportJob job) => Create("export-failed", job.TenantId, new { jobId = job.Id, status = AccountJobStatus.Failed.ToString(), errorCode = job.LastError });

    private static OutboxEvent Create(string type, string tenantId, object payload) => new() { EventType = type, TenantId = tenantId, PayloadJson = JsonSerializer.Serialize(payload) };
}
