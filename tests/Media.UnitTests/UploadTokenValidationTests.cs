using Mabiz.Api.MediaIntegration;
using Media.Infrastructure;
using Xunit;

public sealed class UploadTokenValidationTests
{
    [Fact]
    public void Documented_helper_token_validates_directly()
    {
        const string key = "integration-test-signing-key-at-least-32-chars";
        var token = MabizMediaUploadTokenIssuer.Create("owner-a", "business-a", key, "integration-issuer", "integration-audience", 1000, ["image/png"], ["read", "upload"]);
        var options = new UploadAuthOptions { UploadTokenSigningKey = key, Issuer = "integration-issuer", Audience = "integration-audience" };
        var valid = UploadTokenIdentity.ValidateTokenForTests(token, key, options, out var subject, out var business, out var scopes);
        Assert.True(valid);
        Assert.Equal("owner-a", subject);
        Assert.Equal("business-a", business);
        Assert.Contains("read", scopes);
        Assert.Contains("upload", scopes);
    }
}
