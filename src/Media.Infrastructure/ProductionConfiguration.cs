using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Media.Infrastructure;

public static class ProductionConfiguration
{
    static readonly string[] KnownTenantPatterns = ["permissive-ascii", "business-user", "mabiz-strict"];
    static readonly string[] UnsafeSecrets = ["mabiz", "minioadmin", "development", "changeme", "password"];

    public static void Validate(IConfiguration configuration, string environment)
    {
        var pattern = configuration["Media:Auth:TenantIdPattern"];
        if (!string.IsNullOrWhiteSpace(pattern) && !KnownTenantPatterns.Contains(pattern, StringComparer.OrdinalIgnoreCase)) throw new InvalidOperationException("Media:Auth:TenantIdPattern must be permissive-ascii, business-user or mabiz-strict.");
        if (!string.Equals(environment, "Production", StringComparison.OrdinalIgnoreCase)) return;
        var errors = new List<string>();
        if (!string.Equals(pattern, UploadTokenIdentity.StrictPattern, StringComparison.OrdinalIgnoreCase)) errors.Add("Media:Auth:TenantIdPattern must be mabiz-strict in Production.");
        if (string.Equals(configuration["Cdn:Purge:Provider"], "Cloudflare", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(configuration["Cdn:Purge:Cloudflare:ZoneId"])) errors.Add("Cdn:Purge:Cloudflare:ZoneId is required.");
            RequireSecret(configuration["Cdn:Purge:Cloudflare:ApiToken"], "Cdn:Purge:Cloudflare:ApiToken", errors, 20);
            if (!Uri.TryCreate(configuration["Delivery:PublicBaseUrl"], UriKind.Absolute, out var publicBase) || publicBase.Scheme != Uri.UriSchemeHttps) errors.Add("Delivery:PublicBaseUrl must be an absolute https URL when CDN purge is enabled.");
        }
        var connection = configuration.GetConnectionString("MediaDb");
        if (string.IsNullOrWhiteSpace(connection)) errors.Add("ConnectionStrings:MediaDb is required.");
        else
        {
            try
            {
                var parsed = new NpgsqlConnectionStringBuilder(connection);
                if (string.IsNullOrWhiteSpace(parsed.Host) || string.IsNullOrWhiteSpace(parsed.Database) || string.IsNullOrWhiteSpace(parsed.Username) || string.IsNullOrWhiteSpace(parsed.Password) || UnsafeSecrets.Contains(parsed.Password, StringComparer.OrdinalIgnoreCase)) errors.Add("ConnectionStrings:MediaDb must use explicit production credentials.");
            }
            catch (ArgumentException) { errors.Add("ConnectionStrings:MediaDb is invalid."); }
        }
        RequireSecret(configuration["Media:Auth:UploadTokenSigningKey"], "Media:Auth:UploadTokenSigningKey", errors);
        if (string.IsNullOrWhiteSpace(configuration["Media:Auth:Issuer"])) errors.Add("Media:Auth:Issuer is required.");
        if (string.IsNullOrWhiteSpace(configuration["Media:Auth:Audience"])) errors.Add("Media:Auth:Audience is required.");
        RequireSecret(configuration["Delivery:SigningSecret"], "Delivery:SigningSecret", errors);
        RequireSecret(configuration["Metrics:AccessKey"], "Metrics:AccessKey", errors);
        if (!string.IsNullOrWhiteSpace(configuration["Lifecycle:WebhookUrl"])) RequireSecret(configuration["Lifecycle:WebhookSecret"], "Lifecycle:WebhookSecret", errors);
        if (string.Equals(configuration["Storage:Provider"], "s3", StringComparison.OrdinalIgnoreCase))
        {
            RequireSecret(configuration["Storage:AccessKey"], "Storage:AccessKey", errors, 16);
            RequireSecret(configuration["Storage:SecretKey"], "Storage:SecretKey", errors, 20);
            if (string.IsNullOrWhiteSpace(configuration["Storage:Bucket"]) || string.IsNullOrWhiteSpace(configuration["Storage:Endpoint"])) errors.Add("Storage:Bucket and Storage:Endpoint are required for S3.");
        }
        if (errors.Count > 0) throw new InvalidOperationException("Production configuration is invalid: " + string.Join(" ", errors));
    }

    static void RequireSecret(string? value, string name, ICollection<string> errors, int minimum = 32)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length < minimum || UnsafeSecrets.Contains(value, StringComparer.OrdinalIgnoreCase)) errors.Add($"{name} must be supplied through environment or secret store and must not use a default value.");
    }
}
