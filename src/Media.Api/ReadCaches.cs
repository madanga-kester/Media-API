using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;

public sealed class MediaReadCache
{
    readonly ConcurrentDictionary<string, long> versions = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, SemaphoreSlim> countGates = new(StringComparer.Ordinal);
    readonly IConfiguration configuration;

    public MediaReadCache(IConfiguration configuration) => this.configuration = configuration;
    public TimeSpan CountTtl => TimeSpan.FromSeconds(Math.Max(1, configuration.GetValue<int?>("MediaReadCache:CountTtlSeconds") ?? 15));

    public long Version(string tenantId) => versions.GetOrAdd(tenantId, 0);

    public void Invalidate(string? tenantId)
    {
        if (!string.IsNullOrWhiteSpace(tenantId)) versions.AddOrUpdate(tenantId, 1, (_, value) => value + 1);
    }

    public async Task<int> GetCountAsync(IMemoryCache cache, string key, Func<Task<int>> factory, CancellationToken ct)
    {
        if (cache.TryGetValue(key, out int cached)) return cached;
        var gate = countGates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (cache.TryGetValue(key, out cached)) return cached;
            var value = await factory();
            cache.Set(key, value, CountTtl);
            return value;
        }
        finally { gate.Release(); }
    }
}
