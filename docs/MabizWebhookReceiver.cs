using System.Security.Cryptography;
using System.Text;
using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

public static class MabizWebhookReceiver
{
    private static readonly ConcurrentDictionary<string, DateTimeOffset> SeenEvents = new(StringComparer.Ordinal);

    public static void MapMabizWebhook(IEndpointRouteBuilder endpoints, string secret)
    {
        endpoints.MapPost("/webhooks/mabiz-media", async context =>
        {
            await using var buffer = new MemoryStream();
            await context.Request.Body.CopyToAsync(buffer, context.RequestAborted);
            var body = buffer.ToArray();
            var supplied = context.Request.Headers["X-Mabiz-Signature"].ToString();
            var expected = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body)).ToLowerInvariant();
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(supplied))) { context.Response.StatusCode = 401; return; }
            if (long.TryParse(context.Request.Headers["X-Mabiz-Timestamp"].ToString(), out var timestamp) && Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - timestamp) > 300) { context.Response.StatusCode = 401; return; }
            string? eventId = context.Request.Headers["X-Mabiz-Event-Id"].ToString();
            try { using var json = JsonDocument.Parse(body); if (json.RootElement.TryGetProperty("eventId", out var property)) eventId ??= property.GetString(); } catch (JsonException) { context.Response.StatusCode = 400; return; }
            if (!string.IsNullOrWhiteSpace(eventId) && !SeenEvents.TryAdd(eventId, DateTimeOffset.UtcNow)) { context.Response.StatusCode = 204; return; }
            context.Response.StatusCode = 204;
        });
    }
}
