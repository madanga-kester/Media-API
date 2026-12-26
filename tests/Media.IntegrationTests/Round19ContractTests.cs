using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Mabiz.Api.MediaIntegration;
using Media.Application;
using Media.Domain;
using Media.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

public sealed class Round19ContractTests : IClassFixture<MediaApiFactory>
{
    private const string Key = "integration-test-signing-key-at-least-32-chars";
    private readonly MediaApiFactory factory;

    public Round19ContractTests(MediaApiFactory factory) { this.factory = factory; }

    private static string NewTenant() => "biz_" + Guid.NewGuid().ToString("N");
    private static string Token(string tenant, params string[] scopes) => MabizMediaUploadTokenIssuer.Create("owner-a", tenant, Key, "integration-issuer", "integration-audience", 1000, ["image/png"], scopes);

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string route, string? token = null, object? body = null)
    {
        using var request = new HttpRequestMessage(method, route);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body);
        return await client.SendAsync(request);
    }

    private static async Task<JsonElement> JsonOf(HttpResponseMessage response) => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [Fact]
    public void Cors_policy_exposes_the_headers_clients_need()
    {
        var builder = new Microsoft.AspNetCore.Cors.Infrastructure.CorsPolicyBuilder();
        Media.Api.CorsPolicies.Apply(builder, ["https://app.example"]);
        var policy = builder.Build();
        foreach (var header in new[] { "Retry-After", "ETag", "Content-Range", "Accept-Ranges", "Location", "X-Correlation-Id", "Upload-Offset" })
            Assert.Contains(header, policy.ExposedHeaders);
        Assert.Contains("https://app.example", policy.Origins);
    }

    [Fact]
    public async Task Upload_and_job_status_values_are_names()
    {
        var client = factory.CreateClient();
        var tenant = NewTenant();
        using var created = await SendAsync(client, HttpMethod.Post, "/api/v1/media/uploads", Token(tenant, "upload"), new { fileName = "a.png", length = 1, contentType = "image/png" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var createdBody = await JsonOf(created);
        Assert.Equal("Uploading", createdBody.GetProperty("status").GetString());

        using var state = await SendAsync(client, HttpMethod.Get, "/api/v1/media/uploads/" + createdBody.GetProperty("id").GetGuid(), Token(tenant, "upload"));
        Assert.Equal(HttpStatusCode.OK, state.StatusCode);
        Assert.Equal("Uploading", (await JsonOf(state)).GetProperty("status").GetString());

        using var export = await SendAsync(client, HttpMethod.Post, "/api/v1/media/export", Token(tenant, "export"), new { });
        Assert.Equal(HttpStatusCode.Accepted, export.StatusCode);
        var exportBody = await JsonOf(export);
        Assert.Equal("Pending", exportBody.GetProperty("status").GetString());

        using var job = await SendAsync(client, HttpMethod.Get, "/api/v1/media/export/" + exportBody.GetProperty("id").GetGuid(), Token(tenant, "export"));
        var jobBody = await JsonOf(job);
        Assert.Equal("Pending", jobBody.GetProperty("status").GetString());
        Assert.True(jobBody.TryGetProperty("errorCode", out _));
    }

    [Fact]
    public async Task Openapi_describes_status_enums_as_strings_and_lists_the_new_endpoints()
    {
        var document = JsonDocument.Parse(await factory.CreateClient().GetStringAsync("/swagger/v1/swagger.json")).RootElement;
        var schemas = document.GetProperty("components").GetProperty("schemas");
        Assert.Equal("string", schemas.GetProperty("UploadStatus").GetProperty("type").GetString());
        Assert.Contains(schemas.GetProperty("UploadStatus").GetProperty("enum").EnumerateArray().Select(x => x.GetString()), x => x == "Uploading");
        Assert.Contains(schemas.GetProperty("AccountJobStatus").GetProperty("enum").EnumerateArray().Select(x => x.GetString()), x => x == "Cancelled");
        Assert.True(document.GetProperty("paths").TryGetProperty("/api/v1/media/{id}/hls-link", out _));
    }

    private async Task<Guid> SeedPublicImageAsync()
    {
        var id = Guid.NewGuid();
        var key = $"seed/{id:N}/640w";
        await factory.Services.GetRequiredService<IObjectStorage>().PutAsync(key, new MemoryStream([1, 2, 3, 4]), "image/webp", default);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        db.MediaAssets.Add(new MediaAsset { Id = id, TenantId = NewTenant(), OwnerId = "owner-a", OriginalFileName = "a.png", DetectedMimeType = "image/png", MediaType = MediaType.Image, ProcessingStatus = ProcessingStatus.Completed, ModerationState = ModerationState.Approved, IsPublic = true, StorageProvider = "local", OriginalStorageKey = key, FileSize = 4 });
        db.MediaVariants.Add(new MediaVariant { MediaAssetId = id, Name = "640w", ContentType = "image/webp", Size = 4, StorageKey = key, Width = 640, Height = 480 });
        await db.SaveChangesAsync();
        return id;
    }

    [Fact]
    public async Task Referer_allow_list_lets_apps_without_headers_through_by_default_and_can_be_made_strict()
    {
        var id = await SeedPublicImageAsync();
        var route = $"/api/v1/media/{id}/variants/640w";

        using var lenient = factory.WithWebHostBuilder(b => b.UseSetting("Delivery:AllowedReferers:0", "https://allowed.example"));
        var lenientClient = lenient.CreateClient();
        using var noHeaders = await lenientClient.GetAsync(route);
        Assert.Equal(HttpStatusCode.OK, noHeaders.StatusCode);
        Assert.Contains("Referer", noHeaders.Headers.Vary);

        using var evil = new HttpRequestMessage(HttpMethod.Get, route);
        evil.Headers.Referrer = new Uri("https://evil.example/page");
        using var evilResponse = await lenientClient.SendAsync(evil);
        Assert.Equal(HttpStatusCode.Forbidden, evilResponse.StatusCode);
        Assert.Equal("referer_not_allowed", (await JsonOf(evilResponse)).GetProperty("error").GetString());

        using var good = new HttpRequestMessage(HttpMethod.Get, route);
        good.Headers.Referrer = new Uri("https://allowed.example/page");
        using var goodResponse = await lenientClient.SendAsync(good);
        Assert.Equal(HttpStatusCode.OK, goodResponse.StatusCode);

        using var strict = factory.WithWebHostBuilder(b => { b.UseSetting("Delivery:AllowedReferers:0", "https://allowed.example"); b.UseSetting("Delivery:AllowMissingReferer", "false"); });
        using var strictResponse = await strict.CreateClient().GetAsync(route);
        Assert.Equal(HttpStatusCode.Forbidden, strictResponse.StatusCode);
    }
}