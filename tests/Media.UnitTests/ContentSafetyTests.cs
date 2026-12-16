using System.Net;
using System.Text;
using Media.Infrastructure;
using Microsoft.Extensions.Options;
using Xunit;

namespace Media.UnitTests;

public sealed class ContentSafetyTests
{
    [Fact]
    public async Task Disabled_scanner_reports_provider_unavailable()
    {
        await Assert.ThrowsAsync<ContentSafetyUnavailableException>(() => new DisabledContentSafetyScanner().ScanAsync(new MemoryStream([1, 2, 3]), "image/png", CancellationToken.None));
    }

    [Theory]
    [InlineData(0.95, true)]
    [InlineData(0.20, false)]
    public async Task Http_scanner_applies_configured_category_threshold(double score, bool expectedRisk)
    {
        using var client = new HttpClient(new ResponseHandler($"{{\"scores\":[{{\"category\":\"violence\",\"score\":{score.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}]}}"));
        var options = Options.Create(new ModerationOptions { ProviderUrl = "https://scanner.example.test/check", Thresholds = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["violence"] = 0.80 } });
        var scanner = new HttpContentSafetyScanner(client, options);
        var result = await scanner.ScanAsync(new MemoryStream([1, 2]), "image/png", CancellationToken.None);
        Assert.Equal(expectedRisk, result.Risky);
        Assert.Single(result.Scores);
        Assert.Equal("violence", result.Scores[0].Category);
    }

    private sealed class ResponseHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }
}
