using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Media.Application;
using Media.Domain;

namespace Media.Infrastructure;

public sealed record StorageIdentityValue(string Provider, string Bucket, string EndpointHostHash);
public sealed class StorageIdentityOptions { public string ServiceName { get; set; } = "api"; }

public static class StorageIdentityRules
{
    public static StorageIdentityValue FromOptions(StorageOptions options, string provider)
    {
        var endpoint = options.Endpoint.Trim();
        if (!endpoint.Contains("://", StringComparison.Ordinal)) endpoint = (options.UseSsl ? "https://" : "http://") + endpoint;
        var host = Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ? uri.Host.ToLowerInvariant() : "";
        var hostHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(host))).ToLowerInvariant();
        return new StorageIdentityValue(provider.ToLowerInvariant(), options.Bucket, hostHash);
    }

    public static bool Matches(StorageIdentityValue left, StorageIdentityValue right) =>
        string.Equals(left.Provider, right.Provider, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(left.Bucket, right.Bucket, StringComparison.Ordinal) &&
        string.Equals(left.EndpointHostHash, right.EndpointHostHash, StringComparison.Ordinal);

    public static bool HasMismatch(IReadOnlyCollection<StorageIdentityRecord> records)
    {
        var active = records.Where(x => x.LastSeenAt >= DateTimeOffset.UtcNow.AddSeconds(-90)).ToArray();
        var apis = active.Where(x => x.ServiceName.Equals("api", StringComparison.OrdinalIgnoreCase)).ToArray();
        var workers = active.Where(x => x.ServiceName.Equals("worker", StringComparison.OrdinalIgnoreCase)).ToArray();
        return apis.Any(api => workers.Any(worker => !Matches(
            new StorageIdentityValue(api.Provider, api.Bucket, api.EndpointHostHash),
            new StorageIdentityValue(worker.Provider, worker.Bucket, worker.EndpointHostHash))));
    }
}

public sealed class StorageIdentityReporter(
    IServiceScopeFactory scopes,
    IObjectStorage storage,
    IOptions<StorageOptions> options,
    IOptions<StorageIdentityOptions> serviceOptions,
    ILogger<StorageIdentityReporter> logger) : BackgroundService
{
    private readonly string instanceId = $"{Process.GetCurrentProcess().ProcessName}-{Environment.ProcessId}-{Guid.NewGuid():N}";
    private string? lastMismatch;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var identity = StorageIdentityRules.FromOptions(options.Value, storage.ProviderName);
        var serviceName = serviceOptions.Value.ServiceName;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
                var row = await db.StorageIdentities.SingleOrDefaultAsync(x => x.InstanceId == instanceId, stoppingToken);
                if (row is null)
                {
                    row = new StorageIdentityRecord { InstanceId = instanceId, ServiceName = serviceName, Provider = identity.Provider, Bucket = identity.Bucket, EndpointHostHash = identity.EndpointHostHash, StartedAt = DateTimeOffset.UtcNow };
                    db.StorageIdentities.Add(row);
                }
                row.LastSeenAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync(stoppingToken);
                var active = await db.StorageIdentities.AsNoTracking().Where(x => x.LastSeenAt >= DateTimeOffset.UtcNow.AddSeconds(-90)).ToListAsync(stoppingToken);
                var mismatch = StorageIdentityRules.HasMismatch(active);
                if (mismatch)
                {
                    var signature = string.Join(";", active.OrderBy(x => x.InstanceId).Select(x => $"{x.ServiceName}:{x.Provider}:{x.Bucket}:{x.EndpointHostHash}"));
                    if (!string.Equals(signature, lastMismatch, StringComparison.Ordinal)) logger.LogError("Active API/Worker storage identities differ. Storage delivery may fail. Identities={StorageIdentities}", signature);
                    lastMismatch = signature;
                }
                else lastMismatch = null;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Could not persist or compare storage identity."); }
            await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken);
        }
    }
}

public sealed class StorageIdentityHealthCheck(MediaDb db) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        var active = await db.StorageIdentities.AsNoTracking().Where(x => x.LastSeenAt >= DateTimeOffset.UtcNow.AddSeconds(-90)).ToListAsync(ct);
        if (active.Count == 0) return HealthCheckResult.Degraded("No active API or Worker storage identity has been persisted.");
        if (StorageIdentityRules.HasMismatch(active)) return HealthCheckResult.Degraded("Active API and Worker storage identities differ by provider, bucket, or endpoint host hash.");
        return HealthCheckResult.Healthy("Active API and Worker storage identities match.");
    }
}
