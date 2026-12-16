using Media.Domain;
using Media.Infrastructure;
using Xunit;

namespace Media.UnitTests;

public sealed class StorageIdentityTests
{
    [Fact]
    public void Matching_provider_bucket_and_endpoint_hash_is_healthy()
    {
        var records = new[]
        {
            Row("api-1", "api", "s3", "mabiz-media", "host-a"),
            Row("worker-1", "worker", "s3", "mabiz-media", "host-a")
        };
        Assert.False(StorageIdentityRules.HasMismatch(records));
    }

    [Theory]
    [InlineData("local", "mabiz-media", "host-a")]
    [InlineData("s3", "other-bucket", "host-a")]
    public void Different_provider_or_bucket_is_mismatched(string provider, string bucket, string hash)
    {
        var records = new[]
        {
            Row("api-1", "api", "s3", "mabiz-media", "host-a"),
            Row("worker-1", "worker", provider, bucket, hash)
        };
        Assert.True(StorageIdentityRules.HasMismatch(records));
    }

    [Fact]
    public void Endpoint_host_is_hashed_and_credentials_are_not_in_identity()
    {
        var identity = StorageIdentityRules.FromOptions(new StorageOptions
        {
            Endpoint = "https://objects.example.test:9443",
            Bucket = "mabiz-media",
            AccessKey = "private-access-key",
            SecretKey = "private-secret-key",
            UseSsl = true
        }, "s3");
        Assert.Equal("s3", identity.Provider);
        Assert.Equal("mabiz-media", identity.Bucket);
        Assert.Equal(64, identity.EndpointHostHash.Length);
        Assert.DoesNotContain("private", identity.EndpointHostHash, StringComparison.Ordinal);
    }

    private static StorageIdentityRecord Row(string id, string service, string provider, string bucket, string hostHash) => new()
    {
        InstanceId = id,
        ServiceName = service,
        Provider = provider,
        Bucket = bucket,
        EndpointHostHash = hostHash,
        LastSeenAt = DateTimeOffset.UtcNow
    };
}
