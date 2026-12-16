using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Media.Infrastructure;

public sealed class DeliveryOptions
{
    public string? SigningSecret { get; set; }
    public string? PublicBaseUrl { get; set; }
}

public sealed class AttachmentOptions
{
    public List<string> EntityTypes { get; set; } = [];
    public List<string> Roles { get; set; } = [];
    public static bool IsValidName(string value) => Regex.IsMatch(value ?? "", "^[a-z][a-z0-9_-]*$", RegexOptions.CultureInvariant);
}

public static class DeliveryPolicy
{
    public static bool IsValidSecret(string? secret) => !string.IsNullOrEmpty(secret) && secret.Length >= 32;
    public static bool IsValidSignature(string? signature) => !string.IsNullOrWhiteSpace(signature) && signature.Length == 64 && signature.All(Uri.IsHexDigit);
}

public sealed class QuotaOptions
{
    public long DefaultMaxBytes { get; set; } = 5000000000;
    public long DefaultMaxFiles { get; set; } = 5000;
}
