using Microsoft.AspNetCore.TestHost;
using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Media.Application;
using Media.Domain;
using Media.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Media.IntegrationTests;

public sealed class Round5AudioDocumentsIntegrationTests : IClassFixture<Round5AudioFactory>
{
    private const string Key = "integration-test-signing-key-at-least-32-chars";
    private const string Issuer = "integration-issuer";
    private const string Audience = "integration-audience";
    private const string Secret = "delivery-signing-secret-at-least-32-chars";
    private readonly MediaApiFactory factory;

    public Round5AudioDocumentsIntegrationTests(Round5AudioFactory factory) => this.factory = factory;

    [Theory]
    [InlineData("mp3", "audio/mpeg", new byte[] { 0x49, 0x44, 0x33 })]
    [InlineData("ogg", "audio/ogg", new byte[] { 0x4f, 0x67, 0x67, 0x53 })]
    [InlineData("wav", "audio/wav", new byte[] { 0x52, 0x49, 0x46, 0x46, 0, 0, 0, 0, 0x57, 0x41, 0x56, 0x45 })]
    [InlineData("pdf", "application/pdf", new byte[] { 0x25, 0x50, 0x44, 0x46 })]
    public void Allowed_signatures_are_detected(string _, string mime, byte[] bytes)
    {
        var detected = FileSignature.Detect(new MemoryStream(bytes));
        Assert.Equal(mime, detected?.mime);
    }

    [Fact]
    public async Task Spoofed_audio_and_document_signatures_are_rejected_without_assets()
    {
        using var client = factory.CreateClient();
        var tenant = "r5-signature-" + Guid.NewGuid().ToString("N");
        foreach (var item in new[] { ("bad.mp3", "audio/mpeg", Encoding.ASCII.GetBytes("not audio")), ("bad.pdf", "application/pdf", Encoding.ASCII.GetBytes("not pdf")) })
        {
            using var response = await UploadAsync(client, item.Item1, item.Item2, item.Item3, tenant);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        await using var scope = factory.Services.CreateAsyncScope();
        Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<MediaDb>().MediaAssets.CountAsync(x => x.TenantId == tenant));
    }

