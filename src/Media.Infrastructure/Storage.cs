using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Options;
using Minio;
using Minio.DataModel.Args;
using Media.Application;

namespace Media.Infrastructure;

public sealed class StorageOptions
{
    public string Provider { get; set; } = "local";
    public string RootPath { get; set; } = "./data";
    public string Bucket { get; set; } = "mabiz-media";
    public string Endpoint { get; set; } = "localhost:9000";
    public string AccessKey { get; set; } = "minioadmin";
    public string SecretKey { get; set; } = "minioadmin";
    public bool UseSsl { get; set; }
    public long MultipartThresholdBytes { get; set; } = 16 * 1024 * 1024;
    public long MultipartPartSizeBytes { get; set; } = 5 * 1024 * 1024;
    public int MultipartUrlExpiryMinutes { get; set; } = 15;
    public int IncompleteMultipartMaxAgeSeconds { get; set; } = 86400;
}

public sealed class LocalObjectStorage(IOptions<StorageOptions> options) : IObjectStorage, IPresignedUploadStorage, IMultipartUploadStorage
{
    private readonly string root = Path.GetFullPath(options.Value.RootPath);
    public string ProviderName => "local";
    public async Task PutAsync(string key, Stream content, string contentType, CancellationToken ct) { var path = Safe(key); Directory.CreateDirectory(Path.GetDirectoryName(path)!); var temp = path + ".tmp-" + Guid.NewGuid().ToString("N"); await using (var output = File.Create(temp)) await content.CopyToAsync(output, ct); File.Move(temp, path, true); }
    public Task<Stream> OpenReadAsync(string key, CancellationToken ct) => Task.FromResult<Stream>(File.OpenRead(Safe(key)));
    public Task DeleteAsync(string key, CancellationToken ct) { var path = Safe(key); if (File.Exists(path)) File.Delete(path); return Task.CompletedTask; }
    public async Task DeletePrefixAsync(string prefix, CancellationToken ct) { foreach (var key in await ListKeysAsync(ct)) if (key.StartsWith(prefix, StringComparison.Ordinal)) await DeleteAsync(key, ct); }
    public Task<bool> ExistsAsync(string key, CancellationToken ct) => Task.FromResult(File.Exists(Safe(key)));
    public Task<IReadOnlyList<string>> ListKeysAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(Directory.Exists(root) ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Select(x => Path.GetRelativePath(root, x).Replace(Path.DirectorySeparatorChar, '/')).Where(x => !x.Contains(".tmp-", StringComparison.Ordinal)).ToList() : []);
    public Task<string> CreatePresignedPutAsync(string key, string contentType, TimeSpan lifetime, CancellationToken ct) => throw new NotSupportedException("Presigned uploads require the S3 storage provider.");
    public Task<string> InitiateMultipartAsync(string key, string contentType, CancellationToken ct) => throw new NotSupportedException("Multipart uploads require the S3 storage provider.");
    public Task<IReadOnlyList<PresignedPartUpload>> CreatePresignedPartsAsync(string key, string uploadId, int partCount, TimeSpan lifetime, CancellationToken ct) => throw new NotSupportedException("Multipart uploads require the S3 storage provider.");
    public Task CompleteMultipartAsync(string key, string uploadId, IReadOnlyList<MultipartPart> parts, CancellationToken ct) => throw new NotSupportedException("Multipart uploads require the S3 storage provider.");
    public Task AbortMultipartAsync(string key, string uploadId, CancellationToken ct) => throw new NotSupportedException("Multipart uploads require the S3 storage provider.");
    public Task<IReadOnlyList<IncompleteMultipartUpload>> ListIncompleteMultipartUploadsAsync(CancellationToken ct) => throw new NotSupportedException("Multipart uploads require the S3 storage provider.");
    private string Safe(string key) { if (string.IsNullOrWhiteSpace(key) || key.Contains('\\', StringComparison.Ordinal) || Path.IsPathRooted(key)) throw new InvalidOperationException("Unsafe storage key."); var path = Path.GetFullPath(Path.Combine(root, key.Replace('/', Path.DirectorySeparatorChar))); if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw new InvalidOperationException("Unsafe storage key."); return path; }
}

