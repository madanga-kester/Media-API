using Media.Application;
using Xunit;

public sealed class SecurityTests
{
    [Fact]
    public async Task Default_authorization_denies_uploads_and_access()
    {
        var auth = new DenyAuthorization();
        Assert.False(await auth.CanUploadAsync("owner", "tenant", default));
        Assert.False(await auth.CanAccessAsync(new Media.Domain.MediaAsset { OwnerId = "owner", TenantId = "tenant" }, "owner", "tenant", default));
    }

    [Fact]
    public async Task Missing_scanner_rejects_content()
    {
        var result = await new RejectingMalwareScanner().ScanAsync(new MemoryStream([1, 2, 3]), default);
        Assert.False(result.Clean);
    }
}