    [Fact]
    public async Task Audio_processing_records_duration_loudness_and_waveform()
    {
        var bytes = await GenerateAudioAsync(1.0);
        using var client = factory.CreateClient();
        var tenant = "r5-audio-" + Guid.NewGuid().ToString("N");
        using var completed = await UploadAsync(client, "tone.wav", "audio/wav", bytes, tenant);
        Assert.Equal(HttpStatusCode.Accepted, completed.StatusCode);
        var id = (await completed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        await RunWorkerAsync(factory, id);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var asset = await db.MediaAssets.Include(x => x.Variants).SingleAsync(x => x.Id == id);
        Assert.Equal(MediaType.Audio, asset.MediaType);
        Assert.InRange(asset.DurationSeconds!.Value, 0.8, 1.2);
        Assert.NotNull(asset.AudioLoudnessDb);
        var waveform = Assert.Single(asset.Variants, x => x.Name == "waveform");
        Assert.Equal("application/json", waveform.ContentType);
        var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
        await using var stream = await storage.OpenReadAsync(waveform.StorageKey, default);
        using var json = JsonDocument.Parse(stream);
        Assert.Equal(100, json.RootElement.GetArrayLength());
    }

    [Fact]
    public async Task Audio_duration_limit_rejects_processing()
    {
        var bytes = await GenerateAudioAsync(1.0);
        using var limited = new AudioLimitFactory(0.1);
        using var client = limited.CreateClient();
        var tenant = "r5-audio-limit-" + Guid.NewGuid().ToString("N");
        using var completed = await UploadAsync(client, "long.wav", "audio/wav", bytes, tenant);
        Assert.Equal(HttpStatusCode.Accepted, completed.StatusCode);
        var id = (await completed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        await Assert.ThrowsAsync<MediaValidationException>(() => RunWorkerAsync(limited, id));
    }

    [Fact]
    public async Task Pdf_processing_attaches_original_and_thumbnail_when_pdftoppm_is_present_or_skips_thumbnail_when_absent()
    {
        var bytes = MinimalPdf();
        using var client = factory.CreateClient();
        var tenant = "r5-pdf-" + Guid.NewGuid().ToString("N");
        using var completed = await UploadAsync(client, "document.pdf", "application/pdf", bytes, tenant);
        Assert.Equal(HttpStatusCode.Accepted, completed.StatusCode);
        var id = (await completed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        await RunWorkerAsync(factory, id);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var asset = await db.MediaAssets.Include(x => x.Variants).SingleAsync(x => x.Id == id);
        Assert.Contains(asset.Variants, x => x.Name == "original");
        if (ToolExists("pdftoppm")) Assert.Contains(asset.Variants, x => x.Name == "document-thumbnail");
        else Assert.DoesNotContain(asset.Variants, x => x.Name == "document-thumbnail");
    }

    [Fact]
    public async Task Office_flag_allows_openxml_documents_but_macros_are_rejected()
    {
        var docx = ZipBytes("[Content_Types].xml", "word/document.xml");
        var macro = ZipBytes("[Content_Types].xml", "word/document.xml", "word/vbaProject.bin");
        using var disabled = factory.CreateClient();
        var tenant = "r5-office-disabled-" + Guid.NewGuid().ToString("N");
        using (var response = await UploadAsync(disabled, "doc.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document", docx, tenant)) Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var enabledFactory = new OfficeFactory(true, false);
        using var enabled = enabledFactory.CreateClient();
        var enabledTenant = "r5-office-enabled-" + Guid.NewGuid().ToString("N");
        using (var response = await UploadAsync(enabled, "doc.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document", docx, enabledTenant)) Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        using (var response = await UploadAsync(enabled, "macro.docm", "application/vnd.ms-word.document.macroEnabled.12", macro, enabledTenant)) Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Pdf_attachment_has_nosniff_and_inline_pdf_is_configuration_gated()
    {
        var id = await SeedAsync("r5-pdf-delivery", "doc.pdf", "application/pdf", [1, 2, 3, 4], false);
        var path = SignedPath(id, "original");
        using var client = factory.CreateClient();
        using var response = await GetSignedAsync(client, path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Contains("attachment", response.Content.Headers.ContentDisposition?.ToString());
        using var inlineFactory = new OfficeFactory(false, true);
        using var inline = inlineFactory.CreateClient();
        using var inlineResponse = await GetSignedAsync(inline, path);
        Assert.Contains("inline", inlineResponse.Content.Headers.ContentDisposition?.ToString());
    }

    [Fact]
    public async Task Document_delivery_supports_ranges_and_rejects_invalid_ranges()
    {
        var bytes = Enumerable.Range(0, 32).Select(x => (byte)x).ToArray();
        var id = await SeedAsync("r5-document-range-" + Guid.NewGuid().ToString("N"), "doc.pdf", "application/pdf", bytes, false);
        var path = SignedPath(id, "original");
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token("r5-document-range", ["read"]));
        request.Headers.Range = new RangeHeaderValue(2, 5);
        using var partial = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.PartialContent, partial.StatusCode);
        Assert.Equal(new byte[] { 2, 3, 4, 5 }, await partial.Content.ReadAsByteArrayAsync());
        using var invalid = new HttpRequestMessage(HttpMethod.Get, path);
        invalid.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token("r5-document-range", ["read"]));
        invalid.Headers.Range = new RangeHeaderValue(40, 50);
        using var rejected = await client.SendAsync(invalid);
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, rejected.StatusCode);
    }

    private async Task<Guid> SeedAsync(string tenant, string name, string mime, byte[] bytes, bool isPublic)
    {
        var id = Guid.NewGuid();
        var key = $"originals/r5-audio-doc/{id:N}{Path.GetExtension(name)}";
        await using var scope = factory.Services.CreateAsyncScope();
        var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
        await storage.PutAsync(key, new MemoryStream(bytes), mime, default);
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        db.MediaAssets.Add(new MediaAsset { Id = id, TenantId = tenant, OwnerId = "owner", OriginalFileName = name, DetectedMimeType = mime, Extension = Path.GetExtension(name), FileSize = bytes.Length, MediaType = MediaType.Document, OriginalStorageKey = key, ProcessingStatus = ProcessingStatus.Completed, IsPublic = isPublic, ContentHash = id.ToString("N") });
        await db.SaveChangesAsync();
        return id;
    }

    private static async Task<HttpResponseMessage> UploadAsync(HttpClient client, string name, string mime, byte[] bytes, string tenant)
    {
        var token = Token(tenant, ["upload", "read"]);
        using var create = new HttpRequestMessage(HttpMethod.Post, "/api/v1/media/uploads") { Content = JsonContent.Create(new { fileName = name, length = bytes.Length, contentType = mime }) };
        create.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var created = await client.SendAsync(create);
        if (created.StatusCode != HttpStatusCode.Created) return created;
        var session = await created.Content.ReadFromJsonAsync<JsonElement>();
        var id = session.GetProperty("id").GetGuid();
        using var patch = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/media/uploads/{id}") { Content = new ByteArrayContent(bytes) };
        patch.Headers.Add("Upload-Offset", "0");
        patch.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        patch.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var uploaded = await client.SendAsync(patch);
        if (!uploaded.IsSuccessStatusCode) return uploaded;
        using var complete = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/media/uploads/{id}/complete");
        complete.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await client.SendAsync(complete);
    }

    private static async Task RunWorkerAsync(MediaApiFactory source, Guid id)
    {
        await using var scope = source.Services.CreateAsyncScope();
        var worker = new ProcessingWorker(scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(), scope.ServiceProvider.GetRequiredService<IObjectStorage>(), scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ProcessingWorker>>());
        using var stop = new CancellationTokenSource();
        await worker.StartAsync(stop.Token);
        try { for (var i = 0; i < 100; i++) { await Task.Delay(100); await using var check = source.Services.CreateAsyncScope(); var row = await check.ServiceProvider.GetRequiredService<MediaDb>().MediaAssets.Where(x => x.Id == id).Select(x => new { x.ProcessingStatus }).SingleAsync(); if (row.ProcessingStatus == ProcessingStatus.Completed) return; if (row.ProcessingStatus == ProcessingStatus.Failed) throw new MediaValidationException("media_processing_failed"); } throw new TimeoutException("audio-document worker did not finish"); }
        finally { stop.Cancel(); await worker.StopAsync(CancellationToken.None); }
    }

    private static async Task<byte[]> GenerateAudioAsync(double seconds)
    {
        var path = Path.Combine(Path.GetTempPath(), "r5-tone-" + Guid.NewGuid().ToString("N") + ".wav");
        try { using var process = Process.Start(new ProcessStartInfo { FileName = "ffmpeg", ArgumentList = { "-y", "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=8000", "-t", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture), path }, RedirectStandardError = true, UseShellExecute = false })!; await process.WaitForExitAsync(); Assert.Equal(0, process.ExitCode); return await File.ReadAllBytesAsync(path); }
        finally { try { File.Delete(path); } catch { } }
    }

