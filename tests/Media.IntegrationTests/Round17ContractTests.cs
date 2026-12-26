using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Mabiz.Api.MediaIntegration;
using Media.Application;
using Media.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

public sealed class Round17ContractTests : IClassFixture<MediaApiFactory>
{
    private const string Key = "integration-test-signing-key-at-least-32-chars";
    private readonly MediaApiFactory factory;
    private readonly HttpClient client;

    public Round17ContractTests(MediaApiFactory factory) { this.factory = factory; client = factory.CreateClient(); }

    private static string NewTenant(string prefix) => prefix + Guid.NewGuid().ToString("N");

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string route, string tenant, object? body = null)
    {
        var token = MabizMediaUploadTokenIssuer.Create("owner-a", tenant, Key, "integration-issuer", "integration-audience", 1000, ["image/png"], ["upload", "read", "manage"]);
        using var request = new HttpRequestMessage(method, route);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body);
        return await client.SendAsync(request);
    }

    [Theory]
    [InlineData("tenantId")]
    [InlineData("ownerId")]
    public async Task Body_identity_fields_never_override_the_token(string field)
    {
        var tenant = NewTenant("biz_");
        var other = NewTenant("usr_");
        var body = new Dictionary<string, object> { ["fileName"] = "a.png", ["length"] = 1, ["contentType"] = "image/png", [field] = other };

        using var response = await SendAsync(HttpMethod.Post, "/api/v1/media/uploads", tenant, body);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var id = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var session = await db.UploadSessions.AsNoTracking().SingleAsync(x => x.Id == id);
        Assert.Equal(tenant, session.TenantId);
        Assert.Equal("owner-a", session.OwnerId);
        Assert.False(await db.StoreQuotas.AnyAsync(x => x.TenantId == other));
    }

    [Fact]
    public async Task Enums_are_returned_as_names_and_accepted_as_names_or_numbers()
    {
        var tenant = NewTenant("biz_");
        var id = Guid.NewGuid();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            db.MediaAssets.Add(new Media.Domain.MediaAsset { Id = id, TenantId = tenant, OwnerId = "owner-a", OriginalFileName = "a.png", DetectedMimeType = "image/png", MediaType = Media.Domain.MediaType.Image });
            await db.SaveChangesAsync();
        }

        foreach (var state in new object[] { 0, "Approved" })
        {
            using var response = await SendAsync(HttpMethod.Post, "/api/v1/media/lookup", tenant, new { mediaIds = new[] { id }, moderationState = state });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var item = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement[0];
            Assert.Equal("Image", item.GetProperty("type").GetString());
            Assert.Equal("Pending", item.GetProperty("status").GetString());
            Assert.Equal("Approved", item.GetProperty("moderationState").GetString());
        }

        foreach (var query in new[] { "mediaType=0", "mediaType=Image" })
        {
            using var response = await SendAsync(HttpMethod.Get, "/api/v1/media?" + query, tenant);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(1, JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("totalCount").GetInt32());
        }
    }

    [Fact]
    public async Task Every_operation_documents_its_scope_and_correlation_header()
    {
        var document = JsonDocument.Parse(await client.GetStringAsync("/swagger/v1/swagger.json")).RootElement;
        var operations = 0;
        foreach (var path in document.GetProperty("paths").EnumerateObject())
            foreach (var operation in path.Value.EnumerateObject())
            {
                if (operation.Name != "head") operations++;
                Assert.True(operation.Value.TryGetProperty("x-required-scopes", out _), operation.Name + " " + path.Name);
                foreach (var response in operation.Value.GetProperty("responses").EnumerateObject())
                    Assert.True(response.Value.GetProperty("headers").TryGetProperty("X-Correlation-Id", out _), operation.Name + " " + path.Name);
            }
        Assert.Equal(Media.Api.Contract.ApiContract.Operations.Count, operations);
    }

    [Theory]
    [InlineData("biz_", "permissive-ascii", true)]
    [InlineData("usr_", "permissive-ascii", true)]
    [InlineData("biz_", "business-user", false)]
    [InlineData("usr_", "business-user", false)]
    public void Tenant_id_pattern_setting_against_the_new_format(string prefix, string pattern, bool accepted)
    {
        var token = MabizMediaUploadTokenIssuer.Create("owner-a", NewTenant(prefix), Key, "i", "a", 1000, ["image/png"], ["read"]);
        var options = new UploadAuthOptions { Issuer = "i", Audience = "a", TenantIdPattern = pattern };
        Assert.Equal(accepted, UploadTokenIdentity.ValidateTokenForTests(token, Key, options, out _, out _, out _));
    }

    [Theory]
    [InlineData(null, "secret-key-value-1234567890")]
    [InlineData("access-key-value-1234", null)]
    [InlineData("", "")]
    public void S3_storage_without_credentials_refuses_to_start(string? accessKey, string? secretKey)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ASPNETCORE_ENVIRONMENT"] = "Development", ["Storage:Provider"] = "s3", ["Storage:AccessKey"] = accessKey, ["Storage:SecretKey"] = secretKey }).Build();
        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddMediaInfrastructure(configuration));
        Assert.Contains("Storage:AccessKey", error.Message);
    }

    [Fact]
    public async Task Failed_storage_cleanup_logs_an_alertable_warning_and_still_throws()
    {
        var root = Path.Combine(Path.GetTempPath(), "mabiz-alert-" + Guid.NewGuid().ToString("N"));
        var logger = new CapturingLogger();
        var storage = new AlertingObjectStorage<LocalObjectStorage>(new LocalObjectStorage(Microsoft.Extensions.Options.Options.Create(new StorageOptions { RootPath = root })), logger);
        var before = RuntimeCounters.StorageCleanupFailures;

        await Assert.ThrowsAsync<InvalidOperationException>(() => storage.DeleteAsync("../outside", CancellationToken.None));

        Assert.Equal(before + 1, RuntimeCounters.StorageCleanupFailures);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Equal(4100, entry.Id.Id);
        Assert.StartsWith("storage_cleanup_failed operation=delete", entry.Message);
    }

    private sealed class CapturingLogger : ILogger<AlertingObjectStorage<LocalObjectStorage>>
    {
        public List<(LogLevel Level, EventId Id, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, eventId, formatter(state, exception)));
    }
}