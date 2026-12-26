using System.Collections.Concurrent;
using Media.Infrastructure;
using System.Diagnostics;
using System.Text.RegularExpressions;

public sealed class OperationalMetrics
{
    readonly ConcurrentDictionary<(string Route, int Status), (long Count, double Milliseconds)> requests = new();
    long quotaRejections;
    long rateLimitRejections;
    public void Record(string route, int status, double elapsed)
    {
        requests.AddOrUpdate((route, status), (1, elapsed), (_, old) => (old.Count + 1, old.Milliseconds + elapsed));
        if (status == 413) Interlocked.Increment(ref quotaRejections);
        if (status == 429) Interlocked.Increment(ref rateLimitRejections);
    }
    public string Render()
    {
        var rows = new List<string> { "# HELP mabiz_http_requests_total Completed API requests.", "# TYPE mabiz_http_requests_total counter" };
        foreach (var item in requests.OrderBy(x => x.Key.Route, StringComparer.Ordinal).ThenBy(x => x.Key.Status)) rows.Add($"mabiz_http_requests_total{{route=\"{Escape(item.Key.Route)}\",status=\"{item.Key.Status}\"}} {item.Value.Count}");
        rows.Add("# TYPE mabiz_http_request_duration_milliseconds_sum counter");
        foreach (var item in requests.OrderBy(x => x.Key.Route, StringComparer.Ordinal).ThenBy(x => x.Key.Status)) rows.Add($"mabiz_http_request_duration_milliseconds_sum{{route=\"{Escape(item.Key.Route)}\",status=\"{item.Key.Status}\"}} {item.Value.Milliseconds:F3}");
        rows.Add($"mabiz_quota_rejections_total {Interlocked.Read(ref quotaRejections)}");
        rows.Add($"mabiz_rate_limit_rejections_total {Interlocked.Read(ref rateLimitRejections)}");
        return string.Join('\n', rows) + "\n";
    }
    static string Escape(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
}

public sealed class OperationalMiddleware(RequestDelegate next, ILogger<OperationalMiddleware> logger, OperationalMetrics metrics)
{
    static readonly Regex CorrelationPattern = new("^[A-Za-z0-9._-]{1,128}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    public async Task InvokeAsync(HttpContext context)
    {
        var incoming = context.Request.Headers["X-Correlation-Id"].FirstOrDefault();
        var correlation = !string.IsNullOrWhiteSpace(incoming) && CorrelationPattern.IsMatch(incoming) ? incoming : Guid.NewGuid().ToString("N");
        context.TraceIdentifier = correlation;
        context.Response.OnStarting(() =>
        {
            context.Response.Headers["X-Correlation-Id"] = correlation;
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            if (!context.Request.Path.StartsWithSegments("/swagger") && context.Response.ContentType?.Contains("html", StringComparison.OrdinalIgnoreCase) == true) context.Response.Headers["Content-Security-Policy"] = "default-src 'none'; frame-ancestors 'none'; base-uri 'none'";
            return Task.CompletedTask;
        });
        var maxBody = BodyLimit(context.Request.Path);
        if (context.Request.ContentLength is long length && length > maxBody)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            await ErrorBodies.WriteAsync(context, "request_too_large");
            metrics.Record(Route(context), context.Response.StatusCode, 0);
            return;
        }
        var timer = Stopwatch.StartNew();
        using var logScope = logger.BeginScope(new Dictionary<string, object?> { ["CorrelationId"] = correlation });
        try { await next(context); }
        finally
        {
            timer.Stop();
            var route = Route(context);
            metrics.Record(route, context.Response.StatusCode, timer.Elapsed.TotalMilliseconds);
            logger.LogInformation("http_request_completed correlation_id={CorrelationId} method={Method} route={Route} status={StatusCode} elapsed_ms={ElapsedMilliseconds}", correlation, context.Request.Method, route, context.Response.StatusCode, Math.Round(timer.Elapsed.TotalMilliseconds, 2));
        }
    }
    static long BodyLimit(PathString path)
    {
        if (path.Value?.EndsWith("/cover", StringComparison.OrdinalIgnoreCase) == true) return 20L * 1024 * 1024;
        if (path.Value == "/api/v1/media/lookup" || path.Value == "/api/v1/media/bulk-delete") return 1L * 1024 * 1024;
        if (path.Value?.StartsWith("/api/v1/media/uploads/", StringComparison.OrdinalIgnoreCase) == true) return 64L * 1024 * 1024;
        if (path.Value == "/api/v1/media/uploads" || path.Value == "/api/v1/media/uploads/presigned") return 1L * 1024 * 1024;
        return 2L * 1024 * 1024;
    }
    static string Route(HttpContext context) => context.GetEndpoint() is RouteEndpoint endpoint ? endpoint.RoutePattern.RawText ?? "unmatched" : context.Request.Path.Value ?? "unmatched";
}
