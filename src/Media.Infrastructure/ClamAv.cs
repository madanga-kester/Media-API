using System.Net.Sockets;
using Microsoft.Extensions.Options;
using Media.Application;

namespace Media.Infrastructure;

public sealed class ClamAvOptions
{
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 3310;
    public int TimeoutSeconds { get; set; } = 30;
    public bool Required { get; set; }
}

public sealed class ClamAvScanner(IOptions<ClamAvOptions> options) : IMalwareScanner
{
    public async Task<ScanResult> ScanAsync(Stream content, CancellationToken ct)
    {
        try
        {
            using var client = new TcpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, options.Value.TimeoutSeconds)));
            await client.ConnectAsync(options.Value.Host, options.Value.Port, timeout.Token);
            await using var stream = client.GetStream();
            await stream.WriteAsync("zINSTREAM\0"u8.ToArray(), timeout.Token);
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = await content.ReadAsync(buffer, timeout.Token)) > 0)
            {
                var size = BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder(read));
                await stream.WriteAsync(size, timeout.Token);
                await stream.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
            }
            await stream.WriteAsync(new byte[4], timeout.Token);
            var result = new byte[1024]; var count = await stream.ReadAsync(result, timeout.Token);
            var response = System.Text.Encoding.ASCII.GetString(result, 0, count);
            if (response.Contains("OK", StringComparison.OrdinalIgnoreCase)) return new ScanResult(true);
            if (response.Contains("FOUND", StringComparison.OrdinalIgnoreCase)) return new ScanResult(false, response.Trim());
            RuntimeCounters.RecordClamAvFailure();
            return new ScanResult(false, "ClamAV returned an unknown response.");
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
            if (ct.IsCancellationRequested) throw;
            RuntimeCounters.RecordClamAvFailure();
            return new ScanResult(false, "ClamAV unavailable: " + ex.GetType().Name);
        }
    }
}
