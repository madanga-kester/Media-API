using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Media.Infrastructure;

public sealed class ModerationOptions
{
    public string Mode { get; set; } = "Off";
    public string Provider { get; set; } = "Disabled";
    public string OnProviderFailure { get; set; } = "Hold";
    public bool HoldNewUploads { get; set; }
    public int BlockedRetentionDays { get; set; } = 30;
    public int VideoFrameIntervalSeconds { get; set; } = 10;
    public int VideoMaxSampledFrames { get; set; } = 5;
    public int ScanMaxAttempts { get; set; } = 3;
    public double RequestTimeoutSeconds { get; set; } = 20;
    public string? ProviderUrl { get; set; }
    public string? ApiKey { get; set; }
    public Dictionary<string, double> Thresholds { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool ScanEnabled => Mode.Equals("Scan", StringComparison.OrdinalIgnoreCase) || Mode.Equals("Hold", StringComparison.OrdinalIgnoreCase);
    public bool HoldEnabled => Mode.Equals("Hold", StringComparison.OrdinalIgnoreCase);
    public bool AllowOnFailure => OnProviderFailure.Equals("Allow", StringComparison.OrdinalIgnoreCase);
}

public sealed class ModerationOptionsValidator : IValidateOptions<ModerationOptions>
{
    public ValidateOptionsResult Validate(string? name, ModerationOptions options)
    {
        var errors = new List<string>();
        if (!new[] { "Off", "Scan", "Hold" }.Contains(options.Mode, StringComparer.OrdinalIgnoreCase)) errors.Add("Moderation:Mode must be Off, Scan, or Hold.");
        if (!options.OnProviderFailure.Equals("Hold", StringComparison.OrdinalIgnoreCase) && !options.OnProviderFailure.Equals("Allow", StringComparison.OrdinalIgnoreCase)) errors.Add("Moderation:OnProviderFailure must be Hold or Allow.");
        if (options.VideoFrameIntervalSeconds < 1) errors.Add("Moderation:VideoFrameIntervalSeconds must be positive.");
        if (options.VideoMaxSampledFrames is < 0 or > 60) errors.Add("Moderation:VideoMaxSampledFrames must be between 0 and 60.");
        if (options.ScanMaxAttempts is < 1 or > 5) errors.Add("Moderation:ScanMaxAttempts must be between 1 and 5; the processing job retries at most five times.");
        if (options.BlockedRetentionDays < 0) errors.Add("Moderation:BlockedRetentionDays must not be negative.");
        foreach (var threshold in options.Thresholds) if (threshold.Value is < 0 or > 1) errors.Add($"Moderation:Thresholds:{threshold.Key} must be between 0 and 1.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}

public sealed record ContentSafetyScore(string Category, double Score);
public sealed record ContentSafetyResult(IReadOnlyList<ContentSafetyScore> Scores, bool Risky, string? ReasonCode = null);

public sealed class ContentSafetyUnavailableException(string message) : InvalidOperationException(message);

public interface IContentSafetyScanner
{
    Task<ContentSafetyResult> ScanAsync(Stream content, string mediaType, CancellationToken ct);
}

public sealed class DisabledContentSafetyScanner : IContentSafetyScanner
{
    public Task<ContentSafetyResult> ScanAsync(Stream content, string mediaType, CancellationToken ct) => throw new ContentSafetyUnavailableException("No content safety provider is configured.");
}

public sealed class HttpContentSafetyScanner(HttpClient client, IOptions<ModerationOptions> settings) : IContentSafetyScanner
{
    public async Task<ContentSafetyResult> ScanAsync(Stream content, string mediaType, CancellationToken ct)
    {
        var options = settings.Value;
        if (!Uri.TryCreate(options.ProviderUrl, UriKind.Absolute, out var uri)) throw new InvalidOperationException("Moderation:ProviderUrl must be an absolute URI when the HTTP scanner is enabled.");
        using var form = new MultipartFormDataContent();
        var file = new StreamContent(content);
        file.Headers.ContentType = MediaTypeHeaderValue.Parse(mediaType);
        form.Add(file, "file", "media");
        form.Add(new StringContent(mediaType), "mediaType");
        using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = form };
        if (!string.IsNullOrWhiteSpace(options.ApiKey)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var result = await JsonSerializer.DeserializeAsync<ProviderResponse>(stream, new JsonSerializerOptions(JsonSerializerDefaults.Web), ct) ?? throw new InvalidOperationException("Safety provider returned an empty response.");
        var scores = (result.Scores ?? []).Select(x => new ContentSafetyScore(x.Category ?? "unknown", Math.Clamp(x.Score, 0, 1))).ToArray();
        var risky = scores.Any(score => options.Thresholds.TryGetValue(score.Category, out var threshold) && score.Score >= threshold);
        return new ContentSafetyResult(scores, risky, risky ? "threshold_exceeded" : null);
    }

    private sealed class ProviderResponse { public List<ProviderScore>? Scores { get; set; } }
    private sealed class ProviderScore { public string? Category { get; set; } public double Score { get; set; } }
}
