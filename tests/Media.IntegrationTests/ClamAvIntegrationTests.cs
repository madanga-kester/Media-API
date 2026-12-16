using System.Net;
using System.Net.Sockets;
using System.Text;
using Media.Application;
using Media.Infrastructure;
using Microsoft.Extensions.Options;
using Xunit;

public sealed class ClamAvIntegrationTests
{
    [Fact]
    public async Task Clean_response_is_accepted_and_infected_response_is_rejected()
    {
        await using var clean = new FakeClamd("stream: OK");
        var scanner = new ClamAvScanner(Options.Create(new ClamAvOptions { Host = "127.0.0.1", Port = clean.Port, TimeoutSeconds = 2 }));
        var positive = await scanner.ScanAsync(new MemoryStream(Encoding.ASCII.GetBytes("clean")), CancellationToken.None);
        Assert.True(positive.Clean);

        await using var infected = new FakeClamd("stream: Eicar-Test-Signature FOUND");
        scanner = new ClamAvScanner(Options.Create(new ClamAvOptions { Host = "127.0.0.1", Port = infected.Port, TimeoutSeconds = 2 }));
        var negative = await scanner.ScanAsync(new MemoryStream(Encoding.ASCII.GetBytes("eicar")), CancellationToken.None);
        Assert.False(negative.Clean);
        Assert.Contains("FOUND", negative.Reason);
    }

    [Fact]
    public async Task Unreachable_clamd_fails_closed()
    {
        await using var clean = new FakeClamd("stream: OK");
        var positiveScanner = new ClamAvScanner(Options.Create(new ClamAvOptions { Host = "127.0.0.1", Port = clean.Port, TimeoutSeconds = 2 }));
        Assert.True((await positiveScanner.ScanAsync(new MemoryStream([1, 2, 3]), CancellationToken.None)).Clean);

        var unused = new TcpListener(IPAddress.Loopback, 0);
        unused.Start();
        var port = ((IPEndPoint)unused.LocalEndpoint).Port;
        unused.Stop();
        var scanner = new ClamAvScanner(Options.Create(new ClamAvOptions { Host = "127.0.0.1", Port = port, TimeoutSeconds = 1 }));
        var result = await scanner.ScanAsync(new MemoryStream([1, 2, 3]), CancellationToken.None);
        Assert.False(result.Clean);
    }

    [Fact]
    public async Task Timeout_fails_closed()
    {
        await using var clean = new FakeClamd("stream: OK");
        var positive = new ClamAvScanner(Options.Create(new ClamAvOptions { Host = "127.0.0.1", Port = clean.Port, TimeoutSeconds = 2 }));
        Assert.True((await positive.ScanAsync(new MemoryStream([1]), CancellationToken.None)).Clean);

        await using var hanging = new FakeClamd(null);
        var scanner = new ClamAvScanner(Options.Create(new ClamAvOptions { Host = "127.0.0.1", Port = hanging.Port, TimeoutSeconds = 1 }));
        var result = await scanner.ScanAsync(new MemoryStream([1]), CancellationToken.None);
        Assert.False(result.Clean);
    }

    [Fact]
    public async Task Cancellation_is_propagated_and_does_not_report_clean()
    {
        await using var clean = new FakeClamd("stream: OK");
        var positive = new ClamAvScanner(Options.Create(new ClamAvOptions { Host = "127.0.0.1", Port = clean.Port, TimeoutSeconds = 2 }));
        Assert.True((await positive.ScanAsync(new MemoryStream([1]), CancellationToken.None)).Clean);

        await using var hanging = new FakeClamd(null);
        var scanner = new ClamAvScanner(Options.Create(new ClamAvOptions { Host = "127.0.0.1", Port = hanging.Port, TimeoutSeconds = 30 }));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scanner.ScanAsync(new MemoryStream([1]), cancellation.Token));
    }

    private sealed class FakeClamd : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly string? response;
        private readonly CancellationTokenSource stop = new();
        private readonly Task loop;
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        public FakeClamd(string? response)
        {
            this.response = response;
            listener.Start();
            loop = Task.Run(ServeAsync);
        }

        private async Task ServeAsync()
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    using var client = await listener.AcceptTcpClientAsync(stop.Token);
                    await using var stream = client.GetStream();
                    var buffer = new byte[4096];
                    using var received = new MemoryStream();
                    int read;
                    while ((read = await stream.ReadAsync(buffer, stop.Token)) > 0)
                    {
                        if (response is not null)
                        {
                            received.Write(buffer, 0, read);
                            if (received.Length >= 4)
                            {
                                var bytes = received.ToArray();
                                if (bytes[^4..].All(x => x == 0))
                                {
                                    await stream.WriteAsync(Encoding.ASCII.GetBytes(response + "\0"), stop.Token);
                                    break;
                                }
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (SocketException) when (stop.IsCancellationRequested) { }
            catch (ObjectDisposedException) { }
        }

        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            listener.Stop();
            try { await loop; } catch (OperationCanceledException) { }
            stop.Dispose();
        }
    }
}
