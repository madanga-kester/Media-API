using System.Data;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Media.Application;
using Media.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Media.Infrastructure;

public sealed class UploadAuthOptions
{
    public string? UploadTokenSigningKey { get; set; }
    public string? PreviousUploadTokenSigningKey { get; set; }
    public string TenantIdPattern { get; set; } = "permissive-ascii";
    public string ServiceSubjects { get; set; } = "service";
    public string? Issuer { get; set; }
    public string? Audience { get; set; }
    public int MaxSessionsPerToken { get; set; } = 1;
    public int ClockSkewSeconds { get; set; } = 30;
}

public sealed class PostgresUploadTokenReplayStore(MediaDb db)
{
    public async Task<bool> TryConsumeAsync(string jti, DateTimeOffset expiresAt, int maxSessions, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(jti) || maxSessions < 1 || expiresAt <= DateTimeOffset.UtcNow) return false;
        var connection = db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open) await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO \"UploadTokenUses\" (\"Jti\", \"Count\", \"ExpiresAt\") VALUES (@jti, 1, @expires) ON CONFLICT (\"Jti\") DO UPDATE SET \"Count\" = \"UploadTokenUses\".\"Count\" + 1 WHERE \"UploadTokenUses\".\"Count\" < @max AND \"UploadTokenUses\".\"ExpiresAt\" > @now RETURNING \"Count\";";
        Add(command, "jti", jti);
        Add(command, "expires", expiresAt.UtcDateTime);
        Add(command, "max", maxSessions);
        Add(command, "now", DateTime.UtcNow);
        var result = await command.ExecuteScalarAsync(ct);
        return result is not null;
    }

    public Task RemoveExpiredAsync(CancellationToken ct) => db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM \"UploadTokenUses\" WHERE \"ExpiresAt\" <= {DateTimeOffset.UtcNow}", ct);

    private static void Add(System.Data.Common.DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}

