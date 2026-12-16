using System.Diagnostics;
using System.Net.Sockets;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Media.Application;

namespace Media.Infrastructure;

public sealed class StorageHealthCheck(IObjectStorage storage) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        var key = $".healthcheck/{Guid.NewGuid():N}";
        try
        {
            await storage.PutAsync(key, new MemoryStream([0x4d, 0x41, 0x42, 0x49, 0x5a]), "application/octet-stream", ct);
            await storage.DeleteAsync(key, ct);
            return HealthCheckResult.Healthy("Configured storage bucket is writable.");
        }
        catch (Exception ex)
        {
            try { await storage.DeleteAsync(key, CancellationToken.None); } catch { }
            return HealthCheckResult.Unhealthy("Storage bucket unavailable or not writable.", ex);
        }
    }
}

public sealed class ClamAvHealthCheck(IOptions<ClamAvOptions> options) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        if (!options.Value.Host.Equals("", StringComparison.Ordinal) && !options.Value.Host.Equals("disabled", StringComparison.OrdinalIgnoreCase))
        {
            try { using var client = new TcpClient(); await client.ConnectAsync(options.Value.Host, options.Value.Port, ct); return HealthCheckResult.Healthy(); } catch (Exception ex) { return options.Value.Required ? HealthCheckResult.Unhealthy("ClamAV unavailable.", ex) : HealthCheckResult.Degraded("ClamAV unavailable.", ex); }
        }
        return options.Value.Required ? HealthCheckResult.Unhealthy("ClamAV is not configured.") : HealthCheckResult.Degraded("ClamAV is not configured.");
    }
}

public sealed class FfmpegHealthCheck(IOptions<ProcessingOptions> options) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        try { using var process = Process.Start(new ProcessStartInfo { FileName = options.Value.FfmpegPath, ArgumentList = { "-version" }, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true }); if (process is null) return HealthCheckResult.Degraded("FFmpeg could not start."); await process.WaitForExitAsync(ct); return process.ExitCode == 0 ? HealthCheckResult.Healthy() : HealthCheckResult.Degraded("FFmpeg returned a failure."); } catch (Exception ex) { return HealthCheckResult.Degraded("FFmpeg unavailable.", ex); }
    }
}
