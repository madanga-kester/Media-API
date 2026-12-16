using System.Security.Cryptography;
using Media.Application;
using Media.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Media.Infrastructure;

public sealed class IdempotencyMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, IRequestIdentity identity, MediaDb db, IConfiguration configuration)
    {
        var key = context.Request.Headers["Idempotency-Key"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(key) || !IsMutation(context.Request.Method) || !context.Request.Path.StartsWithSegments("/api/v1"))
        {
            await next(context);
            return;
        }

        key = key.Trim();
        if (key.Length > 128 || key.Any(c => c < 0x21 || c > 0x7e))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = "invalid_idempotency_key" });
            return;
        }

        var requestHash = await RequestHashAsync(context.Request);
        var tenant = identity.TenantId ?? "anonymous";
        var method = context.Request.Method;
        var path = context.Request.Path.Value ?? "/";
        var query = context.Request.QueryString.Value ?? "";
        var now = DateTimeOffset.UtcNow;
        var retention = TimeSpan.FromMinutes(Math.Clamp(configuration.GetValue<int?>("Idempotency:RetentionMinutes") ?? 60, 1, 1440));
        await db.IdempotencyRecords.Where(x => x.ExpiresAt <= now).ExecuteDeleteAsync(context.RequestAborted);

        var record = await db.IdempotencyRecords.SingleOrDefaultAsync(x => x.TenantId == tenant && x.Method == method && x.Path == path && x.Query == query && x.Key == key, context.RequestAborted);
        if (record is not null)
        {
            if (!string.Equals(record.RequestHash, requestHash, StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status409Conflict;
                await context.Response.WriteAsJsonAsync(new { error = "idempotency_key_reused" });
                return;
            }
            if (record.State == "completed" && record.ExpiresAt > now && record.StatusCode is not null && record.ResponseBody is not null)
            {
                await ReplayAsync(context, record);
                return;
            }
            if (record.State == "processing" && record.LockedUntil > now)
            {
                context.Response.StatusCode = StatusCodes.Status409Conflict;
                await context.Response.WriteAsJsonAsync(new { error = "idempotency_request_in_progress" });
                return;
            }
            db.IdempotencyRecords.Remove(record);
            await db.SaveChangesAsync(context.RequestAborted);
        }

        record = new IdempotencyRecord
        {
            TenantId = tenant,
            Method = method,
            Path = path,
            Query = query,
            Key = key,
            RequestHash = requestHash,
            State = "processing",
            LockedUntil = now.AddMinutes(5),
            ExpiresAt = now.Add(retention)
        };
        db.IdempotencyRecords.Add(record);
        try
        {
            await db.SaveChangesAsync(context.RequestAborted);
        }
        catch (DbUpdateException)
        {
            db.Entry(record).State = EntityState.Detached;
            var winner = await db.IdempotencyRecords.SingleAsync(x => x.TenantId == tenant && x.Method == method && x.Path == path && x.Query == query && x.Key == key, context.RequestAborted);
            if (!string.Equals(winner.RequestHash, requestHash, StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status409Conflict;
                await context.Response.WriteAsJsonAsync(new { error = "idempotency_key_reused" });
                return;
            }
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            await context.Response.WriteAsJsonAsync(new { error = "idempotency_request_in_progress" });
            return;
        }

        var originalBody = context.Response.Body;
        await using var capture = new MemoryStream();
        context.Response.Body = capture;
        try
        {
            await next(context);
            var body = capture.ToArray();
            if (context.Response.StatusCode is >= 200 and < 300)
            {
                record.State = "completed";
                record.StatusCode = context.Response.StatusCode;
                record.ContentType = context.Response.ContentType;
                record.ResponseBody = body;
                record.LockedUntil = now;
                await db.SaveChangesAsync(context.RequestAborted);
            }
            else
            {
                db.IdempotencyRecords.Remove(record);
                await db.SaveChangesAsync(context.RequestAborted);
            }
            context.Response.ContentLength = body.Length;
            await originalBody.WriteAsync(body, context.RequestAborted);
        }
        catch
        {
            db.IdempotencyRecords.Remove(record);
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        finally
        {
            context.Response.Body = originalBody;
        }
    }

    private static bool IsMutation(string method) => method is "POST" or "PUT" or "PATCH" or "DELETE";

    private static async Task<string> RequestHashAsync(HttpRequest request)
    {
        request.EnableBuffering();
        request.Body.Position = 0;
        var hash = await SHA256.HashDataAsync(request.Body, request.HttpContext.RequestAborted);
        request.Body.Position = 0;
        return Convert.ToHexString(hash);
    }

    private static async Task ReplayAsync(HttpContext context, IdempotencyRecord record)
    {
        context.Response.StatusCode = record.StatusCode!.Value;
        if (!string.IsNullOrWhiteSpace(record.ContentType)) context.Response.ContentType = record.ContentType;
        context.Response.ContentLength = record.ResponseBody!.Length;
        context.Response.Headers["Idempotency-Replayed"] = "true";
        await context.Response.Body.WriteAsync(record.ResponseBody, context.RequestAborted);
    }
}