public sealed class UploadTokenIdentity : IRequestIdentity, IUploadTokenContext
{
    private readonly UploadAuthOptions options;
    private readonly PostgresUploadTokenReplayStore replay;
    private readonly ILogger<UploadTokenIdentity> logger;
    public string? OwnerId { get; }
    public string? TenantId { get; }
    public IReadOnlySet<string> Scopes { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlySet<string> AllowedTypes { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public long MaxBytes { get; }
    public string? TokenId { get; }
    public DateTimeOffset? ExpiresAt { get; }
    public string? ViewerCountry { get; }
    public int? ViewerAge { get; }
    public string? TrustedViewerCountry { get; }
    public string RestrictionOnMissingClaims { get; }
    public int? PendingHours { get; }
    public bool IsConfigured { get; }

    public UploadTokenIdentity(IHttpContextAccessor accessor, IOptions<UploadAuthOptions> configured, PostgresUploadTokenReplayStore replay, ILogger<UploadTokenIdentity> logger)
    {
        options = configured.Value;
        this.replay = replay;
        this.logger = logger;
        var configuration = accessor.HttpContext?.RequestServices.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
        RestrictionOnMissingClaims = configuration?["Restrictions:OnMissingClaims"] ?? "Deny";
        var trustedHeader = configuration?["Restrictions:PublicCountryHeader"];
        TrustedViewerCountry = !string.IsNullOrWhiteSpace(trustedHeader) ? accessor.HttpContext?.Request.Headers[trustedHeader].FirstOrDefault()?.Trim().ToUpperInvariant() : null;
        var key = options.UploadTokenSigningKey;
        var token = accessor.HttpContext?.Request.Headers.Authorization.ToString();
        if (string.IsNullOrWhiteSpace(key) || key.Length < 32 || token is null || !token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) { logger.LogWarning("upload_token_identity_unconfigured key_length={KeyLength} bearer_header={HasBearerHeader}", key?.Length ?? 0, token?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true); return; }
        var tokenValue = token[7..].Trim();
        var valid = TryValidate(tokenValue, key, options, logger, out var claims);
        if (!valid && !string.IsNullOrWhiteSpace(options.PreviousUploadTokenSigningKey) && options.PreviousUploadTokenSigningKey.Length >= 32) valid = TryValidate(tokenValue, options.PreviousUploadTokenSigningKey, options, logger, out claims);
        if (!valid) { logger.LogWarning("upload_token_identity_rejected"); return; }
        logger.LogInformation("upload_token_identity_accepted");
        OwnerId = claims.Subject;
        TenantId = claims.Business;
        Scopes = claims.Scopes;
        AllowedTypes = claims.Types;
        MaxBytes = claims.MaxBytes;
        TokenId = claims.Jti;
        ExpiresAt = claims.ExpiresAt;
        ViewerCountry = claims.ViewerCountry;
        ViewerAge = claims.ViewerAge;
        PendingHours = claims.PendingHours;
       
  
       
        IsConfigured = true;
    }

    public Task<bool> TryConsumeUploadSessionAsync(CancellationToken ct) => IsConfigured && TokenId is not null && ExpiresAt is not null ? replay.TryConsumeAsync(TokenId, ExpiresAt.Value, Math.Max(1, options.MaxSessionsPerToken), ct) : Task.FromResult(false);

    public static bool ValidateTokenForTests(string token, string key, UploadAuthOptions options, out string? subject, out string? business, out IReadOnlySet<string> scopes)
    {
        var valid = TryValidate(token, key, options, Microsoft.Extensions.Logging.Abstractions.NullLogger<UploadTokenIdentity>.Instance, out var claims);
        subject = valid ? claims.Subject : null;
        business = valid ? claims.Business : null;
        scopes = valid ? claims.Scopes : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return valid;
    }

    public static bool ValidateTokenForTests(string token, UploadAuthOptions options, string? previousKey, out string? subject, out string? business, out IReadOnlySet<string> scopes)
    {
        var current = options.UploadTokenSigningKey;
        TokenClaims claims = default!;
        var valid = !string.IsNullOrWhiteSpace(current) && TryValidate(token, current, options, Microsoft.Extensions.Logging.Abstractions.NullLogger<UploadTokenIdentity>.Instance, out claims);
        if (!valid && !string.IsNullOrWhiteSpace(previousKey)) valid = TryValidate(token, previousKey, options, Microsoft.Extensions.Logging.Abstractions.NullLogger<UploadTokenIdentity>.Instance, out claims);
        subject = valid ? claims.Subject : null;
        business = valid ? claims.Business : null;
        scopes = valid ? claims.Scopes : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return valid;
    }

    private static bool TryValidate(string token, string key, UploadAuthOptions options, ILogger logger, out TokenClaims claims)
    {
        claims = default!;
        try
        {
            var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
            var validation = new TokenValidationParameters
            {
                RequireSignedTokens = true,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)),
                ValidateIssuer = true,
                ValidIssuer = options.Issuer,
                ValidateAudience = true,
                ValidAudience = options.Audience,
                ValidateLifetime = true,
                RequireExpirationTime = true,
                ClockSkew = TimeSpan.FromSeconds(Math.Abs(options.ClockSkewSeconds)),
                ValidAlgorithms = [SecurityAlgorithms.HmacSha256]
            };
            var principal = handler.ValidateToken(token, validation, out _);
            var jwt = handler.ReadJwtToken(token);
            if (jwt.Header.Alg != SecurityAlgorithms.HmacSha256) { logger.LogWarning("upload_token_rejected reason=algorithm"); return false; }
            var sub = jwt.Claims.FirstOrDefault(x => x.Type == JwtRegisteredClaimNames.Sub)?.Value;
            var biz = FirstClaim(jwt, "biz", "tenant", "businessId", "business_id");
            var jti = jwt.Claims.FirstOrDefault(x => x.Type == JwtRegisteredClaimNames.Jti)?.Value;
            var issuer = jwt.Issuer;
            var audience = jwt.Audiences.FirstOrDefault();
            if (sub is null) { logger.LogWarning("upload_token_rejected reason=missing_claim claim=sub"); return false; }
            if (biz is null) { logger.LogWarning("upload_token_rejected reason=missing_claim claim=biz"); return false; }
            if (jti is null) { logger.LogWarning("upload_token_rejected reason=missing_claim claim=jti"); return false; }
            if (issuer != options.Issuer) { logger.LogWarning("upload_token_rejected reason=issuer"); return false; }
            if (audience != options.Audience) { logger.LogWarning("upload_token_rejected reason=audience"); return false; }
            if (!long.TryParse(jwt.Claims.FirstOrDefault(x => x.Type == JwtRegisteredClaimNames.Iat)?.Value, out var issued)) { logger.LogWarning("upload_token_rejected reason=missing_claim claim=iat"); return false; }
            if (!long.TryParse(jwt.Claims.FirstOrDefault(x => x.Type == JwtRegisteredClaimNames.Exp)?.Value, out var expires)) { logger.LogWarning("upload_token_rejected reason=missing_claim claim=exp"); return false; }
            if (expires - issued > 900) { logger.LogWarning("upload_token_rejected reason=lifetime"); return false; }
            if (!long.TryParse(jwt.Claims.FirstOrDefault(x => x.Type == "maxBytes")?.Value, out var maxBytes) || maxBytes < 1) { logger.LogWarning("upload_token_rejected reason=maxBytes"); return false; }
            var scopes = NormalizeScopes(Values(jwt, "scope"));
            var types = Values(jwt, "types");
            if (scopes.Count == 0) { logger.LogWarning("upload_token_rejected reason=scope_empty"); return false; }
            if (types.Count == 0) { logger.LogWarning("upload_token_rejected reason=types_empty"); return false; }
            var country = jwt.Claims.FirstOrDefault(x => x.Type == "viewerCountry")?.Value?.Trim().ToUpperInvariant();
            if (country is not null && (country.Length != 2 || country.Any(ch => ch is < 'A' or > 'Z'))) country = null;
            int? age = int.TryParse(jwt.Claims.FirstOrDefault(x => x.Type == "viewerAge")?.Value, out var parsedAge) && parsedAge >= 0 && parsedAge <= 130 ? parsedAge : null;
            var pendingHours = int.TryParse(jwt.Claims.FirstOrDefault(x => x.Type == "pendingHours")?.Value, out var ph) && ph >= 0 ? ph : (int?)null;
            if (!SubjectIsValid(sub, options)) { logger.LogWarning("upload_token_rejected reason=subject"); return false; }
            if (!TenantIsValid(biz, options)) { logger.LogWarning("upload_token_rejected reason=tenant"); return false; }
            claims = new TokenClaims(sub, biz, jti, DateTimeOffset.FromUnixTimeSeconds(expires), scopes, types, maxBytes, country, age, pendingHours);
            return true;
        }
        catch (SecurityTokenException ex) { logger.LogWarning("upload_token_rejected reason=security_token_exception type={ExceptionType}", ex.GetType().Name); return false; }
        catch (ArgumentException ex) { logger.LogWarning("upload_token_rejected reason=argument_exception type={ExceptionType}", ex.GetType().Name); return false; }
    }

