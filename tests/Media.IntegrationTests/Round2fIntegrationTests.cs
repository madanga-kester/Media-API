using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Media.Application;
using Media.Domain;
using Media.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

[Collection("Round2eSharedResources")]
public sealed class Round2fIntegrationTests
{
    [Fact]
    public async Task Cursor_page_remains_stable_when_new_media_is_inserted()
    {
        using var factory = new Round2fApiFactory();
        var tenant = "round2f-cursor-" + Guid.NewGuid().ToString("N");
        var ids = await SeedAssetsAsync(factory, tenant, 3);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token(tenant));
        var first = await client.GetFromJsonAsync<JsonElement>("/api/v1/media?page=1&pageSize=2");
        var cursor = first.GetProperty("nextCursor").GetString();
        Assert.False(string.IsNullOrWhiteSpace(cursor));
        var firstIds = first.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("id").GetGuid()).ToHashSet();
        await SeedAssetsAsync(factory, tenant, 1);
        var second = await client.GetFromJsonAsync<JsonElement>($"/api/v1/media?page=1&pageSize=2&cursor={Uri.EscapeDataString(cursor!)}");
        var secondIds = second.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("id").GetGuid()).ToList();
        Assert.NotEmpty(secondIds);
        Assert.DoesNotContain(secondIds, firstIds.Contains);
        Assert.Equal(4, await CountAssetsAsync(factory, tenant));
    }

    [Fact]
    public async Task Two_dispatchers_deliver_each_ready_failed_and_deleted_event_once()
    {
        using var factory = new Round2fApiFactory();
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var tenant = "round2f-events-" + Guid.NewGuid().ToString("N");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
            db.OutboxEvents.AddRange(
                new OutboxEvent { EventType = "media-ready", TenantId = tenant, PayloadJson = JsonSerializer.Serialize(new { id = ids[0] }) },
                new OutboxEvent { EventType = "processing-failed", TenantId = tenant, PayloadJson = JsonSerializer.Serialize(new { id = ids[1], error = "processing_failed" }) },
                new OutboxEvent { EventType = "media-deleted", TenantId = tenant, PayloadJson = JsonSerializer.Serialize(new { id = ids[2] }) });
            await db.SaveChangesAsync();
        }
        var receiver = new OkReceiver();
        using var first = CreateDispatcher(factory, receiver);
        using var second = CreateDispatcher(factory, receiver);
        using var cts = new CancellationTokenSource();
        await first.StartAsync(cts.Token);
        await second.StartAsync(cts.Token);
        try
        {
            List<string> TargetBodies() => receiver.Bodies.Where(x => ids.Any(id => x.Contains(id.ToString(), StringComparison.OrdinalIgnoreCase))).ToList();
            for (var i = 0; i < 80 && TargetBodies().Count < 3; i++) await Task.Delay(250);
            var targetBodies = TargetBodies();
            Assert.Equal(3, targetBodies.Count);
            Assert.Equal(3, targetBodies.Distinct(StringComparer.Ordinal).Count());
            await using var check = factory.Services.CreateAsyncScope();
            Assert.Equal(3, await check.ServiceProvider.GetRequiredService<MediaDb>().OutboxEvents.CountAsync(x => x.TenantId == tenant && x.Delivered));
        }
        finally { cts.Cancel(); await first.StopAsync(CancellationToken.None); await second.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task Webhook_event_is_dead_lettered_at_limit_and_not_delivered_again()
    {
        using var factory = new Round2fApiFactory();
        var tenant = "round2f-dead-" + Guid.NewGuid().ToString("N");
        var payload = JsonSerializer.Serialize(new { id = Guid.NewGuid() });
        await using (var scope = factory.Services.CreateAsyncScope()) { var db = scope.ServiceProvider.GetRequiredService<MediaDb>(); await db.OutboxEvents.Where(x => !x.Delivered && !x.DeadLetter).ExecuteUpdateAsync(update => update.SetProperty(x => x.DeadLetter, true)); db.OutboxEvents.Add(new OutboxEvent { EventType = "media-ready", TenantId = tenant, PayloadJson = payload }); await db.SaveChangesAsync(); }
        var receiver = new FailingReceiver();
        using var dispatcher = CreateFailingDispatcher(factory, receiver);
        using var cts = new CancellationTokenSource();
        await dispatcher.StartAsync(cts.Token);
        try
        {
            var dead = false;
            for (var i = 0; i < 60 && !dead; i++) { await Task.Delay(250); await using var check = factory.Services.CreateAsyncScope(); dead = await check.ServiceProvider.GetRequiredService<MediaDb>().OutboxEvents.AnyAsync(x => x.TenantId == tenant && x.DeadLetter); }
            Assert.True(dead);
            var attempts = receiver.Count;
            await Task.Delay(1000);
            Assert.Equal(attempts, receiver.Count);
            await using var finalCheck = factory.Services.CreateAsyncScope(); var item = await finalCheck.ServiceProvider.GetRequiredService<MediaDb>().OutboxEvents.SingleAsync(x => x.TenantId == tenant); Assert.Equal(2, item.Attempts); Assert.True(item.DeadLetter);
        }
        finally { cts.Cancel(); await dispatcher.StopAsync(CancellationToken.None); }
    }

    static string Token(string tenant) => Mabiz.Api.MediaIntegration.MabizMediaUploadTokenIssuer.Create("round2f-owner", tenant, "integration-test-signing-key-at-least-32-chars", "integration-issuer", "integration-audience", 1000000000, ["image/png"], ["read"]);

    static async Task<List<Guid>> SeedAssetsAsync(MediaApiFactory factory, string tenant, int count)
    {
        var result = new List<Guid>();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        for (var i = 0; i < count; i++) { var asset = new MediaAsset { TenantId = tenant, OwnerId = "round2f-owner", OriginalFileName = "file-" + Guid.NewGuid() + ".png", DetectedMimeType = "image/png", Extension = ".png", FileSize = 1, MediaType = MediaType.Image, OriginalStorageKey = "round2f/" + Guid.NewGuid(), ProcessingStatus = ProcessingStatus.Completed, CreatedAt = DateTimeOffset.UtcNow.AddSeconds(i) }; db.MediaAssets.Add(asset); result.Add(asset.Id); }
        await db.SaveChangesAsync();
        return result;
    }

    static async Task<int> CountAssetsAsync(MediaApiFactory factory, string tenant)
    {
        await using var scope = factory.Services.CreateAsyncScope(); return await scope.ServiceProvider.GetRequiredService<MediaDb>().MediaAssets.CountAsync(x => x.TenantId == tenant);
    }

    static OutboxDispatcher CreateDispatcher(MediaApiFactory factory, OkReceiver receiver)
    {
        var scope = factory.Services.CreateScope();
        var scopes = scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(); var logger = scope.ServiceProvider.GetRequiredService<ILogger<OutboxDispatcher>>(); scope.Dispose();
        return new OutboxDispatcher(scopes, new HttpClient(receiver), Options.Create(new LifecycleOptions { WebhookUrl = "http://round2f.test/hook", WebhookSecret = "round2f-secret", OutboxPollIntervalSeconds = 0.05 }), logger);
    }

    static OutboxDispatcher CreateFailingDispatcher(MediaApiFactory factory, FailingReceiver receiver)
    {
        var scope = factory.Services.CreateScope();
        var scopes = scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(); var logger = scope.ServiceProvider.GetRequiredService<ILogger<OutboxDispatcher>>(); scope.Dispose();
        return new OutboxDispatcher(scopes, new HttpClient(receiver), Options.Create(new LifecycleOptions { WebhookUrl = "http://round2f.test/hook", WebhookSecret = "round2f-secret", WebhookMaxAttempts = 2, WebhookRetryBaseSeconds = 0.01, OutboxPollIntervalSeconds = 0.05 }), logger);
    }

    sealed class OkReceiver : HttpMessageHandler
    {
        readonly object gate = new();
        public List<string> Bodies { get; } = [];
        public int Count { get { lock (gate) return Bodies.Count; } }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) { var body = await request.Content!.ReadAsStringAsync(cancellationToken); lock (gate) Bodies.Add(body); return new HttpResponseMessage(HttpStatusCode.OK); }
    }

    sealed class FailingReceiver : HttpMessageHandler
    {
        int count;
        public int Count => Volatile.Read(ref count);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) { Interlocked.Increment(ref count); return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)); }
    }
}

public sealed class Round2fApiFactory : MediaApiFactory
{
    readonly string root = Path.Combine(Path.GetTempPath(), "mabiz-media-round2f-" + Guid.NewGuid().ToString("N"));
    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder) { base.ConfigureWebHost(builder); builder.UseSetting("Storage:RootPath", root); }
}
