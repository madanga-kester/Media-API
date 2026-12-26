using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Mabiz.Api.MediaIntegration;
using Media.Api;
using Media.Application;
using Media.Domain;
using Media.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

public sealed class Round18DeliveryTests : IClassFixture<MediaApiFactory>
{
    private const string Key = "integration-test-signing-key-at-least-32-chars";
    private const string Issuer = "integration-issuer";
    private const string Audience = "integration-audience";
    private readonly MediaApiFactory factory;
    private readonly HttpClient client;

    public Round18DeliveryTests(MediaApiFactory factory) { this.factory = factory; client = factory.CreateClient(); }

    private static string NewTenant() => "biz_" + Guid.NewGuid().ToString("N");
    private static string Token(string tenant, params string[] scopes) => MabizMediaUploadTokenIssuer.Create("owner-a", tenant, Key, Issuer, Audience, 1000, ["image/png"], scopes);


    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string route, string? token = null, object? body = null)
    {
        using var request = new HttpRequestMessage(method, route);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body);
        return await client.SendAsync(request);
    }

    private async Task<Guid> SeedAsync(string tenant, bool isPublic, string variant = "640w", string contentType = "image/webp", MediaType type = MediaType.Image)
    {
        var id = Guid.NewGuid();
        var storageKey = $"seed/{id:N}/{variant}";
        await factory.Services.GetRequiredService<IObjectStorage>().PutAsync(storageKey, new MemoryStream([1, 2, 3, 4, 5, 6, 7, 8]), contentType, default);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        db.MediaAssets.Add(new MediaAsset { Id = id, TenantId = tenant, OwnerId = "owner-a", OriginalFileName = "file.bin", DetectedMimeType = contentType, MediaType = type, ProcessingStatus = ProcessingStatus.Completed, ModerationState = ModerationState.Approved, IsPublic = isPublic, StorageProvider = "local", OriginalStorageKey = storageKey, FileSize = 8 });
        db.MediaVariants.Add(new MediaVariant { MediaAssetId = id, Name = variant, ContentType = contentType, Size = 8, StorageKey = storageKey, Width = 640, Height = 480 });
        await db.SaveChangesAsync();
        return id;
    }

    private static async Task<JsonElement> JsonOf(HttpResponseMessage response) => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [Fact]
    public async Task Public_variant_is_served_without_token_or_referer_with_one_day_cache()
    {
        var id = await SeedAsync(NewTenant(), true);
        using var response = await SendAsync(HttpMethod.Get, $"/api/v1/media/{id}/variants/640w");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("public, max-age=86400", response.Headers.CacheControl?.ToString());
        Assert.Equal(8, (await response.Content.ReadAsByteArrayAsync()).Length);
    }

    [Fact]
    public async Task Head_returns_headers_and_no_body()
    {
        var id = await SeedAsync(NewTenant(), true);
        using var response = await SendAsync(HttpMethod.Head, $"/api/v1/media/{id}/variants/640w");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(8, response.Content.Headers.ContentLength);
        Assert.Equal("image/webp", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("bytes", response.Headers.AcceptRanges);
    }

    [Fact]
    public async Task Public_urls_point_at_permanent_variant_addresses()
    {
        var tenant = NewTenant();
        var id = await SeedAsync(tenant, true);
        using var response = await SendAsync(HttpMethod.Get, $"/api/v1/media/{id}", Token(tenant, "read"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var url = (await JsonOf(response)).GetProperty("publicUrls").GetProperty("640w").GetString()!;
        Assert.EndsWith($"/api/v1/media/{id}/variants/640w", url);
        using var fetched = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, fetched.StatusCode);
    }

    [Fact]
    public async Task Error_bodies_distinguish_missing_token_wrong_tenant_and_missing_scope()
    {
        var tenant = NewTenant();
        var id = await SeedAsync(tenant, false);

        using var anonymous = await SendAsync(HttpMethod.Get, $"/api/v1/media/{id}/variants/640w");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        var body = await JsonOf(anonymous);
        Assert.Equal("unauthenticated", body.GetProperty("error").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("message").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("correlationId").GetString()));

        using var otherTenant = await SendAsync(HttpMethod.Get, $"/api/v1/media/{id}", Token(NewTenant(), "read"));
        Assert.Equal(HttpStatusCode.NotFound, otherTenant.StatusCode);
        Assert.Equal("not_found", (await JsonOf(otherTenant)).GetProperty("error").GetString());

        using var noScope = await SendAsync(HttpMethod.Get, $"/api/v1/media/{id}", Token(tenant, "upload"));
        Assert.Equal(HttpStatusCode.Forbidden, noScope.StatusCode);
        var scopeBody = await JsonOf(noScope);
        Assert.Equal("insufficient_scope", scopeBody.GetProperty("error").GetString());
        Assert.Contains(scopeBody.GetProperty("requiredScopes").EnumerateArray().Select(x => x.GetString()), x => x == "read");

        using var unknownRoute = await SendAsync(HttpMethod.Get, "/api/v1/does-not-exist");
        Assert.Equal(HttpStatusCode.NotFound, unknownRoute.StatusCode);
        Assert.Equal("not_found", (await JsonOf(unknownRoute)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Audio_is_served_inline()
    {
        var id = await SeedAsync(NewTenant(), true, "audio", "audio/mpeg", MediaType.Audio);
        using var response = await SendAsync(HttpMethod.Get, $"/api/v1/media/{id}/variants/audio");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("inline", response.Content.Headers.ContentDisposition?.DispositionType);
    }

    private async Task<Guid> SeedHlsAsync(string tenant)
    {
        var id = Guid.NewGuid();
        var storage = factory.Services.GetRequiredService<IObjectStorage>();
        var master = System.Text.Encoding.UTF8.GetBytes("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=800000,RESOLUTION=640x360\n360p/index.m3u8\n");
        var rendition = System.Text.Encoding.UTF8.GetBytes("#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXTINF:2.0,\nsegment-00000.ts\n#EXT-X-ENDLIST\n");
        var segment = new byte[188 * 4];
        await storage.PutAsync($"hls/{id:N}/master.m3u8", new MemoryStream(master), "application/vnd.apple.mpegurl", default);
        await storage.PutAsync($"hls/{id:N}/360p/index.m3u8", new MemoryStream(rendition), "application/vnd.apple.mpegurl", default);
        await storage.PutAsync($"hls/{id:N}/360p/segment-00000.ts", new MemoryStream(segment), "video/mp2t", default);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        db.MediaAssets.Add(new MediaAsset { Id = id, TenantId = tenant, OwnerId = "owner-a", OriginalFileName = "v.mp4", DetectedMimeType = "video/mp4", MediaType = MediaType.Video, ProcessingStatus = ProcessingStatus.Completed, ModerationState = ModerationState.Approved, IsPublic = false, StorageProvider = "local", OriginalStorageKey = $"seed/{id:N}/v.mp4", HlsMasterStorageKey = $"hls/{id:N}/master.m3u8", FileSize = 1 });
        db.MediaVariants.Add(new MediaVariant { MediaAssetId = id, Name = "hls-master", ContentType = "application/vnd.apple.mpegurl", Size = master.Length, StorageKey = $"hls/{id:N}/master.m3u8" });
        db.MediaVariants.Add(new MediaVariant { MediaAssetId = id, Name = "hls-360p", ContentType = "application/vnd.apple.mpegurl", Size = rendition.Length, StorageKey = $"hls/{id:N}/360p/index.m3u8" });
        await db.SaveChangesAsync();
        return id;
    }

    private static string FirstUriLine(string playlist) => playlist.Split('\n', StringSplitOptions.RemoveEmptyEntries).First(x => !x.StartsWith('#')).Trim();

    [Fact]
    public async Task Hls_link_resolves_relative_playlist_urls_under_the_signed_path()
    {
        var tenant = NewTenant();
        var id = await SeedHlsAsync(tenant);

        using var anonymousPrivate = await SendAsync(HttpMethod.Get, $"/api/v1/media/{id}/hls/master.m3u8");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousPrivate.StatusCode);

        using var link = await SendAsync(HttpMethod.Get, $"/api/v1/media/{id}/hls-link", Token(tenant, "read"));
        Assert.Equal(HttpStatusCode.OK, link.StatusCode);
        var json = await JsonOf(link);
        var expires = json.GetProperty("expiresAt").GetDateTimeOffset();
        Assert.Equal(0, expires.Minute);
        Assert.Equal(0, expires.Second);
        Assert.InRange(expires - DateTimeOffset.UtcNow, TimeSpan.FromMinutes(29), TimeSpan.FromMinutes(91));

        var masterUri = new Uri(client.BaseAddress!, json.GetProperty("url").GetString()!);
        Assert.StartsWith($"/api/v1/media/{id}/hls/s/", masterUri.AbsolutePath);
        using var master = await client.GetAsync(masterUri);
        Assert.Equal(HttpStatusCode.OK, master.StatusCode);
        var renditionUri = new Uri(masterUri, FirstUriLine(await master.Content.ReadAsStringAsync()));
        Assert.StartsWith($"/api/v1/media/{id}/hls/s/", renditionUri.AbsolutePath);
        Assert.EndsWith("/360p/index.m3u8", renditionUri.AbsolutePath);

        using var rendition = await client.GetAsync(renditionUri);
        Assert.Equal(HttpStatusCode.OK, rendition.StatusCode);
        var segmentUri = new Uri(renditionUri, FirstUriLine(await rendition.Content.ReadAsStringAsync()));
        Assert.EndsWith("/360p/segment-00000.ts", segmentUri.AbsolutePath);
        using var segment = await client.GetAsync(segmentUri);
        Assert.Equal(HttpStatusCode.OK, segment.StatusCode);
        Assert.Equal("video/mp2t", segment.Content.Headers.ContentType?.MediaType);
        Assert.Equal(188 * 4, (await segment.Content.ReadAsByteArrayAsync()).Length);

        using var head = await SendAsync(HttpMethod.Head, masterUri.PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Hls_signed_path_rejects_tampered_and_expired_links()
    {
        var tenant = NewTenant();
        var id = await SeedHlsAsync(tenant);
        var secret = factory.Services.GetRequiredService<IConfiguration>()["Delivery:SigningSecret"]!;
        var future = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        using var tampered = await SendAsync(HttpMethod.Get, $"/api/v1/media/{id}/hls/s/{future}-{new string('0', 64)}/master.m3u8");
        Assert.Equal(HttpStatusCode.Unauthorized, tampered.StatusCode);
        Assert.Equal("invalid_signature", (await JsonOf(tampered)).GetProperty("error").GetString());

        var past = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds();
        using var expired = await SendAsync(HttpMethod.Get, $"/api/v1/media/{id}/hls/s/{past}-{HlsLinks.Sign(secret, id, past)}/master.m3u8");
        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
        Assert.Equal("link_expired", (await JsonOf(expired)).GetProperty("error").GetString());

        var otherId = Guid.NewGuid();
        using var wrongMedia = await SendAsync(HttpMethod.Get, $"/api/v1/media/{otherId}/hls/s/{future}-{HlsLinks.Sign(secret, id, future)}/master.m3u8");
        Assert.Equal(HttpStatusCode.Unauthorized, wrongMedia.StatusCode);
    }

    [Fact]
    public async Task Hls_link_endpoint_checks_authentication_tenant_and_maximum_lifetime()
    {
        var tenant = NewTenant();
        var id = await SeedHlsAsync(tenant);
        using var anonymous = await SendAsync(HttpMethod.Get, $"/api/v1/media/{id}/hls-link");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var otherTenant = await SendAsync(HttpMethod.Get, $"/api/v1/media/{id}/hls-link", Token(NewTenant(), "read"));
        Assert.Equal(HttpStatusCode.NotFound, otherTenant.StatusCode);
        using var capped = await SendAsync(HttpMethod.Get, $"/api/v1/media/{id}/hls-link?seconds=999999", Token(tenant, "read"));
        Assert.Equal(HttpStatusCode.OK, capped.StatusCode);
        Assert.True((await JsonOf(capped)).GetProperty("expiresAt").GetDateTimeOffset() - DateTimeOffset.UtcNow <= TimeSpan.FromHours(7));
    }

    [Theory]
    [InlineData("usr_0123456789abcdef0123456789abcdef", "biz_0123456789abcdef0123456789abcdef", true)]
    [InlineData("usr_0123456789abcdef0123456789abcdef", "usr_0123456789abcdef0123456789abcdef", true)]
    [InlineData("service", "biz_0123456789abcdef0123456789abcdef", true)]
    [InlineData("usr_0123456789abcdef0123456789abcdef", "biz_0123456789ABCDEF0123456789abcdef", false)]
    [InlineData("usr_0123456789abcdef0123456789abcdef", "biz_0123456789abcdef0123456789abcde", false)]
    [InlineData("usr_0123456789abcdef0123456789abcdef", "biz_0123456789abcdef0123456789abcdef0", false)]
    [InlineData("usr_0123456789abcdef0123456789abcdef", "org_0123456789abcdef0123456789abcdef", false)]
    [InlineData("usr_0123456789abcdef0123456789abcdef", "b:3f2504e0-4f89-11d3-9a0c-0305e82c3301", false)]
    [InlineData("b:3f2504e0-4f89-11d3-9a0c-0305e82c3301", "biz_0123456789abcdef0123456789abcdef", false)]
    [InlineData("someone", "biz_0123456789abcdef0123456789abcdef", false)]
    public void Strict_mode_validates_the_tenant_claim_and_user_subjects(string sub, string tenant, bool accepted)
    {
        var token = MabizMediaUploadTokenIssuer.Create(sub, tenant, Key, "i", "a", 1000, ["image/png"], ["read"]);
        var options = new UploadAuthOptions { Issuer = "i", Audience = "a", TenantIdPattern = "mabiz-strict" };
        Assert.Equal(accepted, UploadTokenIdentity.ValidateTokenForTests(token, Key, options, out _, out _, out _));
    }

    private static IConfiguration ProductionConfig(string? pattern)
    {
        var values = new Dictionary<string, string?>
        {
            ["ConnectionStrings:MediaDb"] = "Host=localhost;Database=media;Username=media;Password=prod-database-password",
            ["Media:Auth:UploadTokenSigningKey"] = "production-upload-signing-key-32-characters",
            ["Media:Auth:Issuer"] = "production-issuer",
            ["Media:Auth:Audience"] = "production-audience",
            ["Delivery:SigningSecret"] = "production-delivery-signing-secret-32-characters",
            ["Metrics:AccessKey"] = "production-metrics-access-key-32-characters",
            ["Storage:Provider"] = "local"
        };
        if (pattern is not null) values["Media:Auth:TenantIdPattern"] = pattern;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    [Fact]
    public void Production_refuses_to_start_unless_the_tenant_mode_is_strict()
    {
        Assert.Throws<InvalidOperationException>(() => ProductionConfiguration.Validate(ProductionConfig(null), "Production"));
        Assert.Throws<InvalidOperationException>(() => ProductionConfiguration.Validate(ProductionConfig("permissive-ascii"), "Production"));
        ProductionConfiguration.Validate(ProductionConfig("mabiz-strict"), "Production");
        Assert.Throws<InvalidOperationException>(() => ProductionConfiguration.Validate(ProductionConfig("misspelled"), "Development"));
    }

    [Fact]
    public async Task Sample_issuer_service_token_can_create_an_upload_for_every_allowed_type()
    {
        foreach (var type in MabizMediaUploadTokenIssuer.AllowedTypes)
        {
            var token = MabizMediaUploadTokenIssuer.CreateServiceToken(NewTenant(), ["upload"], Key, Issuer, Audience);
            using var response = await SendAsync(HttpMethod.Post, "/api/v1/media/uploads", token, new { fileName = "file.bin", length = 1, contentType = type });
            Assert.True(response.StatusCode == HttpStatusCode.Created, type + " returned " + (int)response.StatusCode);
        }
    }

    [Fact]
    public async Task Cdn_purge_posts_public_urls_to_cloudflare_and_retries_after_a_failure()
    {
        var captured = new List<(string Path, string Auth, string Body)>();
        var status = 200;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var fake = builder.Build();
        fake.MapPost("/zones/{zone}/purge_cache", async (HttpRequest request) =>
        {
            using var reader = new StreamReader(request.Body);
            captured.Add((request.Path.Value!, request.Headers.Authorization.ToString(), await reader.ReadToEndAsync()));
            return status == 200 ? Results.Json(new { success = true }) : Results.StatusCode(status);
        });
        await fake.StartAsync();
        CdnPurge.Enabled = true;
        try
        {
            var tenant = NewTenant();
            var id = await SeedAsync(tenant, true);
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
                CdnPurge.Enqueue(db, tenant, id);
                await db.SaveChangesAsync();
            }
            var options = new CdnPurgeOptions { Provider = "Cloudflare", Cloudflare = { ZoneId = "zone1", ApiToken = "token-token-token-token-1", ApiBaseUrl = fake.Urls.First() } };
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Delivery:PublicBaseUrl"] = "https://cdn.example.com" }).Build();
            var worker = new CdnPurgeWorker(factory.Services.GetRequiredService<IServiceScopeFactory>(), factory.Services.GetRequiredService<IObjectStorage>(), Options.Create(options), config, NullLogger<CdnPurgeWorker>.Instance);

            await worker.ProcessAsync(options, default);
            var call = Assert.Single(captured.Where(x => x.Body.Contains(id.ToString())));
            Assert.Equal("/zones/zone1/purge_cache", call.Path);
            Assert.Equal("Bearer token-token-token-token-1", call.Auth);
            Assert.Contains($"https://cdn.example.com/api/v1/media/{id}/variants/640w", call.Body);
            await using (var check = factory.Services.CreateAsyncScope())
            {
                var item = await check.ServiceProvider.GetRequiredService<MediaDb>().OutboxEvents.SingleAsync(x => x.EventType == "cdn-purge" && x.TenantId == tenant);
                Assert.True(item.Delivered);
            }

            status = 500;
            var failingTenant = NewTenant();
            var failingId = await SeedAsync(failingTenant, true);
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
                CdnPurge.Enqueue(db, failingTenant, failingId);
                await db.SaveChangesAsync();
            }
            await worker.ProcessAsync(options, default);
            await using var verify = factory.Services.CreateAsyncScope();
            var failed = await verify.ServiceProvider.GetRequiredService<MediaDb>().OutboxEvents.SingleAsync(x => x.EventType == "cdn-purge" && x.TenantId == failingTenant);
            Assert.False(failed.Delivered);
            Assert.Equal(1, failed.Attempts);
            Assert.NotNull(failed.NextAttemptAt);
        }
        finally
        {
            CdnPurge.Enabled = false;
            await fake.StopAsync();
        }
    }

    [MinioFact]
    public async Task S3_range_stream_reads_only_the_requested_bytes_and_reports_missing_objects()
    {
        var options = new StorageOptions { Provider = "s3", Bucket = "range-" + Guid.NewGuid().ToString("N")[..8], Endpoint = Environment.GetEnvironmentVariable("MINIO_TEST_ENDPOINT")!.Replace("http://", "").Replace("https://", ""), AccessKey = Environment.GetEnvironmentVariable("MINIO_TEST_ACCESS_KEY")!, SecretKey = Environment.GetEnvironmentVariable("MINIO_TEST_SECRET_KEY")!, UseSsl = false, ReadBlockBytes = 256 * 1024 };
        var storage = new S3ObjectStorage(Options.Create(options));
        var data = new byte[3 * 1024 * 1024 + 123];
        new Random(5).NextBytes(data);
        await storage.PutAsync("range/data.bin", new MemoryStream(data), "application/octet-stream", default);

        await using var stream = await storage.OpenReadAsync("range/data.bin", default);
        Assert.Equal(data.Length, stream.Length);
        async Task<byte[]> ReadAsync(long position, int count)
        {
            stream.Seek(position, SeekOrigin.Begin);
            var buffer = new byte[count];
            var read = 0;
            while (read < count) { var n = await stream.ReadAsync(buffer.AsMemory(read)); if (n == 0) break; read += n; }
            return buffer[..read];
        }
        Assert.Equal(data.AsSpan(2_000_000, 100_000).ToArray(), await ReadAsync(2_000_000, 100_000));
        Assert.Equal(data.AsSpan(10, 1000).ToArray(), await ReadAsync(10, 1000));
        Assert.Equal(data.AsSpan(data.Length - 50, 50).ToArray(), await ReadAsync(data.Length - 50, 200));

        var error = await Assert.ThrowsAnyAsync<Exception>(async () => await storage.OpenReadAsync("range/missing.bin", default));
        Assert.True(StorageObjectNotFound.IsMissing(error));
    }
}