public sealed class S3ObjectStorage : IObjectStorage, IPresignedUploadStorage, IMultipartUploadStorage
{
    private readonly IMinioClient client;
    private readonly IAmazonS3 s3;
    private readonly string bucket;
    private readonly SemaphoreSlim bucketLock = new(1, 1);
    private bool bucketReady;
    public string ProviderName => "s3";
    public S3ObjectStorage(IOptions<StorageOptions> options)
    {
        var o = options.Value; bucket = o.Bucket;
        client = new MinioClient().WithEndpoint(o.Endpoint).WithCredentials(o.AccessKey, o.SecretKey).WithSSL(o.UseSsl).Build();
        var scheme = o.UseSsl ? "https" : "http";
        var endpoint = o.Endpoint.Contains("://", StringComparison.Ordinal) ? o.Endpoint : $"{scheme}://{o.Endpoint}";
        s3 = new AmazonS3Client(o.AccessKey, o.SecretKey, new AmazonS3Config { ServiceURL = endpoint, ForcePathStyle = true, AuthenticationRegion = "us-east-1", UseHttp = !o.UseSsl });
    }
    private async Task EnsureBucketAsync(CancellationToken ct) { if (bucketReady) return; await bucketLock.WaitAsync(ct); try { if (!await client.BucketExistsAsync(new BucketExistsArgs().WithBucket(bucket), ct)) await client.MakeBucketAsync(new MakeBucketArgs().WithBucket(bucket), ct); bucketReady = true; } finally { bucketLock.Release(); } }
    public async Task PutAsync(string key, Stream content, string contentType, CancellationToken ct) { await EnsureBucketAsync(ct); await client.PutObjectAsync(new PutObjectArgs().WithBucket(bucket).WithObject(key).WithStreamData(content).WithObjectSize(content.CanSeek ? content.Length - content.Position : -1).WithContentType(contentType), ct); }
    public async Task<Stream> OpenReadAsync(string key, CancellationToken ct) { await EnsureBucketAsync(ct); var path = Path.Combine(Path.GetTempPath(), "mabiz-s3-" + Guid.NewGuid().ToString("N")); var output = File.Create(path); try { await client.GetObjectAsync(new GetObjectArgs().WithBucket(bucket).WithObject(key).WithCallbackStream(stream => stream.CopyTo(output)), ct); await output.FlushAsync(ct); output.Position = 0; return new DeleteOnDisposeStream(output, path); } catch { await output.DisposeAsync(); try { File.Delete(path); } catch { } throw; } }
    public async Task DeleteAsync(string key, CancellationToken ct) { await EnsureBucketAsync(ct); await client.RemoveObjectAsync(new RemoveObjectArgs().WithBucket(bucket).WithObject(key), ct); }
    public async Task DeletePrefixAsync(string prefix, CancellationToken ct) { await EnsureBucketAsync(ct); string? token = null; do { var page = await s3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = bucket, Prefix = prefix, ContinuationToken = token }, ct); foreach (var batch in (page.S3Objects ?? new List<S3Object>()).Select(x => x.Key).Chunk(1000)) if (batch.Length > 0) await s3.DeleteObjectsAsync(new DeleteObjectsRequest { BucketName = bucket, Objects = batch.Select(x => new KeyVersion { Key = x }).ToList(), Quiet = true }, ct); token = page.IsTruncated == true ? page.NextContinuationToken : null; } while (token is not null); }
    public async Task<bool> ExistsAsync(string key, CancellationToken ct)
    {
        await EnsureBucketAsync(ct);
        try { await s3.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = bucket, Key = key }, ct); return true; }
        catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound || ex.ErrorCode is "NoSuchKey" or "NotFound") { return false; }
    }
    public async Task<IReadOnlyList<string>> ListKeysAsync(CancellationToken ct)
    {
        await EnsureBucketAsync(ct); var keys = new List<string>(); string? token = null;
        do { var page = await s3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = bucket, ContinuationToken = token }, ct); keys.AddRange(page.S3Objects.Select(x => x.Key)); token = page.IsTruncated == true ? page.NextContinuationToken : null; } while (token is not null);
        return keys;
    }
    public async Task<string> CreatePresignedPutAsync(string key, string contentType, TimeSpan lifetime, CancellationToken ct)
    {
        await EnsureBucketAsync(ct);
        return await client.PresignedPutObjectAsync(new PresignedPutObjectArgs().WithBucket(bucket).WithObject(key).WithExpiry((int)Math.Clamp(lifetime.TotalSeconds, 1, 604800)));
    }
    public async Task<string> InitiateMultipartAsync(string key, string contentType, CancellationToken ct)
    {
        await EnsureBucketAsync(ct);
        var result = await s3.InitiateMultipartUploadAsync(new InitiateMultipartUploadRequest { BucketName = bucket, Key = key, ContentType = contentType }, ct);
        return result.UploadId;
    }
    public async Task<IReadOnlyList<PresignedPartUpload>> CreatePresignedPartsAsync(string key, string uploadId, int partCount, TimeSpan lifetime, CancellationToken ct)
    {
        await EnsureBucketAsync(ct); var expires = DateTime.UtcNow.Add(lifetime); var protocol = s3.Config.UseHttp ? Protocol.HTTP : Protocol.HTTPS;
        return Enumerable.Range(1, partCount).Select(partNumber => new PresignedPartUpload(partNumber, s3.GetPreSignedURL(new GetPreSignedUrlRequest { BucketName = bucket, Key = key, Verb = HttpVerb.PUT, Expires = expires, UploadId = uploadId, PartNumber = partNumber, Protocol = protocol }))).ToList();
    }
    public async Task CompleteMultipartAsync(string key, string uploadId, IReadOnlyList<MultipartPart> parts, CancellationToken ct)
    {
        await EnsureBucketAsync(ct); var actual = new List<PartDetail>(); string? marker = null;
        do { var page = await s3.ListPartsAsync(new ListPartsRequest { BucketName = bucket, Key = key, UploadId = uploadId, PartNumberMarker = marker }, ct); actual.AddRange(page.Parts); marker = page.IsTruncated == true ? page.NextPartNumberMarker?.ToString() : null; } while (marker is not null);
        var supplied = parts.OrderBy(x => x.PartNumber).ToList(); actual = actual.OrderBy(x => x.PartNumber).ToList();
        if (supplied.Count == 0 || supplied.Count != actual.Count || supplied.Select(x => x.PartNumber).Distinct().Count() != supplied.Count || supplied.Where((part, i) => part.PartNumber != actual[i].PartNumber || !NormalizeEtag(part.ETag).Equals(NormalizeEtag(actual[i].ETag), StringComparison.OrdinalIgnoreCase)).Any()) throw new InvalidOperationException("Multipart part list does not match the uploaded parts.");
        await s3.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest { BucketName = bucket, Key = key, UploadId = uploadId, PartETags = supplied.Select(x => new PartETag(x.PartNumber, NormalizeEtag(x.ETag))).ToList() }, ct);
    }
    public async Task AbortMultipartAsync(string key, string uploadId, CancellationToken ct)
    {
        await EnsureBucketAsync(ct);
        try { await s3.AbortMultipartUploadAsync(new AbortMultipartUploadRequest { BucketName = bucket, Key = key, UploadId = uploadId }, ct); }
        catch (AmazonS3Exception ex) when (ex.ErrorCode is "NoSuchUpload" or "NoSuchKey" || ex.StatusCode == System.Net.HttpStatusCode.NotFound) { }
    }
    public async Task<IReadOnlyList<IncompleteMultipartUpload>> ListIncompleteMultipartUploadsAsync(CancellationToken ct)
    {
        await EnsureBucketAsync(ct); var items = new List<IncompleteMultipartUpload>(); string? keyMarker = null, uploadMarker = null;
        do { var page = await s3.ListMultipartUploadsAsync(new ListMultipartUploadsRequest { BucketName = bucket, KeyMarker = keyMarker, UploadIdMarker = uploadMarker }, ct); items.AddRange((page.MultipartUploads ?? []).Select(x => new IncompleteMultipartUpload(x.Key, x.UploadId, x.Initiated ?? DateTime.MinValue))); keyMarker = page.IsTruncated == true ? page.NextKeyMarker : null; uploadMarker = page.IsTruncated == true ? page.NextUploadIdMarker : null; } while (keyMarker is not null);
        return items;
    }
    private static string NormalizeEtag(string value) => value.Trim().Trim('"');
    private sealed class DeleteOnDisposeStream(Stream inner, string path) : Stream { public override bool CanRead => inner.CanRead; public override bool CanSeek => inner.CanSeek; public override bool CanWrite => inner.CanWrite; public override long Length => inner.Length; public override long Position { get => inner.Position; set => inner.Position = value; } public override void Flush() => inner.Flush(); public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct); public override int Read(byte[] buffer,int offset,int count)=>inner.Read(buffer,offset,count); public override int Read(Span<byte> buffer)=>inner.Read(buffer); public override Task<int> ReadAsync(byte[] b,int o,int c,CancellationToken ct)=>inner.ReadAsync(b,o,c,ct); public override ValueTask<int> ReadAsync(Memory<byte> b,CancellationToken ct=default)=>inner.ReadAsync(b,ct); public override long Seek(long o,SeekOrigin so)=>inner.Seek(o,so); public override void SetLength(long v)=>inner.SetLength(v); public override void Write(byte[] b,int o,int c)=>inner.Write(b,o,c); protected override void Dispose(bool disposing){if(disposing)inner.Dispose();try{File.Delete(path);}catch{}base.Dispose(disposing);} }
}