    private static string? Value(ClaimsPrincipal principal, JwtSecurityToken jwt, string type) => principal.FindFirst(type)?.Value ?? jwt.Claims.FirstOrDefault(x => x.Type == type)?.Value;
    private static HashSet<string> Values(JwtSecurityToken jwt, string type)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var claim in jwt.Claims.Where(x => x.Type == type))
        {
            if (claim.Value.StartsWith("[", StringComparison.Ordinal))
            {
                try { foreach (var item in System.Text.Json.JsonSerializer.Deserialize<string[]>(claim.Value) ?? []) result.Add(item); } catch (System.Text.Json.JsonException) { }
            }
            else result.Add(claim.Value);
        }
        return result;
    }

    private static string? FirstClaim(JwtSecurityToken jwt, params string[] names)
    {
        foreach (var name in names)
        {
            var value = jwt.Claims.FirstOrDefault(x => x.Type.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value;
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }
        return null;
    }

    private static HashSet<string> NormalizeScopes(HashSet<string> values)
    {
        var normalized = new HashSet<string>(values, StringComparer.OrdinalIgnoreCase);
        foreach (var value in values.ToArray())
        {
            var shortName = value.StartsWith("media:", StringComparison.OrdinalIgnoreCase) ? value[6..] : value;
            if (shortName.Equals("read", StringComparison.OrdinalIgnoreCase)) normalized.Add("read");
            if (shortName.Equals("upload", StringComparison.OrdinalIgnoreCase)) normalized.Add("upload");
            if (shortName.Equals("manage", StringComparison.OrdinalIgnoreCase)) normalized.Add("manage");
            if (shortName.Equals("delete", StringComparison.OrdinalIgnoreCase)) { normalized.Add("delete"); normalized.Add("manage"); }
            if (shortName.Equals("moderate", StringComparison.OrdinalIgnoreCase)) normalized.Add("moderate");
            if (shortName.Equals("edit", StringComparison.OrdinalIgnoreCase)) normalized.Add("edit");
            if (shortName.Equals("quota", StringComparison.OrdinalIgnoreCase)) normalized.Add("quota");
            if (shortName.Equals("export", StringComparison.OrdinalIgnoreCase)) normalized.Add("export");
            if (shortName.Equals("erase", StringComparison.OrdinalIgnoreCase)) normalized.Add("erase");
        }
        return normalized;
    }

    private sealed record TokenClaims(string Subject, string Business, string Jti, DateTimeOffset ExpiresAt, IReadOnlySet<string> Scopes, IReadOnlySet<string> Types, long MaxBytes, string? ViewerCountry, int? ViewerAge, int? PendingHours);
    public const string StrictPattern = "mabiz-strict";
    private static readonly System.Text.RegularExpressions.Regex StrictTenant = new("^(biz|usr)_[0-9a-f]{32}\\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex StrictUser = new("^usr_[0-9a-f]{32}\\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled);
    private static bool SubjectIsValid(string subject, UploadAuthOptions options)
    {
        if (!options.TenantIdPattern.Equals(StrictPattern, StringComparison.OrdinalIgnoreCase)) return true;
        if (options.ServiceSubjects.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Contains(subject, StringComparer.Ordinal)) return true;
        return StrictUser.IsMatch(subject);
    }
    private static bool TenantIsValid(string value, UploadAuthOptions options)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 128 || value.Any(c => c < 0x20 || c > 0x7e || char.IsWhiteSpace(c))) return false;
        if (options.TenantIdPattern.Equals(StrictPattern, StringComparison.OrdinalIgnoreCase)) return StrictTenant.IsMatch(value);
        return options.TenantIdPattern.Equals("business-user", StringComparison.OrdinalIgnoreCase)
            ? System.Text.RegularExpressions.Regex.IsMatch(value, "^[bu]:[A-Za-z0-9_-]+$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)
            : true;
    }
}

public sealed class UploadTokenAuthorization(IHttpContextAccessor accessor) : IMediaAuthorization
{
    public Task<bool> CanUploadAsync(string? ownerId, string? tenantId, CancellationToken ct)
    {
        var identity = Current;
        return Task.FromResult(identity.IsConfigured && identity.OwnerId == ownerId && identity.TenantId == tenantId && identity.Scopes.Contains("upload"));
    }
    public Task<bool> CanAccessAsync(MediaAsset asset, string? ownerId, string? tenantId, CancellationToken ct)
    {
        var identity = Current;
        var scope = identity.Scopes.Contains("read") || identity.Scopes.Contains("manage");
        return Task.FromResult(identity.IsConfigured && scope && asset.TenantId == identity.TenantId && asset.TenantId == tenantId);
    }
    private UploadTokenIdentity Current => (UploadTokenIdentity)(accessor.HttpContext?.RequestServices.GetRequiredService<IRequestIdentity>() ?? new NullRequestIdentity());
}
