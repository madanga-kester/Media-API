using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Media.Application;
using Media.Domain;
using Microsoft.Extensions.Options;

namespace Media.Infrastructure;

public sealed class VideoPolicyOptions
{
    public string FfmpegPath { get; set; } = "ffmpeg";
    public string FfprobePath { get; set; } = "ffprobe";
    public double MaxDurationSeconds { get; set; } = 90;
    public int MaxWidth { get; set; } = 1920;
    public int MaxHeight { get; set; } = 1080;
    public long MaxFileSize { get; set; } = 524288000;
    public List<string> AllowedAspectRatios { get; set; } = [];
    public bool PortraitPreferred { get; set; } = true;
    public int StepTimeoutSeconds { get; set; } = 600;
}


public sealed class FfmpegUploadValidator(IOptions<VideoPolicyOptions> videoOptions) : IMediaUploadValidator
{
    public async Task<UploadValidationResult> ValidateAsync(Stream content, string mimeType, long length, CancellationToken ct)
    {
        if (!mimeType.StartsWith("video/", StringComparison.Ordinal)) return new UploadValidationResult(true, null, null, null, null, false, null, null);
        var options = videoOptions.Value;
        if (length > options.MaxFileSize) return new(false, "video_file_too_large", null, null, null, false, null, null);
        var path = Path.Combine(Path.GetTempPath(), "mabiz-media-validate-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using (var output = File.Create(path)) await content.CopyToAsync(output, ct);
            var start = new ProcessStartInfo { FileName = options.FfprobePath, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in new[] { "-v", "error", "-show_entries", "format=duration:stream=codec_type,width,height", "-of", "json", path }) start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("ffprobe could not start.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, options.StepTimeoutSeconds)));
            var stdout = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            if (process.ExitCode != 0) return new(false, "video_malformed", null, null, null, false, null, null);
            using var json = JsonDocument.Parse(stdout);
            var root = json.RootElement;
            var duration = root.TryGetProperty("format", out var format) && format.TryGetProperty("duration", out var d) && double.TryParse(d.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ? seconds : 0;
            var width = 0;
            var height = 0;
            var hasAudio = false;
            if (root.TryGetProperty("streams", out var streams)) foreach (var stream in streams.EnumerateArray())
            {
                if (stream.TryGetProperty("codec_type", out var type) && type.GetString() == "audio") hasAudio = true;
                if (stream.TryGetProperty("codec_type", out var videoType) && videoType.GetString() == "video") { width = stream.TryGetProperty("width", out var w) ? w.GetInt32() : 0; height = stream.TryGetProperty("height", out var h) ? h.GetInt32() : 0; }
            }
            if (duration <= 0 || duration > options.MaxDurationSeconds) return new(false, "video_too_long", width, height, duration, hasAudio, null, Ratio(width, height));
            if (width < 1 || height < 1 || Math.Max(width, height) > Math.Max(options.MaxWidth, options.MaxHeight) || Math.Min(width, height) > Math.Min(options.MaxWidth, options.MaxHeight)) return new(false, "video_resolution_too_large", width, height, duration, hasAudio, null, Ratio(width, height));
            var ratio = Ratio(width, height);
            if (options.AllowedAspectRatios.Count > 0 && !options.AllowedAspectRatios.Any(x => Math.Abs(ParseRatio(x) - ParseRatio(ratio)) < 0.01)) return new(false, "video_aspect_not_allowed", width, height, duration, hasAudio, null, ratio);
            var loudness = hasAudio ? await LoudnessAsync(path, options, ct) : null;
            return new(true, null, width, height, duration, hasAudio, loudness, ratio);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new(false, "video_validation_timeout", null, null, null, false, null, null); }
        catch (JsonException) { return new(false, "video_malformed", null, null, null, false, null, null); }
        finally { try { File.Delete(path); } catch { } }
    }

    private static string Ratio(int width, int height) => width > 0 && height > 0 ? (width / (double)height).ToString("0.###", CultureInfo.InvariantCulture) : "";
    private static async Task<double?> LoudnessAsync(string path, VideoPolicyOptions options, CancellationToken ct)
    {
        var start = new ProcessStartInfo { FileName = options.FfmpegPath, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "-hide_banner", "-i", path, "-af", "loudnorm=print_format=json", "-f", "null", "-" }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start); if (process is null) return null;
        try
        {
            var error = await process.StandardError.ReadToEndAsync(ct); await process.WaitForExitAsync(ct);
            var marker = error.LastIndexOf("{", StringComparison.Ordinal); if (marker < 0) return null;
            try { using var json = JsonDocument.Parse(error[marker..]); return json.RootElement.TryGetProperty("input_i", out var value) && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var result) ? result : null; } catch (JsonException) { return null; }
        }
        finally { try { if (!process.HasExited) process.Kill(true); } catch { } }
    }
    private static double ParseRatio(string value) { var parts = value.Split(':'); return parts.Length == 2 && double.TryParse(parts[0], out var a) && double.TryParse(parts[1], out var b) && b != 0 ? a / b : double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ? x : 0; }
}
