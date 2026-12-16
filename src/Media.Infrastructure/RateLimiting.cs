using System.Data;
using System.Threading.RateLimiting;
using Media.Application;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Media.Infrastructure;

public sealed class DatabaseRateLimiterStore(IServiceScopeFactory scopes)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DatabaseRateLimiter> limiters = new();
    public RateLimiter Get(string key, int limit, TimeSpan window) => limiters.GetOrAdd($"{key}:{limit}:{window.Ticks}", _ => new DatabaseRateLimiter(scopes, key, limit, window));
}

public sealed class DatabaseRateLimiter(IServiceScopeFactory scopes, string key, int limit, TimeSpan window) : RateLimiter
{
    private readonly IServiceScopeFactory scopes = scopes;
    private readonly string key = key;
    private readonly int limit = Math.Max(1, limit);
    private readonly TimeSpan window = window;

    protected override ValueTask<RateLimitLease> AcquireAsyncCore(int permitCount, CancellationToken cancellationToken)
        => new(ReserveAsync(permitCount, cancellationToken));

    protected override RateLimitLease AttemptAcquireCore(int permitCount)
        => ReserveAsync(permitCount, CancellationToken.None).GetAwaiter().GetResult();

    private async Task<RateLimitLease> ReserveAsync(int permitCount, CancellationToken ct)
    {
        if (permitCount != 1) return new DatabaseLease(false, TimeSpan.Zero);
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open) await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.Transaction = (NpgsqlTransaction)tx.GetDbTransaction();
        command.CommandText = "SELECT \"WindowStart\", \"Count\" FROM \"RateLimitCounters\" WHERE \"Key\" = @key FOR UPDATE";
        command.Parameters.AddWithValue("key", key);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset start;
        int count;
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct)) { start = reader.GetFieldValue<DateTimeOffset>(0); count = reader.GetInt32(1); }
            else { start = now; count = 0; }
        }
        if (now - start >= window) { start = now; count = 0; }
        var allowed = count < limit;
        if (allowed)
        {
            count++;
            await using var write = connection.CreateCommand();
            write.Transaction = (NpgsqlTransaction)tx.GetDbTransaction();
            write.CommandText = "INSERT INTO \"RateLimitCounters\" (\"Key\", \"WindowStart\", \"Count\") VALUES (@key, @start, @count) ON CONFLICT (\"Key\") DO UPDATE SET \"WindowStart\" = @start, \"Count\" = @count";
            write.Parameters.AddWithValue("key", key); write.Parameters.AddWithValue("start", start); write.Parameters.AddWithValue("count", count);
            await write.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return new DatabaseLease(allowed, allowed ? TimeSpan.Zero : start.Add(window) - now);
    }

    protected override void Dispose(bool disposing) { }
    public override RateLimiterStatistics? GetStatistics() => null;
    public override TimeSpan? IdleDuration => null;
}

public sealed class DatabaseLease(bool acquired, TimeSpan retryAfter) : RateLimitLease
{
    public override bool IsAcquired => acquired;
    public override IEnumerable<string> MetadataNames => retryAfter > TimeSpan.Zero ? [] : [];
    public override bool TryGetMetadata(string metadataName, out object? metadata)
    {
        metadata = null; return false;
    }
}
