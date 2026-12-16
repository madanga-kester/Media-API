using System.Net;
using System.Net.Sockets;
using Media.Application;
using Media.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

public sealed class Round3gReadinessIntegrationTests
{
    [Fact]
    public async Task Readiness_is_healthy_when_database_storage_clamav_and_ffmpeg_are_healthy()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var stop = new CancellationTokenSource();
        var accept = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try { using var client = await listener.AcceptTcpClientAsync(stop.Token); }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
            }
        });
        using var factory = new Round3gReadinessFactory("healthy", ((IPEndPoint)listener.LocalEndpoint).Port);
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/health/ready");
        stop.Cancel(); listener.Stop(); await accept;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("database")]
    [InlineData("storage")]
    [InlineData("clamav")]
    [InlineData("ffmpeg")]
    public async Task Readiness_fails_when_each_dependency_is_unavailable(string failedDependency)
    {
        using var listener = failedDependency == "clamav" ? null : new TcpListener(IPAddress.Loopback, 0);
        Task? accept = null;
        using var stop = new CancellationTokenSource();
        var port = ReserveClosedPort();
        if (listener is not null)
        {
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
            accept = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    try { using var connection = await listener.AcceptTcpClientAsync(stop.Token); }
                    catch (OperationCanceledException) { break; }
                    catch (ObjectDisposedException) { break; }
                }
            });
        }
        var previousConnection = Environment.GetEnvironmentVariable("ConnectionStrings__MediaDb");
        if (failedDependency == "database") Environment.SetEnvironmentVariable("ConnectionStrings__MediaDb", "Host=127.0.0.1;Port=1;Database=unavailable;Username=media;Password=not-default-test-password");
        using var factory = new Round3gReadinessFactory(failedDependency, port);
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/health/ready");
        Environment.SetEnvironmentVariable("ConnectionStrings__MediaDb", previousConnection);
        stop.Cancel(); listener?.Stop(); if (accept is not null) await accept;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    static int ReserveClosedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

public sealed class Round3gReadinessFactory(string failing, int clamPort) : MediaApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        var values = new Dictionary<string, string?>
        {
            ["ClamAV:Host"] = "127.0.0.1",
            ["ClamAV:Port"] = clamPort.ToString(),
            ["ClamAV:Required"] = "true",
            ["Processing:FfmpegPath"] = failing == "ffmpeg" ? "/no/such/ffmpeg" : "ffmpeg"
        };
        if (failing == "database")
        {
            values["ConnectionStrings:MediaDb"] = "Host=127.0.0.1;Port=1;Database=unavailable;Username=media;Password=not-default-test-password";
            builder.UseSetting("ConnectionStrings:MediaDb", values["ConnectionStrings:MediaDb"]);
        }
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(values));
        if (failing == "storage") builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IObjectStorage>();
            services.AddSingleton<IObjectStorage, UnavailableObjectStorage>();
        });
    }
}

public sealed class UnavailableObjectStorage : IObjectStorage
{
    public string ProviderName => "unavailable";
    public Task PutAsync(string key, Stream content, string contentType, CancellationToken ct) => Task.FromException(new IOException("storage unavailable"));
    public Task<Stream> OpenReadAsync(string key, CancellationToken ct) => Task.FromException<Stream>(new IOException("storage unavailable"));
    public Task DeleteAsync(string key, CancellationToken ct) => Task.FromException(new IOException("storage unavailable"));
    public Task DeletePrefixAsync(string prefix, CancellationToken ct) => Task.FromException(new IOException("storage unavailable"));
    public Task<bool> ExistsAsync(string key, CancellationToken ct) => Task.FromException<bool>(new IOException("storage unavailable"));
    public Task<IReadOnlyList<string>> ListKeysAsync(CancellationToken ct) => Task.FromException<IReadOnlyList<string>>(new IOException("storage unavailable"));
}
