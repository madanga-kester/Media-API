using Xunit;

public sealed class MinioFactAttribute : FactAttribute
{
    public MinioFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MINIO_TEST_ENDPOINT"))) Skip = "MINIO_TEST_ENDPOINT is not set; real-MinIO integration test skipped.";
    }
}
