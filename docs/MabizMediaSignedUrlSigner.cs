using System.Security.Cryptography;
using System.Text;

namespace Mabiz.Api.Media;

public sealed class MabizMediaSignedUrlSigner
{
    private readonly string _current;
    private readonly string? _previous;

    public MabizMediaSignedUrlSigner(string currentSecret, string? previousSecret = null)
    {
        if (string.IsNullOrWhiteSpace(currentSecret)) throw new ArgumentException("A current signing secret is required.", nameof(currentSecret));
        _current = currentSecret;
        _previous = string.IsNullOrWhiteSpace(previousSecret) ? null : previousSecret;
    }

    public string Sign(string path, long expiresUnixSeconds)
    {
        var value = $"{path}|{expiresUnixSeconds}";
        return Compute(value, _current);
    }

    public bool Verify(string path, long expiresUnixSeconds, string signature, DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(signature) || expiresUnixSeconds < (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds()) return false;
        var value = $"{path}|{expiresUnixSeconds}";
        var valid = FixedTimeEquals(signature, Compute(value, _current));
        return valid || (_previous is not null && FixedTimeEquals(signature, Compute(value, _previous)));
    }

    private static string Compute(string value, string secret) => Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static bool FixedTimeEquals(string left, string right)
    {
        try { return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(left), Convert.FromHexString(right)); }
        catch (FormatException) { return false; }
    }
}
