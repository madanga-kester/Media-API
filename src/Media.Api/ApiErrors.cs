using System.Text.Json.Serialization;
using Media.Application;

namespace Media.Api;

public sealed record ApiErrorBody(
    string Error,
    string Message,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CorrelationId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? RequiredScopes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Field = null);

public sealed class ApiErrorResult(int status, string code, string? message = null, IReadOnlyList<string>? scopes = null, string? field = null) : IResult
{
    public Task ExecuteAsync(HttpContext http)
    {
        http.Response.StatusCode = status;
        var correlation = http.Response.Headers["X-Correlation-Id"].FirstOrDefault() ?? http.TraceIdentifier;
        return http.Response.WriteAsJsonAsync(new ApiErrorBody(code, message ?? ApiErrors.MessageFor(code), correlation, scopes, field));
    }
}

public static class ApiErrors
{
    private static readonly Dictionary<string, string> Messages = new()
    {
        ["unauthenticated"] = "A valid access token is required.",
        ["insufficient_scope"] = "The access token does not have the scope required for this operation.",
        ["not_found"] = "The requested resource was not found.",
        ["media_unavailable"] = "The media is not available.",
        ["invalid_signature"] = "The link signature is not valid.",
        ["link_expired"] = "The link has expired.",
        ["referer_not_allowed"] = "Requests from this origin are not allowed.",
        ["quota_exceeded"] = "The storage quota would be exceeded.",
        ["signing_unavailable"] = "Signed links are not available on this server.",
        ["rate_limit_exceeded"] = "Too many requests. Retry after the time given in the Retry-After header.",
        ["internal_error"] = "An unexpected error occurred.",
        ["request_too_large"] = "The request body is too large.",
        ["method_not_allowed"] = "The HTTP method is not allowed for this resource.",
        ["unsupported_media_type"] = "The request content type is not supported.",
        ["invalid_request"] = "The request is not valid.",
        ["conflict"] = "The request conflicts with the current state of the resource.",
        ["upload_token_session_limit"] = "This access token has already started the maximum number of uploads. Request a new token."
    };

    public static string MessageFor(string code) => Messages.TryGetValue(code, out var message) ? message : char.ToUpperInvariant(code[0]) + code[1..].Replace('_', ' ') + ".";

    public static IResult Error(int status, string code, string? field = null) => new ApiErrorResult(status, code, null, null, field);
    public static IResult BadRequest(string code, string? field = null) => Error(StatusCodes.Status400BadRequest, code, field);
    public static IResult NotFound(string code = "not_found") => Error(StatusCodes.Status404NotFound, code);
    public static IResult Conflict(string code = "conflict") => Error(StatusCodes.Status409Conflict, code);
    public static IResult Unauthenticated() => Error(StatusCodes.Status401Unauthorized, "unauthenticated");
    public static IResult InsufficientScope(params string[] scopes) => new ApiErrorResult(StatusCodes.Status403Forbidden, "insufficient_scope", null, scopes);
    public static IResult InvalidLink(long expires) => Error(StatusCodes.Status401Unauthorized, expires < DateTimeOffset.UtcNow.ToUnixTimeSeconds() ? "link_expired" : "invalid_signature");

    public static IResult ForStatus(int status) => status switch
    {
        400 => Error(400, "invalid_request"),
        401 => Unauthenticated(),
        403 => Error(403, "forbidden"),
        404 => NotFound(),
        405 => Error(405, "method_not_allowed"),
        409 => Conflict(),
        413 => Error(413, "request_too_large"),
        415 => Error(415, "unsupported_media_type"),
        429 => Error(429, "rate_limit_exceeded"),
        >= 500 => Error(status, "internal_error"),
        _ => Error(status, "request_failed")
    };

    public static IResult FromUnauthorized(UnauthorizedAccessException ex, IResult fallback) => ex.Message == "upload_token_session_limit" ? Error(StatusCodes.Status403Forbidden, "upload_token_session_limit") : fallback;

    public static IResult UploadRejected(InvalidOperationException ex) => BadRequest(UploadCode(ex.Message));

    public static string UploadCode(string message) => message switch
    {
        "Content type is not allowed by upload token." => "content_type_not_allowed",
        "Unsupported media content." => "unsupported_media_content",
        "Image content contains a trailing payload." => "image_payload_rejected",
        "Upload rejected by malware scanning." => "upload_rejected_by_scan",
        "Upload is incomplete or not ready." => "upload_not_ready",
        "Upload expired." => "upload_expired",
        "Upload exceeds declared length." => "upload_length_exceeded",
        "Uploaded object size does not match the declared length." => "upload_size_mismatch",
        "Presigned upload object is missing." => "presigned_object_missing",
        "Upload storage is inconsistent." or "Upload storage is inconsistent; restart the upload." => "upload_storage_inconsistent",
        "Multipart part list is missing or invalid." or "A part list is not valid for a single-part upload." => "invalid_part_list",
        "document_too_large" or "macro_enabled_documents_disabled" or "office_documents_disabled" => message,
        _ => "upload_failed"
    };
}

public static class ApiAuth
{
    public static IResult? Require(IRequestIdentity identity, string scope)
    {
        if (identity.TenantId is null || identity.OwnerId is null) return ApiErrors.Unauthenticated();
        return identity.Scopes.Contains(scope) ? null : ApiErrors.InsufficientScope(scope);
    }

    public static IResult? RequireAny(IRequestIdentity identity, params string[] scopes)
    {
        if (identity.TenantId is null || identity.OwnerId is null) return ApiErrors.Unauthenticated();
        return scopes.Any(identity.Scopes.Contains) ? null : ApiErrors.InsufficientScope(scopes);
    }

    public static IResult? RequireBusiness(IRequestIdentity identity, Guid businessId, Func<string?, Guid, bool> matches, params string[] anyScopes)
    {
        if (RequireAny(identity, anyScopes) is { } denied) return denied;
        return matches(identity.TenantId, businessId) ? null : ApiErrors.NotFound();
    }

    public static IResult DenyAccess(IRequestIdentity identity) => identity.TenantId is null ? ApiErrors.Unauthenticated() : ApiErrors.NotFound();
}
