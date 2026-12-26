using Microsoft.AspNetCore.Cors.Infrastructure;

namespace Media.Api;

public static class CorsPolicies
{
    public static readonly string[] ExposedHeaders = ["Retry-After", "ETag", "Content-Range", "Accept-Ranges", "Location", "X-Correlation-Id", "Upload-Offset"];

    public static void Apply(CorsPolicyBuilder policy, string[] origins)
    {
        policy.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod().WithExposedHeaders(ExposedHeaders);
    }
}