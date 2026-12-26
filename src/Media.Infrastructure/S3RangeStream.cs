using Amazon.S3;
using Amazon.S3.Model;

namespace Media.Infrastructure;

internal sealed class S3RangeStream : Stream
{
    private readonly IAmazonS3 s3;
    private readonly string bucket;
    private readonly string key;
    private readonly long length;
    private int blockSize;
    private const int MaxBlockSize = 8 * 1024 * 1024;
    private byte[] block = [];
    private long blockStart = -1;
    private int blockLength;
    private long position;

    private S3RangeStream(IAmazonS3 s3, string bucket, string key, long length, int blockSize, byte[] firstBlock, int firstBlockLength)
    {
        this.s3 = s3; this.bucket = bucket; this.key = key; this.length = length; this.blockSize = blockSize;
        block = firstBlock; blockStart = 0; blockLength = firstBlockLength;
    }

    public static async Task<S3RangeStream> OpenAsync(IAmazonS3 s3, string bucket, string key, int requestedBlockSize, CancellationToken ct)
    {
        var size = Math.Clamp(requestedBlockSize, 64 * 1024, 64 * 1024 * 1024);
        try
        {
            using var response = await s3.GetObjectAsync(new GetObjectRequest { BucketName = bucket, Key = key, ByteRange = new ByteRange(0, size - 1) }, ct);
            var total = TotalLength(response.ContentRange) ?? response.ContentLength;
            var buffer = new byte[size];
            var read = 0;
            while (read < buffer.Length)
            {
                var n = await response.ResponseStream.ReadAsync(buffer.AsMemory(read), ct);
                if (n == 0) break;
                read += n;
            }
            return new S3RangeStream(s3, bucket, key, total, size, buffer, read);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            return new S3RangeStream(s3, bucket, key, 0, size, new byte[size], 0);
        }
    }

    private static long? TotalLength(string? contentRange)
    {
        var slash = contentRange?.LastIndexOf('/') ?? -1;
        return slash >= 0 && long.TryParse(contentRange![(slash + 1)..], out var total) ? total : null;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => length;
    public override long Position { get => position; set => Seek(value, SeekOrigin.Begin); }
    public override void Flush() { }

    public override long Seek(long offset, SeekOrigin origin)
    {
        var target = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => position + offset, SeekOrigin.End => length + offset, _ => throw new ArgumentOutOfRangeException(nameof(origin)) };
        if (target < 0) throw new IOException("Seek before the start of the object.");
        position = target;
        return position;
    }

    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        if (destination.Length == 0 || position >= length) return 0;
        if (blockStart < 0 || position < blockStart || position >= blockStart + blockLength) await FillAsync(cancellationToken);
        var offset = (int)(position - blockStart);
        var count = Math.Min(destination.Length, blockLength - offset);
        block.AsMemory(offset, count).CopyTo(destination);
        position += count;
        return count;
    }

    private async Task FillAsync(CancellationToken ct)
    {
        if (blockStart >= 0 && blockStart + blockLength == position && blockSize < MaxBlockSize) blockSize = Math.Min(blockSize * 2, MaxBlockSize);
        var size = (int)Math.Min(blockSize, length - position);
        if (block.Length < size) block = new byte[blockSize];
        using var response = await s3.GetObjectAsync(new GetObjectRequest { BucketName = bucket, Key = key, ByteRange = new ByteRange(position, position + size - 1) }, ct);
        var read = 0;
        while (read < size)
        {
            var n = await response.ResponseStream.ReadAsync(block.AsMemory(read, size - read), ct);
            if (n == 0) break;
            read += n;
        }
        if (read == 0) throw new IOException("The storage provider returned no data for the requested range.");
        blockStart = position;
        blockLength = read;
    }
}
