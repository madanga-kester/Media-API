using Media.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Media.Infrastructure;

public static class AlertingObjectStorageRegistration
{
    public static IServiceCollection AddAlertingObjectStorage<TStorage>(this IServiceCollection services)
        where TStorage : class, IObjectStorage, IPresignedUploadStorage, IMultipartUploadStorage
    {
        services.AddSingleton<TStorage>();
        services.AddSingleton<IObjectStorage>(sp => new AlertingObjectStorage<TStorage>(sp.GetRequiredService<TStorage>(), sp.GetRequiredService<ILogger<AlertingObjectStorage<TStorage>>>()));
        return services;
    }
}

public sealed class AlertingObjectStorage<TStorage>(TStorage inner, ILogger<AlertingObjectStorage<TStorage>> logger) : IObjectStorage, IPresignedUploadStorage, IMultipartUploadStorage
    where TStorage : class, IObjectStorage, IPresignedUploadStorage, IMultipartUploadStorage
{
    public static readonly EventId CleanupFailed = new(4100, "storage_cleanup_failed");

    public string ProviderName => inner.ProviderName;
    public Task PutAsync(string key, Stream content, string contentType, CancellationToken ct) => inner.PutAsync(key, content, contentType, ct);
    public Task<Stream> OpenReadAsync(string key, CancellationToken ct) => inner.OpenReadAsync(key, ct);
    public Task<bool> ExistsAsync(string key, CancellationToken ct) => inner.ExistsAsync(key, ct);
    public Task<IReadOnlyList<string>> ListKeysAsync(CancellationToken ct) => inner.ListKeysAsync(ct);
    public Task<string> CreatePresignedPutAsync(string key, string contentType, TimeSpan lifetime, CancellationToken ct) => inner.CreatePresignedPutAsync(key, contentType, lifetime, ct);
    public Task<string> InitiateMultipartAsync(string key, string contentType, CancellationToken ct) => inner.InitiateMultipartAsync(key, contentType, ct);
    public Task<IReadOnlyList<PresignedPartUpload>> CreatePresignedPartsAsync(string key, string uploadId, int partCount, TimeSpan lifetime, CancellationToken ct) => inner.CreatePresignedPartsAsync(key, uploadId, partCount, lifetime, ct);
    public Task CompleteMultipartAsync(string key, string uploadId, IReadOnlyList<MultipartPart> parts, CancellationToken ct) => inner.CompleteMultipartAsync(key, uploadId, parts, ct);
    public Task<IReadOnlyList<IncompleteMultipartUpload>> ListIncompleteMultipartUploadsAsync(CancellationToken ct) => inner.ListIncompleteMultipartUploadsAsync(ct);

    public Task DeleteAsync(string key, CancellationToken ct) => ReportAsync("delete", key, () => inner.DeleteAsync(key, ct), ct);
    public Task DeletePrefixAsync(string prefix, CancellationToken ct) => ReportAsync("delete_prefix", prefix, () => inner.DeletePrefixAsync(prefix, ct), ct);
    public Task AbortMultipartAsync(string key, string uploadId, CancellationToken ct) => ReportAsync("abort_multipart", key, () => inner.AbortMultipartAsync(key, uploadId, ct), ct);

    private async Task ReportAsync(string operation, string key, Func<Task> cleanup, CancellationToken ct)
    {
        try { await cleanup(); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            RuntimeCounters.RecordStorageCleanupFailure();
            logger.LogWarning(CleanupFailed, "storage_cleanup_failed operation={Operation} provider={Provider} storage_key={StorageKey} exception_type={ExceptionType}", operation, inner.ProviderName, key, ex.GetType().Name);
            throw;
        }
    }
}