using Microsoft.AspNetCore.Http;

namespace Media.Infrastructure;

public static class ErrorBodies
{
    private static readonly Dictionary<string, string> Messages = new()
    {
        ["invalid_idempotency_key"] = "The Idempotency-Key header is not valid.",
        ["idempotency_key_reused"] = "The Idempotency-Key was already used with a different request.",
        ["idempotency_request_in_progress"] = "A request with this Idempotency-Key is still in progress.",
        ["request_too_large"] = "The request body is too large."
    };

    public static Task WriteAsync(HttpContext http, string code)
    {
        var correlation = http.Response.Headers["X-Correlation-Id"].FirstOrDefault() ?? http.TraceIdentifier;
        return http.Response.WriteAsJsonAsync(new { error = code, message = Messages.TryGetValue(code, out var text) ? text : code, correlationId = correlation });
    }
}
