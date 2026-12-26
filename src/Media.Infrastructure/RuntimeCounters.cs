using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Media.Infrastructure;

public static class StorageObjectNotFound
{
    public static bool IsMissing(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException!)
        {
            if (current is FileNotFoundException or Minio.Exceptions.ObjectNotFoundException) return true;
            if (current is Amazon.S3.AmazonS3Exception s3 &&
                (s3.StatusCode == System.Net.HttpStatusCode.NotFound || s3.ErrorCode is "NoSuchKey" or "NotFound")) return true;
        }
        return false;
    }
}

public static class StorageConfigurationLog
{
    public static void Write(ILogger logger, IConfiguration configuration)
    {
        var raw = configuration["Storage:Endpoint"] ?? "localhost:9000";
        var normalized = raw.Contains("://", StringComparison.Ordinal) ? raw : "http://" + raw;
        var host = Uri.TryCreate(normalized, UriKind.Absolute, out var endpoint) ? endpoint.Host : "invalid";
        logger.LogInformation("storage configuration provider={StorageProvider} bucket={StorageBucket} endpoint_host={StorageEndpointHost}",
            configuration["Storage:Provider"] ?? "local", configuration["Storage:Bucket"] ?? "mabiz-media", host);
    }
}

public static class RuntimeCounters
{
    static long clamAvFailures;
    static long missingStorageObjects;
    static long recoveredStuckJobs;
    public static long ClamAvFailures => Interlocked.Read(ref clamAvFailures);
    public static long MissingStorageObjects => Interlocked.Read(ref missingStorageObjects);
    public static long RecoveredStuckJobs => Interlocked.Read(ref recoveredStuckJobs);
    public static void RecordClamAvFailure() => Interlocked.Increment(ref clamAvFailures);
    public static void RecordMissingStorageObject() => Interlocked.Increment(ref missingStorageObjects);
    public static void RecordRecoveredStuckJobs(long count) { if (count > 0) Interlocked.Add(ref recoveredStuckJobs, count); }
    static long cdnPurgeFailures;
    public static long CdnPurgeFailures => Interlocked.Read(ref cdnPurgeFailures);
    public static void RecordCdnPurgeFailure() => Interlocked.Increment(ref cdnPurgeFailures);
    static long storageCleanupFailures;
    public static long StorageCleanupFailures => Interlocked.Read(ref storageCleanupFailures);
    public static void RecordStorageCleanupFailure() => Interlocked.Increment(ref storageCleanupFailures);
}
