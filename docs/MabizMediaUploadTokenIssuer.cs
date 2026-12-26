using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.IdentityModel.Tokens;

namespace Mabiz.Api.MediaIntegration;

public static class MabizMediaUploadTokenIssuer
{
    public static readonly string[] AllScopes = ["read", "upload", "manage", "export", "erase", "moderate", "quota", "edit"];

    public static readonly string[] AllowedTypes =
    [
        "image/jpeg", "image/png", "image/webp", "image/gif", "image/avif",
        "video/mp4", "video/quicktime", "video/webm",
        "audio/mpeg", "audio/mp4", "audio/aac", "audio/ogg", "audio/opus", "audio/wav", "audio/webm",
        "application/pdf"
    ];

    public static string Create(string userId, string tenantId, string signingKey, string issuer, string audience, long maxBytes, IEnumerable<string> mediaTypes, IEnumerable<string> scopes, TimeSpan? lifetime = null, int? pendingHours = null, string? viewerCountry = null, int? viewerAge = null)
    {
        if (signingKey.Length < 32) throw new ArgumentException("The media signing key must contain at least 32 characters.", nameof(signingKey));
        if (string.IsNullOrWhiteSpace(tenantId) || tenantId.Length > 128 || tenantId.Any(c => c < 0x20 || c > 0x7e || char.IsWhiteSpace(c))) throw new ArgumentException("The tenant id is invalid.", nameof(tenantId));
        var now = DateTime.UtcNow;
        var actualLifetime = lifetime ?? TimeSpan.FromMinutes(10);
        if (actualLifetime <= TimeSpan.Zero || actualLifetime > TimeSpan.FromMinutes(15)) throw new ArgumentException("The upload token lifetime must be between 1 second and 15 minutes.", nameof(lifetime));
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, userId), new("biz", tenantId),
            new("maxBytes", maxBytes.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
            new(JwtRegisteredClaimNames.Iat, new DateTimeOffset(now).ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64)
        };
        claims.AddRange(scopes.Select(x => new Claim("scope", x)));
        claims.AddRange(mediaTypes.Select(x => new Claim("types", x)));
        if (pendingHours is not null) claims.Add(new Claim("pendingHours", pendingHours.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        if (!string.IsNullOrWhiteSpace(viewerCountry)) claims.Add(new Claim("viewerCountry", viewerCountry));
        if (viewerAge is not null) claims.Add(new Claim("viewerAge", viewerAge.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var credentials = new SigningCredentials(new SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes(signingKey)), SecurityAlgorithms.HmacSha256);
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(issuer, audience, claims, now, now.Add(actualLifetime), credentials));
    }

    public static string CreateServiceToken(string tenantId, IEnumerable<string> scopes, string signingKey, string issuer, string audience, TimeSpan? lifetime = null) => Create("service", tenantId, signingKey, issuer, audience, long.MaxValue, AllowedTypes, scopes, lifetime ?? TimeSpan.FromSeconds(60));
}
