using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Media.Application;
using Media.Domain;
using Media.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Media.Api;

public sealed record HlsLinkResponse(string Url, DateTimeOffset ExpiresAt);

public static class HlsLinks
{
    public enum TokenResult { Valid, Expired, Invalid }

    public static (string Path, DateTimeOffset ExpiresAt) Create(Guid id, string secret, int? seconds, IConfiguration config, DateTimeOffset now)
    {
        var max = Math.Clamp(config.GetValue<int?>("Delivery:HlsLinkMaxSeconds") ?? 21600, 60, 86400);
        var ttl = Math.Clamp(seconds ?? config.GetValue<int?>("Delivery:HlsLinkDefaultSeconds") ?? 1800, 60, max);
        var expires = (now.ToUnixTimeSeconds() + ttl + 3599) / 3600 * 3600;
        return ($"/api/v1/media/{id}/hls/s/{expires}-{Sign(secret, id, expires)}/master.m3u8", DateTimeOffset.FromUnixTimeSeconds(expires));
    }

    public static string Sign(string secret, Guid id, long expires) => Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"hls|{id:N}|{expires}"))).ToLowerInvariant();

    public static TokenResult Validate(string token, Guid id, IEnumerable<string> secrets, DateTimeOffset now, out long expires)
    {
        expires = 0;
        var dash = token.IndexOf('-');
        if (dash <= 0 || token.Length - dash - 1 != 64 || !long.TryParse(token.AsSpan(0, dash), NumberStyles.None, CultureInfo.InvariantCulture, out expires)) return TokenResult.Invalid;
        var signature = Encoding.UTF8.GetBytes(token[(dash + 1)..]);
        var ok = false;
        foreach (var secret in secrets) ok |= CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(Sign(secret, id, expires)), signature);
        if (!ok) return TokenResult.Invalid;
        return expires < now.ToUnixTimeSeconds() ? TokenResult.Expired : TokenResult.Valid;
    }

    public static IEnumerable<string> Secrets(IConfiguration config) => new[] { config["Delivery:SigningSecret"], config["Delivery:PreviousSigningSecret"] }.Where(DeliveryPolicy.IsValidSecret).Cast<string>();

    private static bool Allowed(MediaAsset asset) => !asset.IsDeleted && asset.ModerationState == ModerationState.Approved && (asset.ExpiresAt is null || asset.ExpiresAt > DateTimeOffset.UtcNow);

    private static IResult? Check(string token, Guid id, IConfiguration config, out long expires)
    {
        var result = Validate(token, id, Secrets(config), DateTimeOffset.UtcNow, out expires);
        return result == TokenResult.Valid ? null : ApiErrors.Error(401, result == TokenResult.Expired ? "link_expired" : "invalid_signature");
    }

    private static void Headers(HttpResponse response, long expires)
    {
        var remaining = Math.Max(0, expires - DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        response.Headers.CacheControl = "public, max-age=" + Math.Min(remaining, 300);
        response.Headers.XContentTypeOptions = "nosniff";
    }

    public static async Task<IResult> ServeMasterAsync(Guid id, string token, int? maxHeight, string? quality, MediaDb db, IObjectStorage storage, IConfiguration config, HttpContext http, CancellationToken ct)
    {
        if (Check(token, id, config, out var expires) is { } denied) return denied;
        var asset = await db.MediaAssets.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (asset is null || !Allowed(asset)) return ApiErrors.NotFound();
        var variant = await db.MediaVariants.AsNoTracking().SingleOrDefaultAsync(x => x.MediaAssetId == id && x.Name == "hls-master", ct);
        if (variant is null || !asset.StorageProvider.Equals(storage.ProviderName, StringComparison.OrdinalIgnoreCase)) return ApiErrors.NotFound();
        Headers(http.Response, expires);
        var max = quality?.Equals("low", StringComparison.OrdinalIgnoreCase) == true ? 480 : maxHeight;
        if (HttpMethods.IsHead(http.Request.Method)) { http.Response.ContentType = variant.ContentType; if (max is not > 0) http.Response.ContentLength = variant.Size; return Results.Empty; }
        try
        {
            await using var stream = await storage.OpenReadAsync(variant.StorageKey, ct);
            using var reader = new StreamReader(stream);
            var text = await reader.ReadToEndAsync(ct);
            return Results.Text(max is > 0 ? FilterMaster(text, max.Value) : text, variant.ContentType);
        }
        catch (Exception ex) when (StorageObjectNotFound.IsMissing(ex)) { RuntimeCounters.RecordMissingStorageObject(); return ApiErrors.NotFound(); }
    }

    public static async Task<IResult> ServeSegmentAsync(Guid id, string token, string rendition, string segment, MediaDb db, IObjectStorage storage, IConfiguration config, HttpContext http, CancellationToken ct)
    {
        if (Check(token, id, config, out var expires) is { } denied) return denied;
        if (!System.Text.RegularExpressions.Regex.IsMatch(rendition, "^[a-zA-Z0-9_-]{1,32}$") || !System.Text.RegularExpressions.Regex.IsMatch(segment, "^(index\\.m3u8|segment-[0-9]{5}\\.ts)$")) return ApiErrors.NotFound();
        var asset = await db.MediaAssets.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (asset is null || !Allowed(asset)) return ApiErrors.NotFound();
        if (!await db.MediaVariants.AnyAsync(x => x.MediaAssetId == id && x.Name == "hls-" + rendition, ct) || !asset.StorageProvider.Equals(storage.ProviderName, StringComparison.OrdinalIgnoreCase)) return ApiErrors.NotFound();
        Headers(http.Response, expires);
        var contentType = segment.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ? "application/vnd.apple.mpegurl" : "video/mp2t";
        if (HttpMethods.IsHead(http.Request.Method)) { http.Response.ContentType = contentType; return Results.Empty; }
        try { return Results.File(await storage.OpenReadAsync($"hls/{id:N}/{rendition}/{segment}", ct), contentType); }
        catch (Exception ex) when (StorageObjectNotFound.IsMissing(ex)) { RuntimeCounters.RecordMissingStorageObject(); return ApiErrors.NotFound(); }
    }

    public static string FilterMaster(string text, int max)
    {
        var lines = text.Split('\n');
        var filtered = new List<string>();
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].StartsWith("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
            {
                var match = System.Text.RegularExpressions.Regex.Match(lines[i], "RESOLUTION=(\\d+)x(\\d+)");
                if (match.Success && Math.Min(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture)) > max) { i++; continue; }
            }
            filtered.Add(lines[i]);
        }
        return string.Join('\n', filtered);
    }
}
