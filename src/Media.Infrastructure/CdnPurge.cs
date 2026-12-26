using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Media.Application;
using Media.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Media.Infrastructure;

public sealed class CdnPurgeOptions
{
    public string Provider { get; set; } = "None";
    public int BatchSize { get; set; } = 30;
    public int MaxAttempts { get; set; } = 8;
    public int RetryBaseSeconds { get; set; } = 2;
    public int PollSeconds { get; set; } = 5;
    public int TimeoutSeconds { get; set; } = 15;
    public CloudflarePurgeOptions Cloudflare { get; set; } = new();
}

public sealed class CloudflarePurgeOptions
{
    public string? ZoneId { get; set; }
    public string? ApiToken { get; set; }
    public string ApiBaseUrl { get; set; } = "https://api.cloudflare.com/client/v4";
}

public static class CdnPurge
{
    public const string EventType = "cdn-purge";
    public static volatile bool Enabled;

    public static void Configure(IConfiguration configuration) => Enabled = string.Equals(configuration["Cdn:Purge:Provider"], "Cloudflare", StringComparison.OrdinalIgnoreCase);

    public static void Enqueue(MediaDb db, string? tenantId, Guid mediaId)
    {
        if (!Enabled || tenantId is null) return;
        db.OutboxEvents.Add(new OutboxEvent { EventType = EventType, TenantId = tenantId, PayloadJson = JsonSerializer.Serialize(new { mediaId, requestedAt = DateTimeOffset.UtcNow }) });
    }

    public static async Task<List<string>> BuildUrlsAsync(MediaDb db, IObjectStorage storage, string publicBaseUrl, Guid mediaId, CancellationToken ct)
    {
        var asset = await db.MediaAssets.AsNoTracking().Include(x => x.Variants).SingleOrDefaultAsync(x => x.Id == mediaId, ct);
        if (asset is null) return [];
        var root = publicBaseUrl.TrimEnd('/') + "/api/v1/media/" + mediaId;
        var urls = new HashSet<string>(StringComparer.Ordinal);
        foreach (var variant in asset.Variants)
        {
            if (variant.Name == "hls-master") { urls.Add(root + "/hls/master.m3u8"); continue; }
            if (variant.Name.StartsWith("watermarked-hls-", StringComparison.Ordinal)) continue;
            if (variant.Name.StartsWith("hls-", StringComparison.Ordinal))
            {
                var rendition = variant.Name[4..];
                urls.Add(root + "/hls/" + rendition + "/index.m3u8");
                try
                {
                    await using var stream = await storage.OpenReadAsync($"hls/{mediaId:N}/{rendition}/index.m3u8", ct);
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    string? line;
                    while ((line = await reader.ReadLineAsync(ct)) is not null)
                        if (line.Length > 0 && line[0] != '#') urls.Add(root + "/hls/" + rendition + "/" + line.Trim());
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { }
                continue;
            }
            urls.Add(root + "/variants/" + Uri.EscapeDataString(variant.Name));
        }
        urls.Add(root + "/posters/default");
        foreach (var poster in ReadList(asset.PosterKeysJson)) urls.Add(root + "/posters/" + Uri.EscapeDataString(poster));
        return urls.ToList();
    }

    private static List<string> ReadList(string? json)
    {
        try { return string.IsNullOrWhiteSpace(json) ? [] : JsonSerializer.Deserialize<List<string>>(json) ?? []; }
        catch (JsonException) { return []; }
    }
}

public sealed class CdnPurgeWorker(IServiceScopeFactory scopes, IObjectStorage storage, IOptions<CdnPurgeOptions> options, IConfiguration configuration, ILogger<CdnPurgeWorker> log) : BackgroundService
{
    private readonly HttpClient http = new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var o = options.Value;
            try
            {
                if (string.Equals(o.Provider, "Cloudflare", StringComparison.OrdinalIgnoreCase)) await ProcessAsync(o, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "cdn_purge_iteration_failed"); }
            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(o.PollSeconds, 1, 300)), ct);
        }
    }

    public async Task ProcessAsync(CdnPurgeOptions o, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        var now = DateTimeOffset.UtcNow;
        var events = await db.OutboxEvents.FromSqlInterpolated($"SELECT * FROM \"OutboxEvents\" WHERE \"EventType\" = 'cdn-purge' AND \"Delivered\" = FALSE AND \"DeadLetter\" = FALSE AND (\"NextAttemptAt\" IS NULL OR \"NextAttemptAt\" <= {now}) ORDER BY \"CreatedAt\" LIMIT 20 FOR UPDATE SKIP LOCKED").ToListAsync(ct);
        foreach (var item in events)
        {
            try
            {
                var baseUrl = configuration["Delivery:PublicBaseUrl"];
                if (string.IsNullOrWhiteSpace(baseUrl)) throw new InvalidOperationException("Delivery:PublicBaseUrl is required for CDN purge.");
                var mediaId = JsonDocument.Parse(item.PayloadJson).RootElement.GetProperty("mediaId").GetGuid();
                var urls = await CdnPurge.BuildUrlsAsync(db, storage, baseUrl, mediaId, ct);
                for (var i = 0; i < urls.Count; i += Math.Clamp(o.BatchSize, 1, 100)) await PostAsync(o, urls.Skip(i).Take(Math.Clamp(o.BatchSize, 1, 100)).ToList(), ct);
                item.Delivered = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                item.Attempts++;
                item.NextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(Math.Min(3600, Math.Pow(Math.Max(2, o.RetryBaseSeconds), item.Attempts)));
                if (item.Attempts >= Math.Max(1, o.MaxAttempts))
                {
                    item.DeadLetter = true;
                    RuntimeCounters.RecordCdnPurgeFailure();
                    log.LogWarning("cdn_purge_failed event_id={EventId} attempts={Attempts} exception_type={ExceptionType}", item.Id, item.Attempts, ex.GetType().Name);
                }
            }
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private async Task PostAsync(CdnPurgeOptions o, List<string> files, CancellationToken ct)
    {
        var cf = o.Cloudflare;
        if (string.IsNullOrWhiteSpace(cf.ZoneId) || string.IsNullOrWhiteSpace(cf.ApiToken)) throw new InvalidOperationException("Cloudflare zone id and API token are required.");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{cf.ApiBaseUrl.TrimEnd('/')}/zones/{Uri.EscapeDataString(cf.ZoneId)}/purge_cache");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cf.ApiToken);
        request.Content = new StringContent(JsonSerializer.Serialize(new { files }), Encoding.UTF8, "application/json");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(o.TimeoutSeconds, 1, 120)));
        using var response = await http.SendAsync(request, timeout.Token);
        var body = await response.Content.ReadAsStringAsync(timeout.Token);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException("Cloudflare purge returned HTTP " + (int)response.StatusCode);
        try { if (!JsonDocument.Parse(body).RootElement.GetProperty("success").GetBoolean()) throw new HttpRequestException("Cloudflare purge reported failure."); }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { throw new HttpRequestException("Cloudflare purge returned an unreadable response."); }
    }
}