    private static byte[] MinimalPdf()
    {
        var objects = new[] { "<< /Type /Catalog /Pages 2 0 R >>", "<< /Type /Pages /Kids [3 0 R] /Count 1 >>", "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R >>", "<< /Length 0 >>\nstream\n\nendstream" };
        using var output = new MemoryStream(); using var writer = new StreamWriter(output, Encoding.ASCII, leaveOpen: true); writer.Write("%PDF-1.4\n"); writer.Flush(); var offsets = new List<long>();
        for (var i = 0; i < objects.Length; i++) { offsets.Add(output.Position); writer.Write($"{i + 1} 0 obj\n{objects[i]}\nendobj\n"); writer.Flush(); }
        var xref = output.Position; writer.Write($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n"); foreach (var offset in offsets) writer.Write($"{offset:0000000000} 00000 n \n"); writer.Write($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n"); writer.Flush(); return output.ToArray();
    }

    private static byte[] ZipBytes(params string[] entries)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true)) foreach (var name in entries) using (var writer = new StreamWriter(zip.CreateEntry(name).Open())) writer.Write("x");
        return output.ToArray();
    }

    private static bool ToolExists(string name)
    {
        var fileName = OperatingSystem.IsWindows() ? name + ".exe" : name;
        var folders = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        return folders.Any(folder => File.Exists(Path.Combine(folder.Trim('"'), fileName)));
    }
    private static string SignedPath(Guid id, string name) { var expires = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds(); var path = $"/api/v1/media/download/{id}/{name}"; return $"{path}?expires={expires}&signature={Sign(path + "|" + expires)}"; }
    private static async Task<HttpResponseMessage> GetSignedAsync(HttpClient client, string path) { using var request = new HttpRequestMessage(HttpMethod.Get, path); var tenant = path.Contains("r5-document-range", StringComparison.Ordinal) ? "r5-document-range" : "r5-pdf-delivery"; request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(tenant, ["read"])); return await client.SendAsync(request); }
    private static string Sign(string value) => Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private static string Token(string tenant, string[] scopes) { var now = DateTimeOffset.UtcNow; var claims = new List<Claim> { new(JwtRegisteredClaimNames.Sub, "owner"), new("biz", tenant), new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")), new("types", "[\"application/pdf\",\"audio/wav\",\"audio/mpeg\",\"application/vnd.openxmlformats-officedocument.wordprocessingml.document\",\"application/vnd.ms-word.document.macroEnabled.12\"]"), new("maxBytes", "1000000000"), new(JwtRegisteredClaimNames.Iat, now.ToUnixTimeSeconds().ToString()) }; claims.AddRange(scopes.Select(x => new Claim("scope", x))); return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(Issuer, Audience, claims, now.UtcDateTime, now.AddMinutes(10).UtcDateTime, new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)), SecurityAlgorithms.HmacSha256))); }
}

public sealed class AudioLimitFactory(double seconds) : Round5AudioFactory
{
    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder) { base.ConfigureWebHost(builder); builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?> { ["Processing:Audio:MaxDurationSeconds"] = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture) })); }
}

public sealed class OfficeFactory(bool allowOffice, bool inlinePdf) : Round5AudioFactory
{
    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder) { base.ConfigureWebHost(builder); builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?> { ["Media:Documents:AllowOffice"] = allowOffice.ToString(), ["Media:Documents:InlinePdf"] = inlinePdf.ToString() })); }
}

public class Round5AudioFactory : MediaApiFactory
{
    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services => { services.RemoveAll<IMalwareScanner>(); services.AddSingleton<IMalwareScanner, AlwaysCleanScanner>(); });
    }
}
