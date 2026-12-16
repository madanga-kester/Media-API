using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using Media.Application;
using Media.Domain;
using Media.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Media.IntegrationTests;

public sealed class Round9EditValidationIntegrationTests : IClassFixture<MediaApiFactory>
{
    private const string Key = "integration-test-signing-key-at-least-32-chars";
    private readonly MediaApiFactory factory;

    public Round9EditValidationIntegrationTests(MediaApiFactory factory) => this.factory = factory;

    [Fact]
    public async Task Valid_image_overlay_and_audio_mix_are_accepted_and_unsupported_field_is_rejected()
    {
        var tenant = "round9-edit-" + Guid.NewGuid().ToString("N");
        var source = await SeedAsync(tenant, MediaType.Video, "video/mp4", 5);
        var sticker = await SeedAsync(tenant, MediaType.Image, "image/png", null);
        var music = await SeedAsync(tenant, MediaType.Audio, "audio/mpeg", null);
        using var client = factory.CreateClient();

        using var accepted = await PostAsync(client, tenant, source, new
        {
            trim = new { startSeconds = 0, durationSeconds = 1 },
            overlays = new[] { new { type = "image", mediaId = sticker, x = .1, y = .1, scale = .2, rotation = 0, startMs = 0, endMs = 1000 } },
            audio = new { keepOriginal = false, tracks = new[] { new { mediaId = music, role = "music", volume = 1, startOffsetMs = 0, trimStartMs = 0, trimEndMs = 1000, fadeInMs = 0, fadeOutMs = 0 } } }
        });
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);

        using var rejected = await PostAsync(client, tenant, source, new { futureFilter = new { value = 1 } });
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Contains("unsupported_edit_field", await rejected.Content.ReadAsStringAsync());
    }

    private async Task<Guid> SeedAsync(string tenant, MediaType type, string mime, double? duration)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDb>();
        var asset = new MediaAsset
        {
            TenantId = tenant,
            OwnerId = "round9-owner",
            OriginalFileName = type.ToString().ToLowerInvariant() + ".bin",
            DetectedMimeType = mime,
            MediaType = type,
            ProcessingStatus = ProcessingStatus.Completed,
            ModerationState = ModerationState.Approved,
            DurationSeconds = duration,
            FileSize = 100,
            OriginalStorageKey = "round9-" + Guid.NewGuid().ToString("N")
        };
        db.MediaAssets.Add(asset);
        if (type == MediaType.Video) db.StoreQuotas.Add(new StoreQuota { TenantId = tenant, MaxBytes = 1000000, MaxFiles = 100 });
        await db.SaveChangesAsync();
        return asset.Id;
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string tenant, Guid source, object edits)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/media/edits")
        {
            Content = JsonContent.Create(new { sourceMediaId = source, preview = false, edits })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(tenant));
        return await client.SendAsync(request);
    }

    private static string Token(string tenant)
    {
        var now = DateTime.UtcNow;
        var claims = new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, "round9-owner"),
            new Claim("biz", tenant),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
            new Claim("scope", "edit"),
            new Claim("scope", "read"),
            new Claim("scope", "manage"),
            new Claim("types", "video/mp4"),
            new Claim("maxBytes", "1000000"),
            new Claim(JwtRegisteredClaimNames.Iat, new DateTimeOffset(now).ToUnixTimeSeconds().ToString())
        };
        var credentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)), SecurityAlgorithms.HmacSha256);
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken("integration-issuer", "integration-audience", claims, now, now.AddMinutes(10), credentials));
    }
}
