#pragma warning disable CS8600, CS8601, CS8602, CS8603, CS8604
using System.Globalization;
using System.Text.Json;
using Media.Application;
using Media.Infrastructure;
using Media.Domain;
using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.OpenApi;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using System.Threading.RateLimiting;
using System.Text.Json.Serialization;
using Media.Api.Contract;
using Media.Api;

var getAndHead = new[] { "GET", "HEAD" };
var builder = WebApplication.CreateBuilder(args);
ProductionConfiguration.Validate(builder.Configuration, builder.Environment.EnvironmentName);
builder.Services.AddMediaInfrastructure(builder.Configuration, includeWorkers: false);
builder.Services.AddSingleton<MediaReadCache>();
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter<MediaType>());
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter<ModerationState>());
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter<ProcessingStatus>());
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter<ProcessingStepStatus>());
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter<UploadStatus>());
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter<AccountJobStatus>());
});
builder.Services.AddSingleton<OperationalMetrics>();
var corsOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
builder.Services.AddCors(options => options.AddPolicy("configured-origins", policy => { if (corsOrigins.Length > 0) CorsPolicies.Apply(policy, corsOrigins); }));
builder.Services.AddHealthChecks().AddDbContextCheck<MediaDb>("database", tags: ["ready"]).AddCheck<StorageHealthCheck>("storage", tags: ["ready"]).AddCheck<StorageIdentityHealthCheck>("storage_identity", tags: ["ready"]).AddCheck<ClamAvHealthCheck>("clamav", tags: ["ready"]).AddCheck<FfmpegHealthCheck>("ffmpeg", tags: ["ready"]);
builder.Services.AddEndpointsApiExplorer();

builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "Mabiz Media API",
        Version = "v1",
        Description = "Media upload, processing, delivery, moderation, and lifecycle API."
    });

    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "Enter the JWT token only. Swagger will add the Bearer prefix automatically."
    });

    options.AddSecurityRequirement(document => new OpenApiSecurityRequirement
    {
        [new OpenApiSecuritySchemeReference("Bearer", document)] = []
    });

    options.SupportNonNullableReferenceTypes();
    options.UseAllOfToExtendReferenceSchemas();
    options.OperationFilter<ApiContractOperationFilter>();
    options.SchemaFilter<ReadableEnumSchemaFilter>();
    options.SchemaFilter<ResponseRequiredSchemaFilter>();
});

builder.Services.AddAuthentication("MabizFailClosed").AddScheme<AuthenticationSchemeOptions, FailClosedAuthenticationHandler>("MabizFailClosed", _ => { });
builder.Services.AddAuthorization();
	builder.Services.AddRateLimiter(options =>
	{
	    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
	    options.OnRejected = async (context, ct) => { context.HttpContext.Response.Headers.RetryAfter = "60"; await ApiErrors.Error(429, "rate_limit_exceeded").ExecuteAsync(context.HttpContext); };
	    var store = builder.Configuration["RateLimiting:Store"] ?? "Local";
	    options.AddPolicy("upload-session", context => CreateRateLimitPartition(context, "RateLimiting:UploadSessionsPerMinute", 60, store));
	    options.AddPolicy("upload-patch", context => CreateRateLimitPartition(context, "RateLimiting:PatchPerMinute", 240, store));
            options.AddPolicy("account-erase", context => CreateRateLimitPartition(context, "RateLimiting:ErasePerMinute", 2, store));
            options.AddPolicy("account-export", context => CreateRateLimitPartition(context, "RateLimiting:ExportPerMinute", 2, store));
            options.AddPolicy("edit-create", context => CreateRateLimitPartition(context, "Edits:RateLimitPerMinute", 10, store));
	});
var deliverySecret = builder.Configuration["Delivery:SigningSecret"];
if (!builder.Environment.IsDevelopment() && !DeliveryPolicy.IsValidSecret(deliverySecret)) throw new InvalidOperationException("Delivery:SigningSecret must be configured with at least 32 characters outside Development.");
var app = builder.Build();
StorageConfigurationLog.Write(app.Logger, builder.Configuration);
app.UseExceptionHandler(error => error.Run(async context => { var feature = context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>(); var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("GlobalExceptionHandler"); if (feature?.Error is not null) logger.LogWarning("Unhandled request exception correlation_id={CorrelationId} exception_type={ExceptionType}", context.TraceIdentifier, feature.Error.GetType().Name); context.Response.StatusCode = StatusCodes.Status500InternalServerError; await ApiErrors.Error(500, "internal_error").ExecuteAsync(context); }));
app.UseStatusCodePages(async context => await ApiErrors.ForStatus(context.HttpContext.Response.StatusCode).ExecuteAsync(context.HttpContext));
app.UseMiddleware<OperationalMiddleware>();
app.UseCors("configured-origins");
app.Use(async (context, next) => { var allowed = builder.Configuration.GetSection("Delivery:AllowedReferers").Get<string[]>() ?? []; var path = context.Request.Path.Value ?? ""; var publicMedia = path.StartsWith("/api/v1/media/", StringComparison.Ordinal) && !path.Contains("/uploads", StringComparison.Ordinal) && !path.Contains("/moderation", StringComparison.Ordinal) && !path.Contains("/analytics", StringComparison.Ordinal) && !path.Contains("/usage", StringComparison.Ordinal); var signed = context.Request.Query.ContainsKey("signature"); var token = context.Request.Headers.Authorization.Count > 0; var referer = context.Request.Headers.Referer.ToString(); var origin = context.Request.Headers.Origin.ToString(); if (allowed.Length > 0 && publicMedia) context.Response.Headers.Append("Vary", "Referer, Origin"); var missingBoth = string.IsNullOrWhiteSpace(referer) && string.IsNullOrWhiteSpace(origin); var allowMissing = builder.Configuration.GetValue<bool?>("Delivery:AllowMissingReferer") ?? true; if (allowed.Length > 0 && publicMedia && !signed && !token && (missingBoth ? !allowMissing : !allowed.Any(x => referer.StartsWith(x, StringComparison.OrdinalIgnoreCase) || origin.StartsWith(x, StringComparison.OrdinalIgnoreCase)))) { await ApiErrors.Error(403, "referer_not_allowed").ExecuteAsync(context); return; } await next(); });
app.UseAuthentication();
app.UseAuthorization();
app.UseMiddleware<IdempotencyMiddleware>();
app.UseRateLimiter();
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();

    app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint("/swagger/v1/swagger.json", "Mabiz Media API v1");
        options.RoutePrefix = "swagger";
        options.DocumentTitle = "Mabiz Media API";
    });
}
app.MapHealthChecks("/health");
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready"), ResultStatusCodes = { [Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Unhealthy] = StatusCodes.Status503ServiceUnavailable, [Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Degraded] = StatusCodes.Status503ServiceUnavailable } });
app.MapGet("/metrics", async (HttpContext http, OperationalMetrics metrics, MediaDb db, CancellationToken ct) =>
{
    var configured = builder.Configuration["Metrics:AccessKey"];
    if (string.IsNullOrWhiteSpace(configured) || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(configured), Encoding.UTF8.GetBytes(http.Request.Headers["X-Metrics-Key"].ToString()))) return ApiErrors.NotFound();
    var rows = new List<string> { metrics.Render() };
    var activeStorageIdentities = await db.StorageIdentities.AsNoTracking().Where(x => x.LastSeenAt >= DateTimeOffset.UtcNow.AddSeconds(-90)).ToListAsync(ct);
    rows.Add($"mabiz_storage_identity_mismatch {(StorageIdentityRules.HasMismatch(activeStorageIdentities) ? 1 : 0)}");
    foreach (var group in await db.MediaProcessingJobs.AsNoTracking().GroupBy(x => x.Status).Select(x => new { Status = x.Key, Count = x.Count() }).ToListAsync(ct)) rows.Add($"mabiz_processing_jobs{{status=\"{group.Status}\"}} {group.Count}");
    rows.Add($"mabiz_processing_queue_depth {await db.MediaProcessingJobs.AsNoTracking().CountAsync(x => x.Status == ProcessingStatus.Pending, ct)}");
    rows.Add($"mabiz_outbox_pending {await db.OutboxEvents.AsNoTracking().CountAsync(x => !x.Delivered && !x.DeadLetter, ct)}");
    rows.Add($"mabiz_outbox_dead_letter {await db.OutboxEvents.AsNoTracking().CountAsync(x => x.DeadLetter, ct)}");
    foreach (var group in await db.EraseJobs.AsNoTracking().GroupBy(x => x.Status).Select(x => new { Status = x.Key, Count = x.Count() }).ToListAsync(ct)) rows.Add($"mabiz_erase_jobs{{status=\"{group.Status}\"}} {group.Count}");
    foreach (var group in await db.ExportJobs.AsNoTracking().GroupBy(x => x.Status).Select(x => new { Status = x.Key, Count = x.Count() }).ToListAsync(ct)) rows.Add($"mabiz_export_jobs{{status=\"{group.Status}\"}} {group.Count}");
    foreach (var step in await db.MediaProcessingSteps.AsNoTracking().Where(x => x.Status == ProcessingStepStatus.Completed && x.StartedAt != null && x.CompletedAt != null).GroupBy(x => x.Step).Select(x => new { Name = x.Key, Count = x.Count(), Seconds = x.Sum(y => (y.CompletedAt!.Value - y.StartedAt!.Value).TotalSeconds) }).ToListAsync(ct)) rows.Add($"mabiz_processing_step_duration_seconds_sum{{step=\"{step.Name}\"}} {step.Seconds:F3}\nmabiz_processing_step_duration_seconds_count{{step=\"{step.Name}\"}} {step.Count}");
    rows.Add($"mabiz_clamav_failures_total {RuntimeCounters.ClamAvFailures}");
    rows.Add($"mabiz_storage_object_not_found_total {RuntimeCounters.MissingStorageObjects}");
    rows.Add($"mabiz_storage_cleanup_failures_total {RuntimeCounters.StorageCleanupFailures}");
    rows.Add($"mabiz_cdn_purge_failures_total {RuntimeCounters.CdnPurgeFailures}");
    rows.Add($"mabiz_stuck_jobs_recovered_total {RuntimeCounters.RecoveredStuckJobs}");
    foreach (var group in await db.MediaAssets.AsNoTracking().GroupBy(x => x.ModerationState).Select(x => new { State = x.Key, Count = x.Count() }).ToListAsync(ct)) rows.Add($"mabiz_moderation_assets{{state=\"{group.State}\"}} {group.Count}");
    foreach (var group in await db.MediaAssets.AsNoTracking().Where(x => x.ModerationScanVerdict != null).GroupBy(x => x.ModerationScanVerdict).Select(x => new { Verdict = x.Key, Count = x.Count() }).ToListAsync(ct)) rows.Add($"mabiz_moderation_scans{{verdict=\"{group.Verdict}\"}} {group.Count}");
    return Results.Text(string.Join("\n", rows) + "\n", "text/plain; version=0.0.4; charset=utf-8");
}).ExcludeFromDescription();

app.MapGet("/api/v1/media", async ([AsParameters] MediaListQuery query, MediaDb db, IRequestIdentity identity, IMediaAuthorization auth, IMemoryCache cache, MediaReadCache readCache, HttpContext http, IConfiguration config, CancellationToken ct) => await ListMediaAsync(query, db, identity, auth, cache, readCache, http, config["Delivery:PublicBaseUrl"], ct));

app.MapGet("/api/v1/media/search", async ([AsParameters] MediaListQuery query, MediaDb db, IRequestIdentity identity, IMediaAuthorization auth, IMemoryCache cache, MediaReadCache readCache, HttpContext http, IConfiguration config, CancellationToken ct) => await ListMediaAsync(query, db, identity, auth, cache, readCache, http, config["Delivery:PublicBaseUrl"], ct));

async Task<IResult> ListMediaAsync(MediaListQuery query, MediaDb db, IRequestIdentity identity, IMediaAuthorization auth, IMemoryCache cache, MediaReadCache readCache, HttpContext http, string? publicBaseUrl, CancellationToken ct)
{
    if (identity.OwnerId is null || identity.TenantId is null) return ApiErrors.Unauthenticated();
    if (ApiAuth.RequireAny(identity, "read", "manage") is { } denied) return denied;
    if (query.Page < 1 || query.PageSize is < 1 or > 100) return ApiErrors.BadRequest("invalid_pagination");
    var filtered = ApplyMediaFilters(db.MediaAssets.AsNoTracking().Where(x => x.TenantId == identity.TenantId && !x.IsDeleted && (x.ExpiresAt == null || x.ExpiresAt > DateTimeOffset.UtcNow)), query);
    if (query.CollectionId is not null) filtered = filtered.Where(x => db.MediaCollectionItems.Any(i => i.CollectionId == query.CollectionId && i.MediaId == x.Id && i.Collection!.TenantId == identity.TenantId));
    filtered = query.ModerationState is null ? filtered.Where(x => x.ModerationState == ModerationState.Approved) : filtered.Where(x => x.ModerationState == query.ModerationState);
    var countKey = "media-count:" + identity.TenantId + ":" + readCache.Version(identity.TenantId) + ":" + System.Text.Json.JsonSerializer.Serialize(query with { Cursor = null });
    var total = await readCache.GetCountAsync(cache, countKey, () => filtered.CountAsync(ct), ct);
    var ordered = ApplyMediaSort(filtered, query.Sort);
    if (!string.IsNullOrWhiteSpace(query.Cursor) && TryDecodeCursor(query.Cursor, out var cursorCreated, out var cursorId))
        ordered = query.Sort?.Equals("created_asc", StringComparison.OrdinalIgnoreCase) == true
            ? ordered.Where(x => x.CreatedAt > cursorCreated || (x.CreatedAt == cursorCreated && x.Id.CompareTo(cursorId) > 0)).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
            : ordered.Where(x => x.CreatedAt < cursorCreated || (x.CreatedAt == cursorCreated && x.Id.CompareTo(cursorId) < 0)).OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id);
    var assets = await ordered.Include(x => x.Variants).Include(x => x.ProcessingSteps).Skip(string.IsNullOrWhiteSpace(query.Cursor) ? (query.Page - 1) * query.PageSize : 0).Take(query.PageSize + 1).ToListAsync(ct);
    var hasNext = assets.Count > query.PageSize;
    if (hasNext) assets.RemoveAt(assets.Count - 1);
    var authorized = new List<MediaDto>(assets.Count);
    foreach (var asset in assets) if (await auth.CanAccessAsync(asset, identity.OwnerId, identity.TenantId, ct)) authorized.Add(ToMediaDto(asset, publicBaseUrl));
    var nextCursor = hasNext && assets.Count > 0 ? EncodeCursor(assets[^1].CreatedAt, assets[^1].Id) : null;
    return Results.Ok(new MediaPage(authorized, query.Page, query.PageSize, total, (int)Math.Ceiling(total / (double)query.PageSize), nextCursor));
}

app.MapPost("/api/v1/media/lookup", async (MediaLookupRequest request, MediaDb db, IRequestIdentity identity, CancellationToken ct) =>
{
    if (ApiAuth.RequireAny(identity, "read", "manage") is { } denied) return denied;
    if (request.MediaIds is null || request.MediaIds.Count > 200) return ApiErrors.BadRequest("invalid_batch");
    var ids = request.MediaIds.Distinct().ToArray();
    var assetQuery = db.MediaAssets.AsNoTracking().Where(x => ids.Contains(x.Id) && x.TenantId == identity.TenantId && (x.ExpiresAt == null || x.ExpiresAt > DateTimeOffset.UtcNow));
    assetQuery = request.ModerationState is null ? assetQuery.Where(x => x.ModerationState == ModerationState.Approved) : assetQuery.Where(x => x.ModerationState == request.ModerationState);
    var assets = await assetQuery.ToDictionaryAsync(x => x.Id, ct);
    var result = ids.Select(id => assets.TryGetValue(id, out var asset)
        ? new MediaLookupItem(id, true, !asset.IsDeleted, asset.IsDeleted ? null : asset.ProcessingStatus, asset.IsDeleted ? null : asset.MediaType, asset.ModerationState)
        : new MediaLookupItem(id, false, false, null, null)).ToList();
    return Results.Ok(result);
});

app.MapGet("/api/v1/media/{id:guid}/similar", async (Guid id, int? maxDistance, int? limit, MediaDb db, IRequestIdentity identity, CancellationToken ct) =>
{
    if (ApiAuth.RequireAny(identity, "read", "manage") is { } denied) return denied;
    var source = await db.MediaAssets.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.TenantId == identity.TenantId && !x.IsDeleted, ct);
    if (source?.PerceptualHash is null) return source is null ? ApiErrors.NotFound() : Results.Ok(Array.Empty<object>());
    var distance = Math.Clamp(maxDistance ?? 8, 0, 64); var take = Math.Clamp(limit ?? 25, 1, 100);
    var rows = await db.MediaAssets.AsNoTracking().Where(x => x.Id != id && x.TenantId == identity.TenantId && !x.IsDeleted && x.PerceptualHash != null && x.ProcessingStatus == ProcessingStatus.Completed).Take(1000).ToListAsync(ct);
    var result = rows.Select(x => new { asset = x, distance = HammingDistance(source.PerceptualHash!, x.PerceptualHash!) }).Where(x => x.distance <= distance).OrderBy(x => x.distance).ThenByDescending(x => x.asset.CreatedAt).Take(take).Select(x => new { id = x.asset.Id, distance = x.distance, moderationState = x.asset.ModerationState }).ToList();
    return Results.Ok(result);
});

app.MapGet("/api/v1/media/summary", async (MediaDb db, IRequestIdentity identity, IMemoryCache cache, MediaReadCache readCache, CancellationToken ct) =>
{
    if (ApiAuth.RequireAny(identity, "read", "manage") is { } denied) return denied;
    var key = "media-summary:" + identity.TenantId + ":" + readCache.Version(identity.TenantId);
    var rows = await cache.GetOrCreateAsync(key, entry => { entry.AbsoluteExpirationRelativeToNow = readCache.CountTtl; return db.MediaAssets.AsNoTracking().Where(x => x.TenantId == identity.TenantId && !x.IsDeleted).GroupBy(x => new { x.MediaType, x.ProcessingStatus }).Select(g => new { type = g.Key.MediaType, status = g.Key.ProcessingStatus, count = g.Count() }).ToListAsync(ct); }) ?? [];
    return Results.Ok(new { counts = rows });
});

app.MapGet("/api/v1/media/moderation", async (ModerationState? state, int? page, int? pageSize, MediaDb db, IRequestIdentity identity, CancellationToken ct) =>
{
    if (ApiAuth.Require(identity, "moderate") is { } denied) return denied;
    var currentPage = Math.Max(1, page ?? 1); var size = Math.Clamp(pageSize ?? 50, 1, 100);
    var query = db.MediaAssets.AsNoTracking().Where(x => x.TenantId == identity.TenantId && !x.IsDeleted && x.ModerationState != ModerationState.Approved);
    if (state is not null) query = query.Where(x => x.ModerationState == state);
    var total = await query.CountAsync(ct);
    var items = await query.OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).Skip((currentPage - 1) * size).Take(size).Select(x => new { x.Id, x.OriginalFileName, x.ModerationState, x.ModerationReason, x.ModeratedAt, x.ModeratedBy, x.CreatedAt }).ToListAsync(ct);
    return Results.Ok(new { items, page = currentPage, pageSize = size, totalCount = total });
});

app.MapGet("/api/v1/media/{id:guid}/moderation", async (Guid id, MediaDb db, IRequestIdentity identity, CancellationToken ct) =>
{
    if (ApiAuth.Require(identity, "moderate") is { } denied) return denied;
    var asset = await db.MediaAssets.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.TenantId == identity.TenantId, ct);
    if (asset is null) return ApiErrors.NotFound();
    var history = await db.MediaModerationEvents.AsNoTracking().Where(x => x.MediaAssetId == id && x.TenantId == identity.TenantId).OrderBy(x => x.CreatedAt).ToListAsync(ct);
    var scores = await db.MediaModerationScores.AsNoTracking().Where(x => x.MediaAssetId == id).OrderBy(x => x.Source).ThenBy(x => x.Category).Select(x => new { source = x.Source, category = x.Category, score = x.Score, risky = x.Risky, scannedAt = x.ScannedAt }).ToListAsync(ct);
    return Results.Ok(new { asset.Id, asset.ModerationState, asset.ModerationReason, asset.ModeratedAt, asset.ModeratedBy, history, scanVerdict = asset.ModerationScanVerdict, scannedAt = asset.ModerationScannedAt, scores });
});

app.MapPost("/api/v1/media/{id:guid}/moderation/approve", async (Guid id, ModerationActionRequest? request, MediaDb db, IRequestIdentity identity, CancellationToken ct) => await UpdateModerationAsync(id, ModerationState.Approved, request, db, identity, ct));
app.MapPost("/api/v1/media/{id:guid}/moderation/block", async (Guid id, ModerationActionRequest? request, MediaDb db, IRequestIdentity identity, CancellationToken ct) => await UpdateModerationAsync(id, ModerationState.Blocked, request, db, identity, ct));
app.MapPost("/api/v1/media/{id:guid}/moderation/hold", async (Guid id, ModerationActionRequest? request, MediaDb db, IRequestIdentity identity, CancellationToken ct) => await UpdateModerationAsync(id, ModerationState.PendingReview, request, db, identity, ct));
app.MapPost("/api/v1/media/{id:guid}/moderation/takedown", async (Guid id, JsonElement body, MediaDb db, IRequestIdentity identity, CancellationToken ct) => await LegalNoticeAsync(id, body, ModerationState.Blocked, "copyright_takedown", "media-takedown", db, identity, ct));
app.MapPost("/api/v1/media/{id:guid}/moderation/counter-notice", async (Guid id, JsonElement body, MediaDb db, IRequestIdentity identity, CancellationToken ct) => await LegalNoticeAsync(id, body, ModerationState.PendingReview, "counter_notice", "media-counter-notice", db, identity, ct));

app.MapPost("/api/v1/media/uploads", async (CreateUploadRequest request, MediaService service, IRequestIdentity identity, CancellationToken ct) =>
{
    if (ApiAuth.Require(identity, "upload") is { } denied) return denied;
    try { var session = await service.CreateUploadAsync(request, ct); return Results.Created($"/api/v1/media/uploads/{session.Id}", new { session.Id, session.ExpectedLength, session.Offset, session.Status, session.ExpiresAt }); }
    catch (QuotaExceededException) { return ApiErrors.Error(413, "quota_exceeded"); }
    catch (UnauthorizedAccessException ex) { return ApiErrors.FromUnauthorized(ex, ApiErrors.InsufficientScope("upload")); }
    catch (InvalidOperationException) { return ApiErrors.BadRequest("invalid_upload_request"); }
}).RequireRateLimiting("upload-session");

app.MapPost("/api/v1/media/uploads/presigned", async (PresignedUploadRequest request, MediaService service, IPresignedUploadStorage presigned, IMultipartUploadStorage multipart, MediaDb db, IRequestIdentity identity, IOptions<StorageOptions> storageOptions, CancellationToken ct) =>
{
    var options = storageOptions.Value;
    var multipartMode = request.Length > options.MultipartThresholdBytes;
    if (!string.Equals(options.Provider, "s3", StringComparison.OrdinalIgnoreCase)) return ApiErrors.Error(501, multipartMode ? "multipart_upload_requires_s3" : "presigned_upload_requires_s3");
    if (ApiAuth.Require(identity, "upload") is { } denied) return denied;
    if (request.Parts is < 1 or > 10000) return ApiErrors.BadRequest("invalid_parts");
    var partSize = Math.Max(5L * 1024 * 1024, options.MultipartPartSizeBytes);
    var partCount = multipartMode ? (int)Math.Min(int.MaxValue, (request.Length + partSize - 1) / partSize) : 0;
    if (multipartMode && partCount > 10000) return ApiErrors.BadRequest("multipart_part_limit_exceeded");
    try
    {
        var session = await service.CreateUploadAsync(new CreateUploadRequest(request.FileName, request.Length, request.ContentType, null, null, request.ExpiresAt, request.ExpiresInSeconds, request.FocalX, request.FocalY, request.ApplyWatermark, request.IsPublic, request.AltText, request.Title, request.Tags), ct);
        if (multipartMode)
        {
            string? multipartId = null;
            try
            {
                multipartId = await multipart.InitiateMultipartAsync(session.TempKey, request.ContentType ?? "application/octet-stream", ct);
                session.MultipartUploadId = multipartId; await db.SaveChangesAsync(ct);
                var lifetime = TimeSpan.FromMinutes(Math.Clamp(options.MultipartUrlExpiryMinutes, 1, 10080));
                var urls = await multipart.CreatePresignedPartsAsync(session.TempKey, multipartId, partCount, lifetime, ct);
                return Results.Created($"/api/v1/media/uploads/{session.Id}", new { uploadId = session.Id, multipartUploadId = multipartId, partSizeBytes = partSize, parts = urls, expiresInSeconds = (int)lifetime.TotalSeconds, completeUrl = $"/api/v1/media/uploads/{session.Id}/presigned/complete" });
            }
            catch
            {
                if (multipartId is not null) try { await multipart.AbortMultipartAsync(session.TempKey, multipartId, CancellationToken.None); } catch { }
                try { await service.CancelAsync(session.Id, identity.OwnerId, identity.TenantId, CancellationToken.None); } catch { }
                throw;
            }
        }
        try
        {
            var url = await presigned.CreatePresignedPutAsync(session.TempKey, request.ContentType ?? "application/octet-stream", TimeSpan.FromMinutes(15), ct);
            return Results.Created($"/api/v1/media/uploads/{session.Id}", new { uploadId = session.Id, partNumber = 1, url, method = "PUT", expiresInSeconds = 900, completeUrl = $"/api/v1/media/uploads/{session.Id}/presigned/complete" });
        }
        catch { try { await service.CancelAsync(session.Id, identity.OwnerId, identity.TenantId, CancellationToken.None); } catch { } throw; }
    }
    catch (QuotaExceededException) { return ApiErrors.Error(413, "quota_exceeded"); }
    catch (UnauthorizedAccessException ex) { return ApiErrors.FromUnauthorized(ex, ApiErrors.InsufficientScope("upload")); }
    catch (NotSupportedException) { return ApiErrors.Error(501, "storage_operation_not_supported"); }
    catch (InvalidOperationException) { return ApiErrors.BadRequest("upload_not_ready"); }
}).RequireRateLimiting("upload-session");

app.MapMethods("/api/v1/media/uploads/{id:guid}", ["PATCH"], async (Guid id, HttpRequest request, MediaService service, IRequestIdentity identity, CancellationToken ct) =>
{
    if (ApiAuth.Require(identity, "upload") is { } denied) return denied;
   if (!long.TryParse(request.Headers["Upload-Offset"].FirstOrDefault(), out var offset)) return ApiErrors.BadRequest("missing_upload_offset");
    try { await service.AppendAsync(id, request.Body, offset, ct); var session = await service.GetAsync(id, ct); return Results.Ok(new { id, offset = session.Offset, status = session.Status }); }
    catch (KeyNotFoundException) { return ApiErrors.NotFound(); }
    catch (UnauthorizedAccessException) { return ApiErrors.NotFound(); }
    catch (InvalidOperationException ex) when (ex.Message == "Upload offset conflict.") { return ApiErrors.Conflict("upload_offset_conflict"); }
    catch (InvalidOperationException) { return ApiErrors.BadRequest("upload_not_writable"); }
}).RequireRateLimiting("upload-patch");

app.MapPost("/api/v1/media/uploads/{id:guid}/complete", async (Guid id, MediaService service, IRequestIdentity identity, MediaReadCache readCache, CancellationToken ct) =>
{
    if (ApiAuth.Require(identity, "upload") is { } denied) return denied;
    try { var asset = await service.CompleteAsync(id, ct); readCache.Invalidate(asset.TenantId); return Results.Accepted($"/api/v1/media/{asset.Id}/status", new { id = asset.Id, status = asset.ProcessingStatus }); }
    catch (KeyNotFoundException) { return ApiErrors.NotFound(); }
    catch (UnauthorizedAccessException) { return ApiErrors.NotFound(); }
    catch (MediaValidationException ex) { return ApiErrors.BadRequest(ex.Code); }
    catch (InvalidOperationException ex) { return ApiErrors.UploadRejected(ex); }
});

app.MapPost("/api/v1/media/uploads/{id:guid}/presigned/complete", async (Guid id, HttpRequest request, MediaService service, IRequestIdentity identity, MediaReadCache readCache, CancellationToken ct) =>
{
    if (ApiAuth.Require(identity, "upload") is { } denied) return denied;
    try { var body = request.ContentLength is > 0 ? await request.ReadFromJsonAsync<MultipartCompleteRequest>(ct) : null; var asset = await service.CompletePresignedAsync(id, body?.Parts, ct); readCache.Invalidate(asset.TenantId); return Results.Accepted($"/api/v1/media/{asset.Id}/status", new { id = asset.Id, status = asset.ProcessingStatus }); }
    catch (KeyNotFoundException) { return ApiErrors.NotFound(); }
    catch (UnauthorizedAccessException) { return ApiErrors.NotFound(); }
    catch (MediaValidationException ex) { return ApiErrors.BadRequest(ex.Code); }
    catch (InvalidOperationException ex) { return ApiErrors.BadRequest(ex.Message == "Upload is incomplete or not ready." ? "presigned_upload_not_ready" : ApiErrors.UploadCode(ex.Message)); }
});

app.MapPost("/api/v1/media/uploads/{id:guid}/presigned/abort", async (Guid id, MediaService service, IRequestIdentity identity, CancellationToken ct) =>
{
    if (ApiAuth.Require(identity, "upload") is { } denied) return denied;
    try { await service.AbortPresignedAsync(id, ct); return Results.NoContent(); }
    catch (KeyNotFoundException) { return ApiErrors.NotFound(); }
    catch (UnauthorizedAccessException) { return ApiErrors.NotFound(); }
    catch (InvalidOperationException) { return ApiErrors.BadRequest("upload_not_cancellable"); }
});

app.MapGet("/api/v1/media/uploads/{id:guid}", async (Guid id, MediaDb db, IRequestIdentity identity, IMediaAuthorization auth, CancellationToken ct) =>
{
    if (identity.TenantId is null || identity.OwnerId is null) return ApiErrors.Unauthenticated();
   var session = await db.UploadSessions.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.TenantId == identity.TenantId, ct);
    if (session is null) return ApiErrors.NotFound();
    if (session.OwnerId != identity.OwnerId || session.TenantId != identity.TenantId) return ApiErrors.NotFound();
    return Results.Ok(new { session.Id, session.Offset, session.ExpectedLength, session.Status, session.ExpiresAt });
});

app.MapDelete("/api/v1/media/uploads/{id:guid}", async (Guid id, MediaService service, IRequestIdentity identity, CancellationToken ct) =>
{
    if (ApiAuth.Require(identity, "upload") is { } denied) return denied;
   try { await service.CancelAsync(id, identity.OwnerId, identity.TenantId, ct); return Results.NoContent(); }
    catch (KeyNotFoundException) { return ApiErrors.NotFound(); }
    catch (UnauthorizedAccessException) { return ApiErrors.NotFound(); }
    catch (InvalidOperationException) { return ApiErrors.BadRequest("upload_not_cancellable"); }
});

app.MapGet("/api/v1/media/{id:guid}", async (Guid id, MediaDb db, IRequestIdentity identity, IMediaAuthorization auth, IConfiguration config, CancellationToken ct) =>
{
    if (ApiAuth.RequireAny(identity, "read", "manage") is { } denied) return denied;
   var asset = await db.MediaAssets.AsNoTracking().Include(x => x.Variants).SingleOrDefaultAsync(x => x.Id == id && x.TenantId == identity.TenantId, ct);
    if (asset is null) return ApiErrors.NotFound();
    if (!ModerationDeliveryAllowed(asset, identity)) return ApiErrors.NotFound();
    if (!await auth.CanAccessAsync(asset, identity.OwnerId, identity.TenantId, ct)) return ApiAuth.DenyAccess(identity);
    return Results.Ok(ToMediaDto(asset, config["Delivery:PublicBaseUrl"]));
});

app.MapGet("/api/v1/media/{id:guid}/status", async (Guid id, MediaDb db, IRequestIdentity identity, IMediaAuthorization auth, CancellationToken ct) =>
{
    if (ApiAuth.RequireAny(identity, "read", "manage") is { } denied) return denied;
   var asset = await db.MediaAssets.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.TenantId == identity.TenantId, ct);
    if (asset is null) return ApiErrors.NotFound();
    if (!ModerationDeliveryAllowed(asset, identity)) return ApiErrors.NotFound();
    if (!await auth.CanAccessAsync(asset, identity.OwnerId, identity.TenantId, ct)) return ApiAuth.DenyAccess(identity);
    return Results.Ok(new { id = asset.Id, status = asset.ProcessingStatus });
});

app.MapGet("/api/v1/media/{id:guid}/variants", async (Guid id, MediaDb db, IRequestIdentity identity, IMediaAuthorization auth, CancellationToken ct) =>
{
    if (ApiAuth.RequireAny(identity, "read", "manage") is { } denied) return denied;
   var asset = await db.MediaAssets.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.TenantId == identity.TenantId, ct);
    if (asset is null) return ApiErrors.NotFound();
    if (!ModerationDeliveryAllowed(asset, identity)) return ApiErrors.NotFound();
    if (!await auth.CanAccessAsync(asset, identity.OwnerId, identity.TenantId, ct)) return ApiAuth.DenyAccess(identity);
    var variants = await db.MediaVariants.AsNoTracking().Where(x => x.MediaAssetId == id).Select(x => new VariantDto(x.Name, x.ContentType, x.Size, x.Width, x.Height, $"/api/v1/media/{id}/variants/{x.Name}")).ToListAsync(ct);
    return Results.Ok(variants);
});

app.MapMethods("/api/v1/media/{id:guid}/variants/{name}", getAndHead, async (Guid id, string name, MediaDb db, IObjectStorage storage, IRequestIdentity identity, IMediaAuthorization auth, HttpResponse response, HttpContext http, ILogger<Program> logger, CancellationToken ct) =>
{
    var asset = await db.MediaAssets.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && !x.IsDeleted, ct);
    if (asset is null) return ApiErrors.NotFound();
    if (!ModerationDeliveryAllowed(asset, identity)) return ApiErrors.NotFound();
    if (!asset.IsPublic && (asset.TenantId != identity.TenantId || !await auth.CanAccessAsync(asset, identity.OwnerId, identity.TenantId, ct))) return ApiAuth.DenyAccess(identity);
    var variant = await db.MediaVariants.AsNoTracking().SingleOrDefaultAsync(x => x.MediaAssetId == id && x.Name == name, ct);
    if (variant is null) return ApiErrors.NotFound();
    if (!asset.StorageProvider.Equals(storage.ProviderName, StringComparison.OrdinalIgnoreCase)) return ApiErrors.NotFound();
    if (SetDeliveryHeaders(response, asset, name, variant.ContentType, variant.Size)) return Results.StatusCode(StatusCodes.Status304NotModified);
    if (HttpMethods.IsHead(http.Request.Method)) return HeadOnly(response, variant.ContentType, variant.Size, true);
    try { return Results.File(await storage.OpenReadAsync(variant.StorageKey, ct), variant.ContentType, enableRangeProcessing: true); }
    catch (Exception ex) when (StorageObjectNotFound.IsMissing(ex)) { return StorageMissing(http, logger, "variant", ex); }
});

app.MapMethods("/api/v1/media/{id:guid}/hls/master.m3u8", getAndHead, async (Guid id, int? maxHeight, string? quality, MediaDb db, IObjectStorage storage, IRequestIdentity identity, IMediaAuthorization auth, HttpResponse response, HttpContext http, ILogger<Program> logger, CancellationToken ct) =>
{
    var asset = await db.MediaAssets.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && !x.IsDeleted, ct);
    if (asset is null) return ApiErrors.NotFound();
    if (!ModerationDeliveryAllowed(asset, identity)) return ApiErrors.NotFound();
    if (!asset.IsPublic && !await auth.CanAccessAsync(asset, identity.OwnerId, identity.TenantId, ct)) return ApiAuth.DenyAccess(identity);
    var variant = await db.MediaVariants.AsNoTracking().SingleOrDefaultAsync(x => x.MediaAssetId == id && x.Name == "hls-master", ct);
    if (variant is null) return ApiErrors.NotFound();
    if (!asset.StorageProvider.Equals(storage.ProviderName, StringComparison.OrdinalIgnoreCase)) return ApiErrors.NotFound();
    if (SetDeliveryHeaders(response, asset, "hls-master", variant.ContentType, variant.Size)) return Results.StatusCode(StatusCodes.Status304NotModified);
    if (HttpMethods.IsHead(http.Request.Method)) return HeadOnly(response, variant.ContentType, null, false);
    try
    {
        var max = quality?.Equals("low", StringComparison.OrdinalIgnoreCase) == true ? 480 : maxHeight;
        if (max is > 0)
        {
            using var reader = new StreamReader(await storage.OpenReadAsync(variant.StorageKey, ct));
            var lines = (await reader.ReadToEndAsync(ct)).Split('\n');
            var filtered = new List<string>();
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].StartsWith("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
                {
                    var match = System.Text.RegularExpressions.Regex.Match(lines[i], "RESOLUTION=(\\d+)x(\\d+)");
                    if (match.Success && Math.Min(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture)) > max) { i++; continue; }
                }
                filtered.Add(lines[i]);
            }
            return Results.Text(string.Join('\n', filtered), variant.ContentType);
        }
        return Results.File(await storage.OpenReadAsync(variant.StorageKey, ct), variant.ContentType);
    }
    catch (Exception ex) when (StorageObjectNotFound.IsMissing(ex)) { return StorageMissing(http, logger, "hls_playlist", ex); }
});

app.MapMethods("/api/v1/media/{id:guid}/hls/{rendition}/{segment}", getAndHead, async (Guid id, string rendition, string segment, MediaDb db, IObjectStorage storage, IRequestIdentity identity, IMediaAuthorization auth, HttpResponse response, HttpContext http, ILogger<Program> logger, CancellationToken ct) =>
{
    if (!System.Text.RegularExpressions.Regex.IsMatch(rendition, "^[a-zA-Z0-9_-]{1,32}$") || !System.Text.RegularExpressions.Regex.IsMatch(segment, "^(index\\.m3u8|segment-[0-9]{5}\\.ts)$")) return ApiErrors.NotFound();
    var asset = await db.MediaAssets.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && !x.IsDeleted, ct);
    if (asset is null) return ApiErrors.NotFound();
    if (!ModerationDeliveryAllowed(asset, identity)) return ApiErrors.NotFound();
    if (!asset.IsPublic && !await auth.CanAccessAsync(asset, identity.OwnerId, identity.TenantId, ct)) return ApiAuth.DenyAccess(identity);
    var variant = await db.MediaVariants.AsNoTracking().SingleOrDefaultAsync(x => x.MediaAssetId == id && x.Name == "hls-" + rendition, ct);
    if (variant is null) return ApiErrors.NotFound();
    if (!asset.StorageProvider.Equals(storage.ProviderName, StringComparison.OrdinalIgnoreCase)) return ApiErrors.NotFound();
    var key = $"hls/{id:N}/{rendition}/{segment}";
    ApplyCacheHeaders(response, asset.IsPublic);
    response.Headers.XContentTypeOptions = "nosniff";
    if (HttpMethods.IsHead(http.Request.Method)) return HeadOnly(response, segment.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ? "application/vnd.apple.mpegurl" : "video/mp2t", null, false);
    try { return Results.File(await storage.OpenReadAsync(key, ct), segment.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ? "application/vnd.apple.mpegurl" : "video/mp2t"); }
    catch (Exception ex) when (StorageObjectNotFound.IsMissing(ex)) { return StorageMissing(http, logger, "hls_segment", ex); }
});

app.MapGet("/api/v1/media/{id:guid}/hls-link", async (Guid id, int? seconds, MediaDb db, IRequestIdentity identity, IMediaAuthorization auth, IConfiguration config, HttpResponse response, CancellationToken ct) =>
{
    if (ApiAuth.RequireAny(identity, "read", "manage") is { } denied) return denied;
    var asset = await db.MediaAssets.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.TenantId == identity.TenantId && !x.IsDeleted, ct);
    if (asset is null || asset.HlsMasterStorageKey is null || !ModerationDeliveryAllowed(asset, identity)) return ApiErrors.NotFound();
    if (!await auth.CanAccessAsync(asset, identity.OwnerId, identity.TenantId, ct)) return ApiErrors.NotFound();
    var secret = config["Delivery:SigningSecret"];
    if (!DeliveryPolicy.IsValidSecret(secret)) return ApiErrors.Error(503, "signing_unavailable");
    var link = HlsLinks.Create(id, secret!, seconds, config, DateTimeOffset.UtcNow);
    response.Headers.CacheControl = "no-store";
    return Results.Ok(new HlsLinkResponse($"{config["Delivery:PublicBaseUrl"] ?? ""}{link.Path}", link.ExpiresAt));
});
app.MapMethods("/api/v1/media/{id:guid}/hls/s/{token}/master.m3u8", getAndHead, (Guid id, string token, int? maxHeight, string? quality, MediaDb db, IObjectStorage storage, IConfiguration config, HttpContext http, CancellationToken ct) => HlsLinks.ServeMasterAsync(id, token, maxHeight, quality, db, storage, config, http, ct));
app.MapMethods("/api/v1/media/{id:guid}/hls/s/{token}/{rendition}/{segment}", getAndHead, (Guid id, string token, string rendition, string segment, MediaDb db, IObjectStorage storage, IConfiguration config, HttpContext http, CancellationToken ct) => HlsLinks.ServeSegmentAsync(id, token, rendition, segment, db, storage, config, http, ct));

app.MapGet("/api/v1/media/{id:guid}/signed-url", async (Guid id, string? variant, int? seconds, MediaDb db, IObjectStorage storage, IRequestIdentity identity, IMediaAuthorization auth, IConfiguration config, IOptions<WatermarkOptions> watermarkOptions, HttpResponse response, CancellationToken ct) =>
{
    if (ApiAuth.RequireAny(identity, "read", "manage") is { } denied) return denied;
   var asset = await db.MediaAssets.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.TenantId == identity.TenantId, ct);
    if (asset is null || asset.IsDeleted || !await auth.CanAccessAsync(asset, identity.OwnerId, identity.TenantId, ct)) return ApiAuth.DenyAccess(identity);
    if (!ModerationDeliveryAllowed(asset, identity)) return ApiErrors.NotFound();
    if (!asset.StorageProvider.Equals(storage.ProviderName, StringComparison.OrdinalIgnoreCase)) return ApiErrors.NotFound();
    if (!DeliveryPolicy.IsValidSecret(deliverySecret)) return ApiErrors.Error(503, "signing_unavailable");
    seconds = Math.Clamp(seconds ?? 300, 1, 3600); var expires = DateTimeOffset.UtcNow.AddSeconds(seconds.Value);
    var name = string.IsNullOrWhiteSpace(variant) ? "original" : variant;
    if (watermarkOptions.Value.Mode.Equals("DownloadsOnly", StringComparison.OrdinalIgnoreCase) && !identity.Scopes.Contains("manage"))
    {
        if (name.Equals("original", StringComparison.OrdinalIgnoreCase)) return ApiErrors.NotFound();
        if (name.Equals("mp4", StringComparison.OrdinalIgnoreCase)) name = "watermarked-mp4";
    }
    var path = $"/api/v1/media/download/{id}/{Uri.EscapeDataString(name)}";
    var secret = deliverySecret!; using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret)); var signature = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes($"{path}|{expires.ToUnixTimeSeconds()}"))).ToLowerInvariant();
    response.Headers.CacheControl = "no-store";
    return Results.Ok(new SignedUrlResponse($"{config["Delivery:PublicBaseUrl"] ?? ""}{path}?expires={expires.ToUnixTimeSeconds()}&signature={signature}", expires));
});
app.MapGet("/api/v1/media/{id:guid}/download-link", async (Guid id, string? variant, string? attachmentName, MediaDb db, IRequestIdentity identity, IMediaAuthorization auth, IConfiguration config, IOptions<WatermarkOptions> watermarkOptions, CancellationToken ct) =>
{
    if (ApiAuth.RequireAny(identity, "read", "manage") is { } denied) return denied;
    var asset = await db.MediaAssets.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.TenantId == identity.TenantId && !x.IsDeleted, ct);
    if (asset is null || !ModerationDeliveryAllowed(asset, identity)) return ApiErrors.NotFound();
    if (!await auth.CanAccessAsync(asset, identity.OwnerId, identity.TenantId, ct)) return ApiAuth.DenyAccess(identity);
    var name = string.IsNullOrWhiteSpace(variant) ? "mp4" : variant.Trim();
    if (name.Equals("original", StringComparison.OrdinalIgnoreCase) && !identity.Scopes.Contains("manage")) return ApiErrors.NotFound();
    if (watermarkOptions.Value.Mode.Equals("DownloadsOnly", StringComparison.OrdinalIgnoreCase) && !identity.Scopes.Contains("manage") && name.Equals("mp4", StringComparison.OrdinalIgnoreCase)) name = "watermarked-mp4";
    var exists = name.Equals("original", StringComparison.OrdinalIgnoreCase) || await db.MediaVariants.AnyAsync(x => x.MediaAssetId == id && x.Name == name, ct);
    if (!exists) return ApiErrors.NotFound();
    var safe = string.IsNullOrWhiteSpace(attachmentName) ? asset.OriginalFileName : attachmentName;
    safe = System.Text.RegularExpressions.Regex.Replace(Path.GetFileName(safe), "[^A-Za-z0-9._-]", "_");
    if (string.IsNullOrWhiteSpace(safe) || safe == "." || safe == "..") safe = "download";
    var expires = DateTimeOffset.UtcNow.AddMinutes(Math.Clamp(config.GetValue<int?>("Delivery:DownloadLinkMinutes") ?? 15, 1, 1440));
    var path = $"/api/v1/media/download/{id}/{Uri.EscapeDataString(name)}"; var secret = config["Delivery:SigningSecret"];
    if (!DeliveryPolicy.IsValidSecret(secret)) return ApiErrors.Error(503, "signing_unavailable");
    using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret!)); var signature = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes($"{path}|{expires.ToUnixTimeSeconds()}"))).ToLowerInvariant();
    db.MediaAuditLogs.Add(new MediaAuditLog { Action = "download_link_created", MediaAssetId = id, OwnerId = identity.OwnerId, TenantId = identity.TenantId, DetailsJson = JsonSerializer.Serialize(new { variant = name, attachmentName = safe, expires }) }); await db.SaveChangesAsync(ct);
    return Results.Ok(new { url = $"{config["Delivery:PublicBaseUrl"] ?? ""}{path}?expires={expires.ToUnixTimeSeconds()}&signature={signature}", expiresAt = expires, attachmentName = safe });
});

app.MapMethods("/api/v1/media/download/{id:guid}/{name}", getAndHead, async (Guid id, string name, long expires, string? signature, MediaDb db, IObjectStorage storage, IConfiguration config, IOptions<WatermarkOptions> watermarkOptions, IRequestIdentity identity, HttpResponse response, HttpContext http, ILogger<Program> logger, CancellationToken ct) =>
{
    if (expires < DateTimeOffset.UtcNow.ToUnixTimeSeconds() || !DeliveryPolicy.IsValidSignature(signature) || !DeliveryPolicy.IsValidSecret(deliverySecret)) return ApiErrors.InvalidLink(expires); var path = $"/api/v1/media/download/{id}/{Uri.EscapeDataString(name)}";
    var signingKeys = new[] { deliverySecret, config["Delivery:PreviousSigningSecret"] }.Where(DeliveryPolicy.IsValidSecret).Cast<string>();
    var validSignature = signingKeys.Any(secret => { using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret)); var expected = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes($"{path}|{expires}"))).ToLowerInvariant(); return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(signature!)); });
    if (!validSignature) return ApiErrors.InvalidLink(expires);
    var asset = await db.MediaAssets.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && !x.IsDeleted, ct); if (asset is null) return ApiErrors.NotFound();
    if (!ModerationDeliveryAllowed(asset, identity)) return ApiErrors.NotFound();
    if (!asset.StorageProvider.Equals(storage.ProviderName, StringComparison.OrdinalIgnoreCase)) return ApiErrors.NotFound();
    var lookupName = name;
    if (watermarkOptions.Value.Mode.Equals("DownloadsOnly", StringComparison.OrdinalIgnoreCase) && !identity.Scopes.Contains("manage"))
    {
        if (lookupName.Equals("original", StringComparison.OrdinalIgnoreCase)) return ApiErrors.NotFound();
        if (lookupName.Equals("mp4", StringComparison.OrdinalIgnoreCase)) lookupName = "watermarked-mp4";
    }
    var variant = lookupName == "original" ? null : await db.MediaVariants.AsNoTracking().SingleOrDefaultAsync(x => x.MediaAssetId == id && x.Name == lookupName, ct); if (lookupName != "original" && variant is null) return ApiErrors.NotFound();
    var key = variant?.StorageKey ?? asset.OriginalStorageKey; var contentType = variant?.ContentType ?? asset.DetectedMimeType; var size = variant?.Size ?? asset.FileSize; if (SetDeliveryHeaders(response, asset, name, contentType, size)) return Results.StatusCode(StatusCodes.Status304NotModified);
    if (HttpMethods.IsHead(http.Request.Method)) return HeadOnly(response, contentType, size, true);
    try { return Results.File(await storage.OpenReadAsync(key, ct), contentType, enableRangeProcessing: true); }
    catch (Exception ex) when (StorageObjectNotFound.IsMissing(ex)) { return StorageMissing(http, logger, "signed_delivery", ex); }
});

app.MapDelete("/api/v1/media/{id:guid}", async (Guid id, MediaDb db, IObjectStorage storage, IRequestIdentity identity, IMediaAuthorization auth, MediaReadCache readCache, CancellationToken ct) =>
{
    if (ApiAuth.Require(identity, "manage") is { } denied) return denied;
    var asset = await db.MediaAssets.SingleOrDefaultAsync(x => x.Id == id && x.TenantId == identity.TenantId, ct);
    if (asset is null) return ApiErrors.NotFound();
    if (!await auth.CanAccessAsync(asset, identity.OwnerId, identity.TenantId, ct)) return ApiAuth.DenyAccess(identity);
    if (asset.IsDeleted) return Results.NoContent();
    await using var deleteTx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
    if (asset.TenantId is not null)
    {
        var deleteQuota = await db.StoreQuotas.FromSqlInterpolated($"SELECT * FROM \"StoreQuotas\" WHERE \"TenantId\" = {asset.TenantId} FOR UPDATE").SingleOrDefaultAsync(ct);
        if (deleteQuota is not null) { deleteQuota.UsedBytes = Math.Max(0, deleteQuota.UsedBytes - asset.FileSize); deleteQuota.UsedFiles = Math.Max(0, deleteQuota.UsedFiles - 1); deleteQuota.UpdatedAt = DateTimeOffset.UtcNow; }
    }
    asset.IsDeleted = true; asset.DeletedAt = DateTimeOffset.UtcNow; asset.UpdatedAt = DateTimeOffset.UtcNow;
    db.MediaAuditLogs.Add(new MediaAuditLog { Action = "deleted", MediaAssetId = id, OwnerId = identity.OwnerId, TenantId = identity.TenantId });
    var deletePayload = $"{{\"id\":\"{id}\"}}";
    if (!await db.OutboxEvents.AnyAsync(x => x.EventType == "media-deleted" && x.PayloadJson == deletePayload, ct)) db.OutboxEvents.Add(new OutboxEvent { EventType = "media-deleted", TenantId = identity.TenantId, PayloadJson = deletePayload });
    await db.SaveChangesAsync(ct); await deleteTx.CommitAsync(ct); readCache.Invalidate(identity.TenantId); return Results.NoContent();
});

app.MapPost("/api/v1/media/bulk-delete", async (Guid[] ids, MediaDb db, IObjectStorage storage, IRequestIdentity identity, IMediaAuthorization auth, MediaReadCache readCache, CancellationToken ct) =>
{
    if (ApiAuth.Require(identity, "manage") is { } denied) return denied;
    if (ids.Length == 0 || ids.Length > 100) return ApiErrors.BadRequest("invalid_batch");
    var requestedIds = ids.Distinct().ToArray();
    var assets = await db.MediaAssets.Where(x => requestedIds.Contains(x.Id) && x.TenantId == identity.TenantId && !x.IsDeleted).ToListAsync(ct);
    if (assets.Count != requestedIds.Length) return ApiErrors.NotFound();
    foreach (var asset in assets)
        if (!await auth.CanAccessAsync(asset, identity.OwnerId, identity.TenantId, ct)) return ApiAuth.DenyAccess(identity);
    foreach (var asset in assets)
    {
        asset.IsDeleted = true; asset.DeletedAt = DateTimeOffset.UtcNow; asset.UpdatedAt = DateTimeOffset.UtcNow;
        var deleteQuota = asset.TenantId is null ? null : await db.StoreQuotas.SingleOrDefaultAsync(x => x.TenantId == asset.TenantId, ct); if (deleteQuota is not null) { deleteQuota.UsedBytes = Math.Max(0, deleteQuota.UsedBytes - asset.FileSize); deleteQuota.UsedFiles = Math.Max(0, deleteQuota.UsedFiles - 1); deleteQuota.UpdatedAt = DateTimeOffset.UtcNow; }
        db.MediaAuditLogs.Add(new MediaAuditLog { Action = "deleted", MediaAssetId = asset.Id, OwnerId = identity.OwnerId, TenantId = identity.TenantId });
        db.OutboxEvents.Add(new OutboxEvent { EventType = "media-deleted", TenantId = identity.TenantId, PayloadJson = $"{{\"id\":\"{asset.Id}\"}}" });
    }
    await db.SaveChangesAsync(ct); readCache.Invalidate(identity.TenantId); return Results.Ok(new { deleted = assets.Count });
});

app.MapPut("/api/v1/media/{id:guid}/metadata", async (Guid id, UpdateMediaMetadataRequest request, MediaDb db, IRequestIdentity identity, IMediaAuthorization auth, IConfiguration config, CancellationToken ct) =>
{
    if (ApiAuth.Require(identity, "manage") is { } denied) return denied;
    var asset = await db.MediaAssets.SingleOrDefaultAsync(x => x.Id == id && x.TenantId == identity.TenantId, ct);
    if (asset is null || asset.IsDeleted) return ApiErrors.NotFound();
    if (!await auth.CanAccessAsync(asset, identity.OwnerId, identity.TenantId, ct)) return ApiAuth.DenyAccess(identity);
    if (request.AltText?.Length > 500) return ApiErrors.BadRequest("alt_text_too_long");
    if (request.Title?.Length > 200) return ApiErrors.BadRequest("title_too_long");
    var tags = (request.Tags ?? []).Select(x => x.Trim()).ToList();
    if (tags.Count > 20 || tags.Any(x => x.Length == 0 || x.Length > 50)) return ApiErrors.BadRequest("invalid_tags");
    tags = tags.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    asset.AltText = request.AltText; asset.Title = request.Title; asset.TagsJson = System.Text.Json.JsonSerializer.Serialize(tags);
    if (request.SortOrder is not null) asset.SortOrder = request.SortOrder.Value;
    if (request.IsPublic is not null) asset.IsPublic = request.IsPublic.Value;
    if (request.FocalX is < 0 or > 1 || request.FocalY is < 0 or > 1) return ApiErrors.BadRequest("invalid_focal_point");
    if (request.MinViewerAge is < 0 or > 130) return ApiErrors.BadRequest("invalid_min_viewer_age");
    if (request.BlockedCountries is not null && request.BlockedCountries.Any(x => x.Length != 2 || x.Any(ch => ch is < 'A' or > 'Z'))) return ApiErrors.BadRequest("invalid_blocked_countries");
    var focalChanged = asset.FocalX != request.FocalX || asset.FocalY != request.FocalY;
    var watermarkChanged = request.ApplyWatermark is not null && asset.ApplyWatermark != request.ApplyWatermark.Value;
    asset.FocalX = request.FocalX; asset.FocalY = request.FocalY; if (request.BlockedCountries is not null) asset.BlockedCountriesJson = System.Text.Json.JsonSerializer.Serialize(request.BlockedCountries.Select(x => x.ToUpperInvariant()).Distinct().ToList()); asset.MinViewerAge = request.MinViewerAge; if (request.IsAiGenerated is not null) asset.IsAiGenerated = request.IsAiGenerated.Value; asset.Label = request.Label; if (request.ApplyWatermark is not null) asset.ApplyWatermark = request.ApplyWatermark.Value;
    foreach (var stepName in new[] { focalChanged ? "crop-presets" : "", watermarkChanged ? "watermark" : "" }.Where(x => x.Length > 0)) { var step = await db.MediaProcessingSteps.SingleOrDefaultAsync(x => x.MediaAssetId == id && x.Step == stepName, ct); if (step is not null) { step.Status = ProcessingStepStatus.Pending; step.OutputsJson = null; step.CompletedAt = null; step.LastError = null; } }
    asset.UpdatedAt = DateTimeOffset.UtcNow;
    db.MediaAuditLogs.Add(new MediaAuditLog { Action = "metadata_updated", MediaAssetId = id, OwnerId = identity.OwnerId, TenantId = identity.TenantId });
    await db.SaveChangesAsync(ct);
    var result = await db.MediaAssets.AsNoTracking().Include(x => x.Variants).SingleAsync(x => x.Id == id, ct);
    return Results.Ok(ToMediaDto(result, config["Delivery:PublicBaseUrl"]));
});

app.MapPost("/api/v1/media/reorder", async (ReorderMediaRequest request, MediaDb db, IRequestIdentity identity, CancellationToken ct) =>
{
    if (ApiAuth.Require(identity, "manage") is { } denied) return denied;
    if (request.MediaIds.Count > 500) return ApiErrors.BadRequest("invalid_batch");
    var assets = await db.MediaAssets.Where(x => request.MediaIds.Contains(x.Id) && x.TenantId == identity.TenantId && !x.IsDeleted).ToListAsync(ct);
    if (assets.Count != request.MediaIds.Count) return ApiErrors.NotFound();
    for (var i = 0; i < request.MediaIds.Count; i++) assets.Single(x => x.Id == request.MediaIds[i]).SortOrder = i;
    await db.SaveChangesAsync(ct); return Results.NoContent();
});

app.MapPost("/api/v1/media/{id:guid}/attachments", async (Guid id, AttachMediaRequest request, MediaDb db, IRequestIdentity identity, IMediaAuthorization auth, IOptions<AttachmentOptions> attachmentOptions, CancellationToken ct) =>
{
    if (ApiAuth.Require(identity, "manage") is { } denied) return denied;
    var asset = await db.MediaAssets.SingleOrDefaultAsync(x => x.Id == id && x.TenantId == identity.TenantId && !x.IsDeleted, ct);
    if (asset is null) return ApiErrors.NotFound();
    if (!await auth.CanAccessAsync(asset, identity.OwnerId, identity.TenantId, ct)) return ApiAuth.DenyAccess(identity);
    if (request.EntityType.Length > 64 || !AttachmentOptions.IsValidName(request.EntityType) || request.EntityId.Length > 128 || request.Role.Length > 64 || !AttachmentOptions.IsValidName(request.Role) || request.SortOrder is < 0 or > 100000) return ApiErrors.BadRequest("invalid_attachment");
    if (attachmentOptions.Value.EntityTypes.Count > 0 && !attachmentOptions.Value.EntityTypes.Contains(request.EntityType, StringComparer.OrdinalIgnoreCase)) return ApiErrors.BadRequest("entity_type_not_allowed");
    if (attachmentOptions.Value.Roles.Count > 0 && !attachmentOptions.Value.Roles.Contains(request.Role, StringComparer.OrdinalIgnoreCase)) return ApiErrors.BadRequest("role_not_allowed");
    if (await db.MediaAttachments.AnyAsync(x => x.MediaAssetId == id && x.EntityType == request.EntityType && x.EntityId == request.EntityId && x.Role == request.Role, ct)) return ApiErrors.Conflict("attachment_exists");
    var attachment = new MediaAttachment { MediaAssetId = id, EntityType = request.EntityType, EntityId = request.EntityId, Role = request.Role, SortOrder = request.SortOrder };
    db.MediaAttachments.Add(attachment); db.MediaAuditLogs.Add(new MediaAuditLog { Action = "attached", MediaAssetId = id, OwnerId = identity.OwnerId, TenantId = identity.TenantId });
    try { await db.SaveChangesAsync(ct); } catch (DbUpdateException) { return ApiErrors.Conflict("attachment_exists"); }
    return Results.Created($"/api/v1/media/{id}/attachments/{attachment.Id}", new { attachment.Id, attachment.MediaAssetId, attachment.EntityType, attachment.EntityId, attachment.Role, attachment.SortOrder });
});

app.MapDelete("/api/v1/media/{id:guid}/attachments/{attachmentId:guid}", async (Guid id, Guid attachmentId, MediaDb db, IRequestIdentity identity, IMediaAuthorization auth, CancellationToken ct) =>
{
    if (ApiAuth.Require(identity, "manage") is { } denied) return denied;
    var attachment = await db.MediaAttachments.Include(x => x.MediaAsset).SingleOrDefaultAsync(x => x.Id == attachmentId && x.MediaAssetId == id && x.MediaAsset != null && x.MediaAsset.TenantId == identity.TenantId, ct);
    if (attachment?.MediaAsset is null) return ApiErrors.NotFound(); if (!await auth.CanAccessAsync(attachment.MediaAsset, identity.OwnerId, identity.TenantId, ct)) return ApiAuth.DenyAccess(identity);
    db.MediaAttachments.Remove(attachment); db.MediaAuditLogs.Add(new MediaAuditLog { Action = "detached", MediaAssetId = id, OwnerId = identity.OwnerId, TenantId = identity.TenantId }); await db.SaveChangesAsync(ct); return Results.NoContent();
});

app.MapGet("/api/v1/media/by-entity/{entityType}/{entityId}", async (string entityType, string entityId, MediaDb db, IRequestIdentity identity, IMediaAuthorization auth, CancellationToken ct) =>
{
    if (ApiAuth.RequireAny(identity, "read", "manage") is { } denied) return denied;
    if (entityType.Length > 64 || !AttachmentOptions.IsValidName(entityType) || entityId.Length > 128) return ApiErrors.BadRequest("invalid_attachment_query");
    var result = await db.MediaAttachments.AsNoTracking().Where(x => x.EntityType == entityType && x.EntityId == entityId && x.MediaAsset != null && !x.MediaAsset.IsDeleted && x.MediaAsset.TenantId == identity.TenantId).OrderBy(x => x.SortOrder).Select(x => new { x.Id, x.Role, x.SortOrder, Media = new { x.MediaAsset!.Id, x.MediaAsset.OriginalFileName, x.MediaAsset.DetectedMimeType, x.MediaAsset.FileSize } }).ToListAsync(ct);
    return Results.Ok(result);
});

app.MapPost("/api/v1/media/{id:guid}/restore", async (Guid id, MediaDb db, IRequestIdentity identity, IMediaAuthorization auth, MediaReadCache readCache, CancellationToken ct) =>
{
    if (ApiAuth.Require(identity, "manage") is { } denied) return denied;
    var asset = await db.MediaAssets.SingleOrDefaultAsync(x => x.Id == id && x.TenantId == identity.TenantId, ct); if (asset is null) return ApiErrors.NotFound(); if (!await auth.CanAccessAsync(asset, identity.OwnerId, identity.TenantId, ct)) return ApiAuth.DenyAccess(identity); if (!asset.IsDeleted) return ApiErrors.Conflict("media_not_deleted");
    await using var restoreTx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
    var restoreQuota = asset.TenantId is null ? null : await db.StoreQuotas.FromSqlInterpolated($"SELECT * FROM \"StoreQuotas\" WHERE \"TenantId\" = {asset.TenantId} FOR UPDATE").SingleOrDefaultAsync(ct);
    if (restoreQuota is not null && (restoreQuota.UsedBytes > restoreQuota.MaxBytes - asset.FileSize || restoreQuota.UsedFiles >= restoreQuota.MaxFiles)) return ApiErrors.Error(413, "quota_exceeded");
    if (restoreQuota is not null) { restoreQuota.UsedBytes += asset.FileSize; restoreQuota.UsedFiles++; restoreQuota.UpdatedAt = DateTimeOffset.UtcNow; }
    asset.IsDeleted = false; asset.DeletedAt = null; asset.UpdatedAt = DateTimeOffset.UtcNow; db.MediaAuditLogs.Add(new MediaAuditLog { Action = "restored", MediaAssetId = id, OwnerId = identity.OwnerId, TenantId = identity.TenantId }); await db.SaveChangesAsync(ct); await restoreTx.CommitAsync(ct); readCache.Invalidate(identity.TenantId); return Results.NoContent();
});

app.MapPost("/api/v1/media/{id:guid}/retry", async (Guid id, MediaDb db, IRequestIdentity identity, IMediaAuthorization auth, CancellationToken ct) =>
{
    if (ApiAuth.Require(identity, "manage") is { } denied) return denied;
    var asset = await db.MediaAssets.SingleOrDefaultAsync(x => x.Id == id && x.TenantId == identity.TenantId && !x.IsDeleted, ct); if (asset is null) return ApiErrors.NotFound(); if (!await auth.CanAccessAsync(asset, identity.OwnerId, identity.TenantId, ct)) return ApiAuth.DenyAccess(identity); var job = await db.MediaProcessingJobs.SingleOrDefaultAsync(x => x.MediaAssetId == id, ct); if (job is null) return ApiErrors.NotFound(); if (job.Status is ProcessingStatus.Pending or ProcessingStatus.Running) return ApiErrors.Conflict("processing_in_progress"); job.Status = ProcessingStatus.Pending; job.Attempts = 0; job.LastError = null; asset.ProcessingStatus = ProcessingStatus.Pending; db.MediaAuditLogs.Add(new MediaAuditLog { Action = "processing_retry", MediaAssetId = id, OwnerId = identity.OwnerId, TenantId = identity.TenantId }); await db.SaveChangesAsync(ct); return Results.Accepted();
});

app.MapPost("/api/v1/media/{id:guid}/reprocess", async (Guid id, MediaDb db, IRequestIdentity identity, IMediaAuthorization auth, CancellationToken ct) =>
{
    if (ApiAuth.Require(identity, "manage") is { } denied) return denied;
    var asset = await db.MediaAssets.SingleOrDefaultAsync(x => x.Id == id && x.TenantId == identity.TenantId && !x.IsDeleted, ct); if (asset is null) return ApiErrors.NotFound(); if (!await auth.CanAccessAsync(asset, identity.OwnerId, identity.TenantId, ct)) return ApiAuth.DenyAccess(identity); var job = await db.MediaProcessingJobs.SingleOrDefaultAsync(x => x.MediaAssetId == id, ct); if (job is null) return ApiErrors.NotFound(); if (job.Status is ProcessingStatus.Pending or ProcessingStatus.Running) return ApiErrors.Conflict("processing_in_progress"); job.Status = ProcessingStatus.Pending; job.Attempts = 0; asset.ProcessingStatus = ProcessingStatus.Pending; db.MediaAuditLogs.Add(new MediaAuditLog { Action = "processing_reprocess", MediaAssetId = id, OwnerId = identity.OwnerId, TenantId = identity.TenantId }); await db.SaveChangesAsync(ct); return Results.Accepted();
});

app.MapGet("/api/v1/media/usage", async (MediaDb db, IRequestIdentity identity, IOptions<UsageOptions> usageOptions, CancellationToken ct) =>
{
    if (ApiAuth.RequireAny(identity, "read", "manage") is { } denied) return denied;
    var assets = db.MediaAssets.AsNoTracking().Where(x => x.TenantId == identity.TenantId && !x.IsDeleted && (x.ExpiresAt == null || x.ExpiresAt > DateTimeOffset.UtcNow));
    var quota = await db.StoreQuotas.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == identity.TenantId, ct);
    var byType = await assets.GroupBy(x => x.MediaType).Select(x => new { mediaType = x.Key, files = x.Count(), bytes = x.Sum(a => a.FileSize) }).ToListAsync(ct);
    var monthly = await assets.Where(x => x.CreatedAt >= DateTimeOffset.UtcNow.AddMonths(-11)).GroupBy(x => new { x.CreatedAt.Year, x.CreatedAt.Month }).Select(x => new { year = x.Key.Year, month = x.Key.Month, uploads = x.Count(), bytes = x.Sum(a => a.FileSize) }).OrderBy(x => x.year).ThenBy(x => x.month).ToListAsync(ct);
    var top = await assets.GroupBy(x => x.OwnerId).Select(x => new { uploadedBy = x.Key, files = x.Count(), bytes = x.Sum(a => a.FileSize) }).OrderByDescending(x => x.bytes).Take(Math.Clamp(usageOptions.Value.TopUploaders, 1, 100)).ToListAsync(ct);
    var usedBytes = quota?.UsedBytes ?? await assets.SumAsync(x => x.FileSize, ct); var usedFiles = quota?.UsedFiles ?? await assets.LongCountAsync(ct); var maxBytes = quota?.MaxBytes ?? 0; var maxFiles = quota?.MaxFiles ?? 0;
    return Results.Ok(new { tenantId = identity.TenantId, usedBytes, limitBytes = maxBytes, usedFiles, limitFiles = maxFiles, percentBytes = maxBytes > 0 ? usedBytes * 100d / maxBytes : 0, percentFiles = maxFiles > 0 ? usedFiles * 100d / maxFiles : 0, byMediaType = byType, uploadsByMonth = monthly, topUploaders = top });
});

app.MapGet("/api/v1/media/quota", async (MediaDb db, IRequestIdentity identity, CancellationToken ct) =>
{
    if (identity.TenantId is null) return Results.Forbid();
    var quota = await db.StoreQuotas.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == identity.TenantId, ct);
    return Results.Ok(quota is null ? new { tenantId = identity.TenantId, usedBytes = 0L, usedFiles = 0L, maxBytes = 0L, maxFiles = 0L } : new { tenantId = quota.TenantId, usedBytes = quota.UsedBytes, usedFiles = quota.UsedFiles, maxBytes = quota.MaxBytes, maxFiles = quota.MaxFiles });
});

app.MapPut("/api/v1/media/quota", async (SetQuotaRequest request, MediaDb db, IRequestIdentity identity, CancellationToken ct) =>
{
    if (ApiAuth.Require(identity, "quota") is { } denied) return denied;
    if (request.MaxBytes < 1 || request.MaxFiles < 1) return ApiErrors.BadRequest("invalid_quota");
    var quota = await db.StoreQuotas.SingleOrDefaultAsync(x => x.TenantId == identity.TenantId, ct);
    if (quota is null) { quota = new StoreQuota { TenantId = identity.TenantId }; db.StoreQuotas.Add(quota); }
    if (request.MaxBytes < quota.UsedBytes || request.MaxFiles < quota.UsedFiles) return ApiErrors.Conflict("quota_below_usage");
    quota.MaxBytes = request.MaxBytes; quota.MaxFiles = request.MaxFiles; quota.UpdatedAt = DateTimeOffset.UtcNow; await db.SaveChangesAsync(ct);
    return Results.Ok(new { tenantId = quota.TenantId, usedBytes = quota.UsedBytes, usedFiles = quota.UsedFiles, maxBytes = quota.MaxBytes, maxFiles = quota.MaxFiles });
});

app.MapGet("/api/v1/media/{id:guid}/playback", async (Guid id, MediaDb db, IRequestIdentity identity, IMediaAuthorization auth, CancellationToken ct) =>
{
    var asset = await db.MediaAssets.AsNoTracking().Include(x => x.Variants).SingleOrDefaultAsync(x => x.Id == id && !x.IsDeleted, ct);
    if (asset is null) return ApiErrors.NotFound();
    if (!ModerationDeliveryAllowed(asset, identity)) return ApiErrors.NotFound();
    if (!asset.IsPublic && !await auth.CanAccessAsync(asset, identity.OwnerId, identity.TenantId, ct)) return ApiAuth.DenyAccess(identity);
    var fallback = asset.Variants.FirstOrDefault(x => x.Name == "mp4")?.Name ?? "original";
    return Results.Ok(new { hlsMasterUrl = asset.HlsMasterStorageKey is null ? null : $"/api/v1/media/{id}/hls/master.m3u8", fallbackMp4Url = $"/api/v1/media/{id}/variants/{fallback}", posterUrl = asset.DefaultPosterStorageKey is null ? null : $"/api/v1/media/{id}/posters/default", placeholder = asset.Placeholder, durationSeconds = asset.DurationSeconds, aspectRatio = asset.AspectRatio, waveformUrl = asset.Variants.FirstOrDefault(x => x.Name == "waveform") is { } waveform ? $"/api/v1/media/{id}/variants/{waveform.Name}" : null, seekSpriteUrl = asset.Variants.FirstOrDefault(x => x.Name == "seek-sprite") is { } sprite ? $"/api/v1/media/{id}/variants/{sprite.Name}" : null, seekVttUrl = asset.Variants.FirstOrDefault(x => x.Name == "seek-vtt") is { } vtt ? $"/api/v1/media/{id}/variants/{vtt.Name}" : null, hoverPreviewUrl = asset.Variants.FirstOrDefault(x => x.Name == "hover-preview") is { } hover ? $"/api/v1/media/{id}/variants/{hover.Name}" : null });
});

app.MapGet("/api/v1/media/{id:guid}/posters", async (Guid id, MediaDb db, IRequestIdentity identity, IMediaAuthorization auth, CancellationToken ct) =>
{
    var asset = await db.MediaAssets.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && !x.IsDeleted, ct);
    if (asset is null) return ApiErrors.NotFound();
    if (!ModerationDeliveryAllowed(asset, identity)) return ApiErrors.NotFound();
    if (!asset.IsPublic && !await auth.CanAccessAsync(asset, identity.OwnerId, identity.TenantId, ct)) return ApiAuth.DenyAccess(identity);
    var names = string.IsNullOrWhiteSpace(asset.PosterKeysJson) ? new List<string>() : System.Text.Json.JsonSerializer.Deserialize<List<string>>(asset.PosterKeysJson) ?? new List<string>();
    return Results.Ok(new { defaultPoster = asset.DefaultPosterStorageKey is null ? null : $"/api/v1/media/{id}/posters/default", posters = names.Select(x => new { name = x, url = $"/api/v1/media/{id}/posters/{Uri.EscapeDataString(x)}" }) });
});

app.MapMethods("/api/v1/media/{id:guid}/posters/{name}", getAndHead, async (Guid id, string name, MediaDb db, IObjectStorage storage, IRequestIdentity identity, IMediaAuthorization auth, HttpResponse response, HttpContext http, ILogger<Program> logger, CancellationToken ct) =>
{
    var asset = await db.MediaAssets.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && !x.IsDeleted, ct);
    if (asset is null) return ApiErrors.NotFound();
    if (!ModerationDeliveryAllowed(asset, identity)) return ApiErrors.NotFound();
    if (!asset.StorageProvider.Equals(storage.ProviderName, StringComparison.OrdinalIgnoreCase)) return ApiErrors.NotFound();
    if (!asset.IsPublic && !await auth.CanAccessAsync(asset, identity.OwnerId, identity.TenantId, ct)) return ApiAuth.DenyAccess(identity);
    var isDefault = name.Equals("default", StringComparison.OrdinalIgnoreCase);
    var selected = isDefault ? asset.DefaultPosterStorageKey : name;
    if (string.IsNullOrWhiteSpace(selected)) return ApiErrors.NotFound();
    var names = string.IsNullOrWhiteSpace(asset.PosterKeysJson) ? [] : System.Text.Json.JsonSerializer.Deserialize<List<string>>(asset.PosterKeysJson) ?? [];
    var isGeneratedPoster = System.Text.RegularExpressions.Regex.IsMatch(selected, "^poster-[0-9]+$") && names.Contains(selected, StringComparer.Ordinal);
    var key = isGeneratedPoster ? $"posters/{id:N}/{selected}.jpg" : isDefault ? selected : null;
    if (key is null) return ApiErrors.NotFound();
    ApplyCacheHeaders(response, asset.IsPublic); response.Headers.XContentTypeOptions = "nosniff";
    if (HttpMethods.IsHead(http.Request.Method)) return HeadOnly(response, "image/jpeg", null, false);
    try { return Results.File(await storage.OpenReadAsync(key, ct), "image/jpeg"); }
    catch (Exception ex) when (StorageObjectNotFound.IsMissing(ex)) { return StorageMissing(http, logger, "poster", ex); }
});

app.MapPost("/api/v1/media/{id:guid}/cover", async (Guid id, HttpRequest httpRequest, MediaDb db, IRequestIdentity identity, IMediaAuthorization auth, MediaService mediaService, IObjectStorage storage, CancellationToken ct) =>
{
    if (ApiAuth.Require(identity, "manage") is { } denied) return denied;
    var asset = await db.MediaAssets.SingleOrDefaultAsync(x => x.Id == id && x.TenantId == identity.TenantId && !x.IsDeleted, ct);
    if (asset is null) return ApiErrors.NotFound();
    if (!await auth.CanAccessAsync(asset, identity.OwnerId, identity.TenantId, ct)) return ApiAuth.DenyAccess(identity);
    string? chosenKey = null;
    var validateStoredCover = false;
    Guid? stagedSessionId = null;
    async Task CleanupStagedUploadAsync() { if (stagedSessionId is Guid stagedId) try { await mediaService.CancelAsync(stagedId, identity.OwnerId, identity.TenantId, CancellationToken.None); } catch { } }
    if (httpRequest.HasFormContentType)
    {
        if (ApiAuth.Require(identity, "upload") is { } deniedUpload) return deniedUpload;
        if (httpRequest.ContentLength is long requestLength && identity is IUploadTokenContext uploadToken && uploadToken.MaxBytes > 0 && requestLength > uploadToken.MaxBytes + 65536) return ApiErrors.BadRequest("custom_cover_rejected");
        var form = await httpRequest.ReadFormAsync(ct);
        var file = form.Files.GetFile("file");
        if (file is null || file.Length <= 0) return ApiErrors.BadRequest("custom_cover_file_required");
        try
        {
            var session = await mediaService.CreateUploadAsync(new CreateUploadRequest(file.FileName, file.Length, file.ContentType, identity.OwnerId, identity.TenantId), ct);
            stagedSessionId = session.Id;
            await using (var stream = file.OpenReadStream()) await mediaService.AppendAsync(session.Id, stream, 0, ct);
            var uploaded = await mediaService.CompleteAsync(session.Id, ct, requireImage: true);
            chosenKey = uploaded.OriginalStorageKey;
            validateStoredCover = true;
        }
        catch (MediaValidationException ex) { await CleanupStagedUploadAsync(); return ApiErrors.BadRequest(ex.Code); }
        catch (QuotaExceededException) { await CleanupStagedUploadAsync(); return ApiErrors.Error(413, "quota_exceeded"); }
        catch (InvalidOperationException) { await CleanupStagedUploadAsync(); return ApiErrors.BadRequest("custom_cover_rejected"); }
        catch (UnauthorizedAccessException ex) { await CleanupStagedUploadAsync(); return ApiErrors.FromUnauthorized(ex, ApiErrors.NotFound()); }
    }
    else
    {
        var request = await httpRequest.ReadFromJsonAsync<CoverRequest>(cancellationToken: ct);
        if (request?.MediaId is Guid coverId)
        {
            var cover = await db.MediaAssets.SingleOrDefaultAsync(x => x.Id == coverId && x.TenantId == identity.TenantId && !x.IsDeleted && x.MediaType == MediaType.Image && x.ProcessingStatus == ProcessingStatus.Completed, ct);
            if (cover is null) return ApiErrors.BadRequest("cover_media_not_found");
            if (!await auth.CanAccessAsync(cover, identity.OwnerId, identity.TenantId, ct)) return ApiAuth.DenyAccess(identity);
            chosenKey = cover.OriginalStorageKey;
            validateStoredCover = true;
        }
        else
        {
            var names = string.IsNullOrWhiteSpace(asset.PosterKeysJson) ? new List<string>() : System.Text.Json.JsonSerializer.Deserialize<List<string>>(asset.PosterKeysJson) ?? new List<string>();
            if (string.IsNullOrWhiteSpace(request?.PosterName) || !names.Contains(request.PosterName, StringComparer.Ordinal)) return ApiErrors.BadRequest("poster_not_found");
            chosenKey = $"posters/{id:N}/{request.PosterName}.jpg";
        }
    }
    if (string.IsNullOrWhiteSpace(chosenKey) || (validateStoredCover && !await storage.ExistsAsync(chosenKey, ct))) return ApiErrors.BadRequest("cover_media_not_found");
    asset.DefaultPosterStorageKey = chosenKey; asset.UpdatedAt = DateTimeOffset.UtcNow; await db.SaveChangesAsync(ct);
    return Results.Ok(new { id, poster = $"/api/v1/media/{id}/posters/default" });
}).RequireRateLimiting("upload-session");

static string EncodeCursor(DateTimeOffset createdAt, Guid id) => Convert.ToBase64String(Encoding.UTF8.GetBytes(createdAt.ToUnixTimeMilliseconds() + ":" + id.ToString("N")));

static bool TryDecodeCursor(string value, out DateTimeOffset createdAt, out Guid id)
{
    createdAt = default;
    id = default;
    try
    {
        var parts = Encoding.UTF8.GetString(Convert.FromBase64String(value)).Split(':', 2);
        return parts.Length == 2 && long.TryParse(parts[0], out var millis) && Guid.TryParse(parts[1], out id) && (createdAt = DateTimeOffset.FromUnixTimeMilliseconds(millis)) == createdAt;
    }
    catch (FormatException) { return false; }
}

static IQueryable<MediaAsset> ApplyMediaFilters(IQueryable<MediaAsset> query, MediaListQuery filters)
{
    if (filters.MediaType is not null) query = query.Where(x => x.MediaType == filters.MediaType);
    if (filters.Status is not null) query = query.Where(x => x.ProcessingStatus == filters.Status);
    if (!string.IsNullOrWhiteSpace(filters.MimeType)) query = query.Where(x => x.DetectedMimeType == filters.MimeType);
    if (!string.IsNullOrWhiteSpace(filters.FileName)) query = query.Where(x => EF.Functions.ILike(x.OriginalFileName, $"%{filters.FileName.Trim()}%"));
    if (!string.IsNullOrWhiteSpace(filters.Tags)) query = query.Where(x => EF.Functions.ILike(x.TagsJson, $"%{filters.Tags.Trim()}%"));
    if (filters.MinSize is not null) query = query.Where(x => x.FileSize >= filters.MinSize);
    if (filters.MaxSize is not null) query = query.Where(x => x.FileSize <= filters.MaxSize);
    if (filters.CreatedFrom is not null) query = query.Where(x => x.CreatedAt >= filters.CreatedFrom);
    if (filters.CreatedTo is not null) query = query.Where(x => x.CreatedAt <= filters.CreatedTo);
    if (!string.IsNullOrWhiteSpace(filters.UploadedBy)) query = query.Where(x => x.OwnerId == filters.UploadedBy);
    return query;
}

static IQueryable<MediaAsset> ApplyMediaSort(IQueryable<MediaAsset> query, string? sort) => sort?.ToLowerInvariant() switch
{
    "created_asc" => query.OrderBy(x => x.CreatedAt).ThenBy(x => x.Id),
    "size_asc" => query.OrderBy(x => x.FileSize).ThenBy(x => x.Id),
    "size_desc" => query.OrderByDescending(x => x.FileSize).ThenBy(x => x.Id),
    "name_asc" => query.OrderBy(x => x.OriginalFileName).ThenBy(x => x.Id),
    "name_desc" => query.OrderByDescending(x => x.OriginalFileName).ThenBy(x => x.Id),
    "sort_asc" => query.OrderBy(x => x.SortOrder).ThenBy(x => x.CreatedAt),
    _ => query.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
};

static int HammingDistance(string a, string b) => System.Numerics.BitOperations.PopCount(Convert.ToUInt64(a, 16) ^ Convert.ToUInt64(b, 16));

static string GetTenantPartition(HttpContext context) => context.RequestServices.GetService<IRequestIdentity>()?.TenantId ?? context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

static RateLimitPartition<string> CreateRateLimitPartition(HttpContext context, string setting, int fallback, string store)
{
    var key = setting + ":" + GetTenantPartition(context);
    var limit = context.RequestServices.GetRequiredService<IConfiguration>().GetValue<int?>(setting) ?? fallback;
    if (store.Equals("Database", StringComparison.OrdinalIgnoreCase))
        return RateLimitPartition.Get(key, _ => context.RequestServices.GetRequiredService<DatabaseRateLimiterStore>().Get(key, limit, TimeSpan.FromMinutes(1)));
    return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions { PermitLimit = limit, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
}

static IReadOnlyList<string> ReadCountries(string value) { try { return System.Text.Json.JsonSerializer.Deserialize<List<string>>(string.IsNullOrWhiteSpace(value) ? "[]" : value) ?? new List<string>(); } catch (System.Text.Json.JsonException) { return new List<string>(); } }

static IReadOnlyList<string> ReadTags(string value) => ReadCountries(value); // same JSON string-list format

static MediaDto ToMediaDto(MediaAsset asset, string? publicBaseUrl = null)
{
    var posters = string.IsNullOrWhiteSpace(asset.PosterKeysJson) ? new List<string>() : System.Text.Json.JsonSerializer.Deserialize<List<string>>(asset.PosterKeysJson) ?? new List<string>();
    return new MediaDto(asset.Id, asset.OwnerId ?? "", asset.OriginalFileName, asset.DetectedMimeType, asset.FileSize, asset.MediaType, asset.ProcessingStatus, asset.Width, asset.Height, asset.DurationSeconds, asset.HasAudio, asset.AspectRatio, asset.Placeholder, asset.DominantColor, asset.HlsMasterStorageKey is null ? null : $"/api/v1/media/{asset.Id}/playback", asset.DefaultPosterStorageKey is null ? null : $"/api/v1/media/{asset.Id}/posters/default", posters.Select(x => $"/api/v1/media/{asset.Id}/posters/{Uri.EscapeDataString(x)}").ToList(), asset.Variants.Select(v => new VariantDto(v.Name, v.ContentType, v.Size, v.Width, v.Height, $"/api/v1/media/{asset.Id}/variants/{v.Name}")).ToList(), asset.ProcessingSteps.Select(x => new ProcessingStepDto(x.Step, x.Status, x.Attempts, x.LastError, x.StartedAt, x.CompletedAt)).ToList(), asset.ModerationState, asset.ExpiresAt, asset.FocalX, asset.FocalY, ReadCountries(asset.BlockedCountriesJson), asset.MinViewerAge, asset.IsAiGenerated, asset.Label, asset.IsPublic ? PublicUrlsFor(asset, publicBaseUrl) : null, asset.IsPending, asset.AltText, asset.Title, ReadTags(asset.TagsJson), asset.SortOrder, asset.IsPublic, asset.ApplyWatermark);
}

static Dictionary<string, string> PublicUrlsFor(MediaAsset asset, string? publicBaseUrl)
{
    var root = $"{publicBaseUrl?.TrimEnd('/')}/api/v1/media/{asset.Id}";
    var urls = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var v in asset.Variants)
    {
        if (v.Name == "hls-master") urls[v.Name] = root + "/hls/master.m3u8";
        else if (v.Name.StartsWith("watermarked-hls-", StringComparison.Ordinal)) continue;
        else if (v.Name.StartsWith("hls-", StringComparison.Ordinal)) urls[v.Name] = root + "/hls/" + v.Name[4..] + "/index.m3u8";
        else urls[v.Name] = root + "/variants/" + Uri.EscapeDataString(v.Name);
    }
    if (asset.DefaultPosterStorageKey is not null) urls["poster"] = root + "/posters/default";
    return urls;
}

static async Task<IResult> LegalNoticeAsync(Guid id, JsonElement body, ModerationState target, string reason, string eventType, MediaDb db, IRequestIdentity identity, CancellationToken ct)
{
    if (ApiAuth.Require(identity, "moderate") is { } denied) return denied;
    var asset = await db.MediaAssets.SingleOrDefaultAsync(x => x.Id == id && x.TenantId == identity.TenantId && !x.IsDeleted, ct);
    if (asset is null) return ApiErrors.NotFound();
    var claimant = body.TryGetProperty("claimantReference", out var cr) && cr.ValueKind == JsonValueKind.String ? cr.GetString() : null;
    var notes = body.TryGetProperty("notes", out var nt) && nt.ValueKind == JsonValueKind.String ? nt.GetString() : null;
    if (string.IsNullOrWhiteSpace(claimant) || claimant.Length > 256 || notes?.Length > 4000) return ApiErrors.BadRequest("invalid_notice");
    var payload = JsonSerializer.Serialize(new { id, reasonCode = reason, claimantReference = claimant, notes });
    if (!await db.OutboxEvents.AnyAsync(x => x.EventType == eventType && x.TenantId == identity.TenantId && x.PayloadJson == payload, ct))
    {
        var from = asset.ModerationState; asset.ModerationState = target; asset.ModerationReason = reason; asset.ModeratedAt = DateTimeOffset.UtcNow; asset.ModeratedBy = identity.OwnerId; asset.UpdatedAt = DateTimeOffset.UtcNow;
        db.MediaModerationEvents.Add(new MediaModerationEvent { MediaAssetId = id, TenantId = identity.TenantId, FromState = from, ToState = target, ReasonCode = reason, Actor = identity.OwnerId, Source = eventType });
        if (eventType == "media-counter-notice") db.MediaCounterNotices.Add(new MediaCounterNotice { MediaAssetId = id, TenantId = identity.TenantId, ClaimantReference = claimant, Notes = notes, SubmittedBy = identity.OwnerId });
        db.MediaAuditLogs.Add(new MediaAuditLog { Action = eventType, MediaAssetId = id, OwnerId = identity.OwnerId, TenantId = identity.TenantId, DetailsJson = payload });
        db.OutboxEvents.Add(new OutboxEvent { EventType = eventType, TenantId = identity.TenantId, PayloadJson = payload });
        await db.SaveChangesAsync(ct);
    }
    return Results.Ok(new { asset.Id, asset.ModerationState, asset.ModerationReason, asset.ModeratedAt, asset.ModeratedBy });
}

static async Task<IResult> UpdateModerationAsync(Guid id, ModerationState target, ModerationActionRequest? request, MediaDb db, IRequestIdentity identity, CancellationToken ct)
{
    if (ApiAuth.Require(identity, "moderate") is { } denied) return denied;
    var asset = await db.MediaAssets.SingleOrDefaultAsync(x => x.Id == id && x.TenantId == identity.TenantId && !x.IsDeleted, ct);
    if (asset is null) return ApiErrors.NotFound();
    var from = asset.ModerationState;
    var eventId = Guid.NewGuid();
    var reason = string.IsNullOrWhiteSpace(request?.ReasonCode) ? (target == ModerationState.Approved ? "approved" : target == ModerationState.Blocked ? "blocked" : "manual_hold") : request!.ReasonCode.Trim();
    if (reason.Length > 64) return ApiErrors.BadRequest("invalid_reason_code");
    asset.ModerationState = target; asset.ModerationReason = reason; asset.ModeratedAt = DateTimeOffset.UtcNow; asset.ModeratedBy = identity.OwnerId; asset.UpdatedAt = DateTimeOffset.UtcNow;
    db.MediaModerationEvents.Add(new MediaModerationEvent { Id = eventId, MediaAssetId = id, TenantId = identity.TenantId, FromState = from, ToState = target, ReasonCode = reason, Actor = identity.OwnerId, Source = "manual" });
    db.MediaAuditLogs.Add(new MediaAuditLog { Action = "moderation_" + target.ToString().ToLowerInvariant(), MediaAssetId = id, OwnerId = identity.OwnerId, TenantId = identity.TenantId, DetailsJson = System.Text.Json.JsonSerializer.Serialize(new { from, to = target, reasonCode = reason, eventId }) });
    if (target == ModerationState.Blocked && request?.AddToBlocklist == true && !string.IsNullOrWhiteSpace(asset.ContentHash))
        db.BlockedHashes.Add(new BlockedHash { Sha256 = asset.ContentHash, ReasonCode = reason, AddedBy = identity.OwnerId });
    var eventType = target switch { ModerationState.Approved => "media-approved", ModerationState.PendingReview => "media-held", _ => "media-blocked" };
    db.OutboxEvents.Add(new OutboxEvent { EventType = eventType, TenantId = identity.TenantId, PayloadJson = System.Text.Json.JsonSerializer.Serialize(new { id, eventId, reasonCode = reason }) });
    await db.SaveChangesAsync(ct);
    return Results.Ok(new { asset.Id, asset.ModerationState, asset.ModerationReason, asset.ModeratedAt, asset.ModeratedBy, eventId });
}

static bool ModerationDeliveryAllowed(MediaAsset asset, IRequestIdentity identity)
{
    if (asset.ExpiresAt is not null && asset.ExpiresAt <= DateTimeOffset.UtcNow) return false;
    if (asset.ModerationState != ModerationState.Approved && !identity.Scopes.Contains("moderate")) return false;
    var countries = ReadCountries(asset.BlockedCountriesJson);
    if (countries.Count > 0 && !identity.Scopes.Contains("manage"))
    {
        var country = asset.IsPublic ? identity.ViewerCountry ?? identity.TrustedViewerCountry : identity.ViewerCountry;
        if (string.IsNullOrWhiteSpace(country) && !identity.RestrictionOnMissingClaims.Equals("Allow", StringComparison.OrdinalIgnoreCase)) return false;
        if (country is not null && countries.Contains(country, StringComparer.OrdinalIgnoreCase)) return false;
    }
    if (asset.MinViewerAge is not null && !identity.Scopes.Contains("manage") && (identity.ViewerAge is null && !identity.RestrictionOnMissingClaims.Equals("Allow", StringComparison.OrdinalIgnoreCase) || identity.ViewerAge is not null && identity.ViewerAge < asset.MinViewerAge)) return false;
    return true;
}

static void ApplyCacheHeaders(HttpResponse response, bool isPublic)
{
    var services = response.HttpContext.RequestServices;
    var configuration = services.GetRequiredService<IConfiguration>();
    if (!isPublic) { response.Headers.CacheControl = "private, max-age=3600"; return; }
    var maxAge = Math.Max(0, configuration.GetValue<int?>("Delivery:PublicMaxAgeSeconds") ?? 86400);
    response.Headers.CacheControl = maxAge == 0 ? "public, max-age=0, must-revalidate" : "public, max-age=" + maxAge;
    if ((configuration.GetSection("Delivery:AllowedReferers").Get<string[]>() ?? []).Length > 0) response.Headers.Append("Vary", "Referer, Origin");
}

static IResult HeadOnly(HttpResponse response, string contentType, long? size, bool ranges)
{
    response.ContentType = contentType;
    if (size is not null) response.ContentLength = size;
    if (ranges) response.Headers.AcceptRanges = "bytes";
    return Results.Empty;
}

static bool SetDeliveryHeaders(HttpResponse response, MediaAsset asset, string variantName, string contentType, long size)
{
    var etag = $"\"{asset.ContentHash ?? asset.Id.ToString("N")}-{variantName}\"";
    response.Headers.ETag = etag;
    ApplyCacheHeaders(response, asset.IsPublic);
    response.Headers.XContentTypeOptions = "nosniff";
    var inlinePdf = contentType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase) && response.HttpContext.RequestServices.GetRequiredService<IConfiguration>().GetValue<bool>("Media:Documents:InlinePdf"); var disposition = contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) || contentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase) || contentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) || inlinePdf ? "inline" : "attachment";
    response.Headers.ContentDisposition = $"{disposition}; filename=\"{SafeFileName(asset.OriginalFileName)}\"";
    return response.HttpContext.Request.Headers.IfNoneMatch.Any(x => x == etag);
}

static string SafeFileName(string value)
{
    var name = Path.GetFileName(value);
    var chars = name.Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_').ToArray();
    return new string(chars).Trim('_') is { Length: > 0 } safe ? safe : "media";
}

app.MapPost("/api/v1/media/confirm", async (ConfirmMediaRequest request, MediaDb db, IRequestIdentity identity, IOptions<MediaExpiryOptions> expiryOptions, CancellationToken ct) =>
{
    if (ApiAuth.Require(identity, "manage") is { } denied) return denied;
    if (request.Ids is null || request.Ids.Count > 200 || request.Ids.Distinct().Count() != request.Ids.Count) return ApiErrors.BadRequest("invalid_batch");
    var ids = request.Ids!; var tenant = identity.TenantId!;
    var now = DateTimeOffset.UtcNow; var maxDays = Math.Max(1, expiryOptions.Value.MaxDays);
    var expiry = request.ExpiresInHours is null ? (DateTimeOffset?)null : now.AddHours(Math.Clamp(request.ExpiresInHours.Value, 1, maxDays * 24));
    var candidates = await db.MediaAssets.Where(x => ids.Contains(x.Id) && x.TenantId == tenant && !x.IsDeleted && x.ModerationState != ModerationState.Blocked && (x.ExpiresAt == null || x.ExpiresAt > now)).ToListAsync(ct);
    foreach (var a in candidates) { a.IsPending = false; a.ExpiresAt = expiry; }
    await db.SaveChangesAsync(ct); return Results.Ok(new { confirmed = candidates.Select(x => x.Id).ToArray(), unavailable = ids.Except(candidates.Select(x => x.Id)).ToArray() });
});

app.MapPost("/api/v1/media/signed-urls", async (SignedUrlsRequest request, MediaDb db, IRequestIdentity identity, IMediaAuthorization auth, IOptions<WatermarkOptions> watermarkOptions, IConfiguration config, CancellationToken ct) =>
{
    if (ApiAuth.Require(identity, "read") is { } denied) return denied;
    if (request.Ids is null || request.Ids.Count > 100) return ApiErrors.BadRequest("invalid_batch");
    var ttl = Math.Clamp(request.TtlSeconds, 1, 3600); var exp = DateTimeOffset.UtcNow.AddSeconds(ttl).ToUnixTimeSeconds(); var name = string.IsNullOrWhiteSpace(request.Variant) ? "original" : request.Variant.Trim();
    var secret = config["Delivery:SigningSecret"]; if (!DeliveryPolicy.IsValidSecret(secret)) return ApiErrors.Error(503, "signing_unavailable");
    var rows = await db.MediaAssets.AsNoTracking().Include(x => x.Variants).Where(x => request.Ids.Contains(x.Id) && x.TenantId == identity.TenantId && !x.IsDeleted && (x.ExpiresAt == null || x.ExpiresAt > DateTimeOffset.UtcNow) && x.ModerationState == ModerationState.Approved).ToListAsync(ct);
    var allowed = new List<Guid>();
    foreach (var asset in rows)
    {
        if (!await auth.CanAccessAsync(asset, identity.OwnerId, identity.TenantId, ct)) continue;
        var effectiveName = name;
        if (watermarkOptions.Value.Mode.Equals("DownloadsOnly", StringComparison.OrdinalIgnoreCase) && !identity.Scopes.Contains("manage"))
        {
            if (effectiveName.Equals("original", StringComparison.OrdinalIgnoreCase)) continue;
            if (effectiveName.Equals("mp4", StringComparison.OrdinalIgnoreCase)) effectiveName = "watermarked-mp4";
        }
        if (!effectiveName.Equals("original", StringComparison.OrdinalIgnoreCase) && !asset.Variants.Any(x => x.Name == effectiveName)) continue;
        allowed.Add(asset.Id);
    }
    var values = allowed.ToDictionary(id => id, id => { var path = $"/api/v1/media/download/{id}/{Uri.EscapeDataString(name)}"; var sig = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret!), Encoding.UTF8.GetBytes($"{path}|{exp}"))).ToLowerInvariant(); return $"{config["Delivery:PublicBaseUrl"] ?? ""}{path}?expires={exp}&signature={sig}"; });
    db.MediaAuditLogs.Add(new MediaAuditLog { TenantId = identity.TenantId, OwnerId = identity.OwnerId, Action = "signed_urls_created", DetailsJson = JsonSerializer.Serialize(new { request.Ids, variant = name, ttlSeconds = ttl }) }); await db.SaveChangesAsync(ct); return Results.Ok(new { urls = values, unavailable = request.Ids.Except(allowed).ToArray(), expiresAt = DateTimeOffset.FromUnixTimeSeconds(exp) });
});

app.MapPost("/api/v1/media/erase", async (EraseRequest request, MediaDb db, IRequestIdentity identity, IOptions<EraseOptions> options, CancellationToken ct) =>
{
    if (ApiAuth.Require(identity, "erase") is { } denied) return denied;
    var target = request.Target?.ToLowerInvariant(); if (target is not ("tenant" or "uploader")) return ApiErrors.BadRequest("invalid_target");
    if (target == "uploader" && string.IsNullOrWhiteSpace(request.UploadedBy)) return ApiErrors.BadRequest("uploaded_by_required");
    var id = target == "tenant" ? identity.TenantId! : request.UploadedBy!; if (!string.Equals(request.Confirm, $"{target}:{id}", StringComparison.Ordinal)) return ApiErrors.BadRequest("confirmation_mismatch");
    var days = Math.Clamp(request.GraceDays ?? options.Value.DefaultGraceDays, 0, options.Value.MaxGraceDays); if (request.DryRun) { var q = db.MediaAssets.AsNoTracking().Where(x => x.TenantId == identity.TenantId && !x.IsDeleted); if (target == "uploader") q = q.Where(x => x.OwnerId == request.UploadedBy); var counts = await q.GroupBy(x => 1).Select(g => new { assets = g.Count(), bytes = g.Sum(x => x.FileSize), variants = g.SelectMany(x => x.Variants).Count(), exports = db.ExportJobs.Count(e => e.TenantId == identity.TenantId && e.Status != AccountJobStatus.Completed) }).SingleOrDefaultAsync(ct); return Results.Ok(counts is null ? new { assets = 0, bytes = 0L, variants = 0, exports = 0 } : counts); } var active = await db.EraseJobs.AnyAsync(x => x.TenantId == identity.TenantId && x.Target == target && x.UploadedBy == (target == "uploader" ? request.UploadedBy : null) && (x.Status == AccountJobStatus.Pending || x.Status == AccountJobStatus.Running), ct); if (active) return ApiErrors.Conflict("active_erase_exists");
    var job = new EraseJob { TenantId = identity.TenantId, Target = target, UploadedBy = target == "uploader" ? request.UploadedBy : null, Reason = request.Reason ?? "", GraceUntil = DateTimeOffset.UtcNow.AddDays(days) }; db.EraseJobs.Add(job); await db.SaveChangesAsync(ct); var marked = db.MediaAssets.Where(x => x.TenantId == identity.TenantId && !x.IsDeleted); if (target == "uploader") marked = marked.Where(x => x.OwnerId == request.UploadedBy); await marked.ExecuteUpdateAsync(x => x.SetProperty(a => a.IsDeleted, true).SetProperty(a => a.DeletedAt, DateTimeOffset.UtcNow).SetProperty(a => a.EraseJobId, job.Id), ct); return Results.Accepted($"/api/v1/media/erase/{job.Id}", new { job.Id, job.Status, job.GraceUntil });
}).RequireRateLimiting("account-erase");
app.MapGet("/api/v1/media/erase/{id:guid}", async (Guid id, MediaDb db, IRequestIdentity identity, CancellationToken ct) => { if (ApiAuth.Require(identity, "erase") is { } denied) return denied; var j = await db.EraseJobs.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.TenantId == identity.TenantId, ct); return j is null ? ApiErrors.NotFound() : Results.Ok(new AccountJobDto(j.Id,j.Status,j.AssetCount,j.DeletedAssetCount,j.DeletedBytes,j.FileCount,0,0,0,j.GraceUntil,null,j.LastError)); });
app.MapPost("/api/v1/media/erase/{id:guid}/cancel", async (Guid id, MediaDb db, IRequestIdentity identity, CancellationToken ct) => { if (ApiAuth.Require(identity, "erase") is { } denied) return denied; var j=await db.EraseJobs.SingleOrDefaultAsync(x=>x.Id==id&&x.TenantId==identity.TenantId,ct); if(j is null)return ApiErrors.NotFound(); if(j.Status is not (AccountJobStatus.Pending or AccountJobStatus.Running) || j.GraceUntil<=DateTimeOffset.UtcNow)return Results.Conflict(new{error="erase_not_cancellable"}); var restore = db.MediaAssets.Where(x => x.TenantId == j.TenantId && x.IsDeleted && x.EraseJobId == j.Id); if (j.Target == "uploader") restore = restore.Where(x => x.OwnerId == j.UploadedBy); await restore.ExecuteUpdateAsync(x => x.SetProperty(a => a.IsDeleted, false).SetProperty(a => a.DeletedAt, (DateTimeOffset?)null).SetProperty(a => a.EraseJobId, (Guid?)null), ct); j.Status=AccountJobStatus.Cancelled;await db.SaveChangesAsync(ct);return Results.Ok(new{j.Id,j.Status}); });
app.MapPost("/api/v1/media/export", async (ExportRequest request, MediaDb db, IRequestIdentity identity, IOptions<ExportOptions> options, CancellationToken ct) => { if (ApiAuth.RequireAny(identity, "export", "manage") is { } denied) return denied;if(await db.ExportJobs.AnyAsync(x=>x.TenantId==identity.TenantId&&(x.Status==AccountJobStatus.Pending||x.Status==AccountJobStatus.Running),ct))return Results.Conflict(new{error="active_export_exists"});var j=new ExportJob{TenantId=identity.TenantId,UploadedBy=request.UploadedBy,CreatedFrom=request.CreatedFrom,CreatedTo=request.CreatedTo,MediaType=request.MediaType,EntityType=request.EntityType,EntityId=request.EntityId,FiltersJson=System.Text.Json.JsonSerializer.Serialize(request),ExpiresAt=DateTimeOffset.UtcNow.AddDays(options.Value.RetentionDays)};db.ExportJobs.Add(j);await db.SaveChangesAsync(ct);return Results.Accepted($"/api/v1/media/export/{j.Id}",new{j.Id,j.Status}); }).RequireRateLimiting("account-export");
app.MapGet("/api/v1/media/export/{id:guid}", async (Guid id, MediaDb db, IRequestIdentity identity, CancellationToken ct) => {if (ApiAuth.RequireAny(identity, "export", "manage") is { } denied) return denied;var j=await db.ExportJobs.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id&&x.TenantId==identity.TenantId,ct);return j is null?ApiErrors.NotFound():Results.Ok(new AccountJobDto(j.Id,j.Status,j.FileCount,j.FileCount,j.ExportBytes,j.FileCount,j.ExcludedCount,j.TotalBytes,j.ExportBytes,null,j.ExpiresAt,j.LastError));});
app.MapGet("/api/v1/media/export/{id:guid}/download", async (Guid id, MediaDb db, IRequestIdentity identity, IConfiguration config, CancellationToken ct) => { if (ApiAuth.RequireAny(identity, "export", "manage") is { } denied) return denied;var j=await db.ExportJobs.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id&&x.TenantId==identity.TenantId,ct);if(j is null||j.Status!=AccountJobStatus.Completed||j.StorageKey is null||j.ExpiresAt<DateTimeOffset.UtcNow)return ApiErrors.NotFound();var secret=config["Delivery:SigningSecret"];if(!DeliveryPolicy.IsValidSecret(secret))return ApiErrors.Error(503, "signing_unavailable");var exp=DateTimeOffset.UtcNow.AddMinutes(Math.Clamp(config.GetValue<int?>("Export:LinkTtlMinutes")??60,1,1440)).ToUnixTimeSeconds();var path=$"/api/v1/media/export/download/{id}";using var h=new HMACSHA256(Encoding.UTF8.GetBytes(secret!));var sig=Convert.ToHexString(h.ComputeHash(Encoding.UTF8.GetBytes($"{path}|{exp}"))).ToLowerInvariant();return Results.Ok(new ExportDownloadDto($"{config["Delivery:PublicBaseUrl"]??""}{path}?expires={exp}&signature={sig}",DateTimeOffset.FromUnixTimeSeconds(exp))); });
app.MapGet("/api/v1/media/export/download/{id:guid}", async (Guid id, long expires, string signature, MediaDb db, IObjectStorage storage, IConfiguration config, HttpContext http, CancellationToken ct) => {var path=$"/api/v1/media/export/download/{id}";var secret=config["Delivery:SigningSecret"];if(expires<DateTimeOffset.UtcNow.ToUnixTimeSeconds()||!DeliveryPolicy.IsValidSignature(signature)||!DeliveryPolicy.IsValidSecret(secret))return ApiErrors.InvalidLink(expires);using var h=new HMACSHA256(Encoding.UTF8.GetBytes(secret!));var expected=Convert.ToHexString(h.ComputeHash(Encoding.UTF8.GetBytes($"{path}|{expires}"))).ToLowerInvariant();if(!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected),Encoding.UTF8.GetBytes(signature)))return ApiErrors.InvalidLink(expires);var j=await db.ExportJobs.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id&&x.Status==AccountJobStatus.Completed,ct);if(j?.StorageKey is null||j.ExpiresAt<DateTimeOffset.UtcNow)return ApiErrors.NotFound();try{return Results.Stream(await storage.OpenReadAsync(j.StorageKey,ct),"application/zip",$"export-{id}.zip");}catch{return ApiErrors.NotFound();} });
app.MapGet("/api/v1/media/{id:guid}/share", async (Guid id, MediaDb db, IRequestIdentity identity, IMediaAuthorization auth, CancellationToken ct) => { if (ApiAuth.Require(identity, "read") is { } denied) return denied;var a=await db.MediaAssets.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id&&x.TenantId==identity.TenantId&&!x.IsDeleted&&(x.ExpiresAt==null||x.ExpiresAt>DateTimeOffset.UtcNow),ct);if(a is null||!ModerationDeliveryAllowed(a,identity))return ApiErrors.NotFound();if (!a.IsPublic&&!await auth.CanAccessAsync(a,identity.OwnerId,identity.TenantId,ct)) return ApiAuth.DenyAccess(identity);return Results.Ok(new{title=a.Title??a.OriginalFileName,description=a.AltText??a.Title??a.OriginalFileName,imageUrl=a.DefaultPosterStorageKey is null?null:$"/api/v1/media/{id}/posters/default",videoUrl=a.HlsMasterStorageKey is null?null:$"/api/v1/media/{id}/playback",width=a.Width,height=a.Height,duration=a.DurationSeconds,contentType=a.DetectedMimeType}); });
app.MapPost("/api/v1/media/{id:guid}/events", async (Guid id, PlaybackEventsRequest request, HttpRequest http, MediaDb db, IRequestIdentity identity, IOptions<PlaybackAnalyticsOptions> options, CancellationToken ct) => { if (ApiAuth.Require(identity, "read") is { } denied) return denied;if(http.ContentLength>options.Value.MaxPayloadBytes||request.Events is null||request.Events.Count<1||request.Events.Count>Math.Min(50,options.Value.MaxBatch)||request.Events.Any(x=>x.WatchedMs<0||x.WatchedMs>86400000||x.Position<0||x.Position>1||x.Type is not ("play" or "pause" or "ended" or "buffering" or "error" or "quality_change")))return Results.BadRequest(new{error="invalid_events"});var cutoff=DateTimeOffset.UtcNow.AddDays(-Math.Max(1,options.Value.RetentionDays));await db.MediaPlaybackStats.Where(x=>x.Hour<cutoff).ExecuteDeleteAsync(ct);var a=await db.MediaAssets.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id&&x.TenantId==identity.TenantId&&!x.IsDeleted&&(x.ExpiresAt==null||x.ExpiresAt>DateTimeOffset.UtcNow),ct);if(a is null)return ApiErrors.NotFound();var hour=new DateTimeOffset(DateTime.UtcNow.Year,DateTime.UtcNow.Month,DateTime.UtcNow.Day,DateTime.UtcNow.Hour,0,0,TimeSpan.Zero);var stat=await db.MediaPlaybackStats.SingleOrDefaultAsync(x=>x.MediaAssetId==id&&x.Hour==hour,ct);if(stat is null){stat=new MediaPlaybackStat{MediaAssetId=id,Hour=hour};db.MediaPlaybackStats.Add(stat);}foreach(var e in request.Events){stat.WatchSeconds+=e.WatchedMs/1000;if(e.Type=="play")stat.Plays++;if(e.Type=="ended"){stat.Completes++;stat.CompletionSum+=e.Position;stat.CompletionSamples++;}if(e.Type=="buffering")stat.BufferingCount++;if(e.Type=="error")stat.Errors++;}await db.SaveChangesAsync(ct);return Results.Accepted(); });
app.MapGet("/api/v1/media/{id:guid}/analytics", async (Guid id, DateTimeOffset? from, DateTimeOffset? to, MediaDb db, IRequestIdentity identity, IOptions<PlaybackAnalyticsOptions> options, CancellationToken ct) => {if (ApiAuth.RequireAny(identity, "read", "manage") is { } denied) return denied;var q=db.MediaPlaybackStats.AsNoTracking().Join(db.MediaAssets.Where(a=>a.TenantId==identity.TenantId),x=>x.MediaAssetId,a=>a.Id,(x,a)=>x).Where(x=>x.MediaAssetId==id);if(from!=null)q=q.Where(x=>x.Hour>=from);if(to!=null)q=q.Where(x=>x.Hour<=to);var rows=await q.OrderBy(x=>x.Hour).Take(10000).Select(x=>new{hour=x.Hour,plays=x.Plays,watchSeconds=x.WatchSeconds,completes=x.Completes,buffering=x.BufferingCount,errors=x.Errors,averageCompletion=x.CompletionSamples==0?0:x.CompletionSum/x.CompletionSamples}).ToListAsync(ct);return Results.Ok(new{series=rows,totals=new{plays=rows.Sum(x=>x.plays),watchSeconds=rows.Sum(x=>x.watchSeconds),completes=rows.Sum(x=>x.completes),buffering=rows.Sum(x=>x.buffering),errors=rows.Sum(x=>x.errors)}});});
app.MapGet("/api/v1/media/analytics/top", async (string? metric, int? days, MediaDb db, IRequestIdentity identity, CancellationToken ct) => {if (ApiAuth.RequireAny(identity, "read", "manage") is { } denied) return denied;if(metric is not ("plays" or "watchSeconds" or "completes" or "errors"))return Results.BadRequest(new{error="invalid_metric"});var since=DateTimeOffset.UtcNow.AddDays(-Math.Clamp(days??7,1,365));var rows=await db.MediaPlaybackStats.AsNoTracking().Join(db.MediaAssets.Where(a=>a.TenantId==identity.TenantId),x=>x.MediaAssetId,a=>a.Id,(x,a)=>x).Where(x=>x.Hour>=since).GroupBy(x=>x.MediaAssetId).Select(g=>new{id=g.Key,plays=g.Sum(x=>x.Plays),watchSeconds=g.Sum(x=>x.WatchSeconds),completes=g.Sum(x=>x.Completes),errors=g.Sum(x=>x.Errors)}).ToListAsync(ct);return Results.Ok(rows.OrderByDescending(x=>metric=="plays"?x.plays:metric=="watchSeconds"?x.watchSeconds:metric=="completes"?x.completes:x.errors).Take(100));});
app.MapPost("/api/v1/media/edits", async (CreateEditRequest request, MediaDb db, IRequestIdentity identity, IOptions<EditOptions> opts, CancellationToken ct) =>
{
    if (ApiAuth.RequireAny(identity, "edit", "manage") is { } denied) return denied;
    if (request.Edits.ValueKind != System.Text.Json.JsonValueKind.Object) return ApiErrors.BadRequest("invalid_edits");
    if (request.Preview && !opts.Value.PreviewEnabled) return ApiErrors.BadRequest("preview_disabled");
    var unsupported = EditFieldRegistry.Unsupported(request.Edits).FirstOrDefault();
    if (unsupported is not null) return ApiErrors.BadRequest("unsupported_edit_field", unsupported);
    var source = await db.MediaAssets.SingleOrDefaultAsync(x => x.Id == request.SourceMediaId && x.TenantId == identity.TenantId && !x.IsDeleted, ct);
    if (source is null) return ApiErrors.NotFound("referenced_media_not_allowed");
    if (source.MediaType != MediaType.Video || source.ProcessingStatus != ProcessingStatus.Completed) return ApiErrors.Conflict("source_not_ready");
    if (source.ModerationState is ModerationState.Blocked or ModerationState.PendingReview) return ApiErrors.Conflict("source_held");
    if (request.Edits.TryGetProperty("overlays", out var overlays) && overlays.ValueKind == System.Text.Json.JsonValueKind.Array)
    {
        if (overlays.GetArrayLength() > opts.Value.MaxOverlays) return ApiErrors.BadRequest("too_many_overlays");
        foreach (var overlay in overlays.EnumerateArray())
        {
            if (overlay.ValueKind != System.Text.Json.JsonValueKind.Object) return ApiErrors.BadRequest("invalid_overlay");
            if (!overlay.TryGetProperty("type", out var overlayType) || overlayType.ValueKind != System.Text.Json.JsonValueKind.String || overlayType.GetString() is not ("text" or "image")) return ApiErrors.BadRequest("invalid_overlay");
            if (overlayType.GetString() == "image")
            {
                if (!overlay.TryGetProperty("mediaId", out var imageId) || imageId.ValueKind != System.Text.Json.JsonValueKind.String || !Guid.TryParse(imageId.GetString(), out var imageAssetId)) return ApiErrors.BadRequest("invalid_overlay");
                if (!Fraction(overlay, "x", 0) || !Fraction(overlay, "y", 0) || !Range(overlay, "scale", .01, 1, .2) || !Range(overlay, "rotation", -180, 180, 0) || !NonNegative(overlay, "startMs", 0) || !NonNegative(overlay, "endMs", double.MaxValue)) return ApiErrors.BadRequest("invalid_overlay");
                var end = Number(overlay, "endMs", double.MaxValue); if (end < Number(overlay, "startMs", 0)) return ApiErrors.BadRequest("invalid_overlay");
                var overlayAsset = await db.MediaAssets.AsNoTracking().SingleOrDefaultAsync(x => x.Id == imageAssetId && x.TenantId == identity.TenantId && !x.IsDeleted, ct);
                if (overlayAsset?.ModerationState is ModerationState.Blocked or ModerationState.PendingReview) return ApiErrors.Conflict("source_held");
                if (overlayAsset is null || overlayAsset.MediaType != MediaType.Image || overlayAsset.ProcessingStatus != ProcessingStatus.Completed || overlayAsset.ExpiresAt <= DateTimeOffset.UtcNow || overlayAsset.ModerationState != ModerationState.Approved) return ApiErrors.NotFound("referenced_media_not_allowed");
            }
            if (overlay.TryGetProperty("font", out var font) && font.ValueKind != System.Text.Json.JsonValueKind.String) return ApiErrors.BadRequest("unknown_font");
            if (overlay.TryGetProperty("mediaId", out var overlayMedia) && overlayMedia.ValueKind == System.Text.Json.JsonValueKind.String && Guid.TryParse(overlayMedia.GetString(), out var overlayId))
            {
                var overlayAsset = await db.MediaAssets.AsNoTracking().SingleOrDefaultAsync(x => x.Id == overlayId && x.TenantId == identity.TenantId && !x.IsDeleted, ct);
                if (overlayAsset?.ModerationState is ModerationState.Blocked or ModerationState.PendingReview) return ApiErrors.Conflict("source_held");
                if (overlayAsset is null || overlayAsset.MediaType != MediaType.Image || overlayAsset.ProcessingStatus != ProcessingStatus.Completed || overlayAsset.ExpiresAt <= DateTimeOffset.UtcNow || overlayAsset.ModerationState != ModerationState.Approved) return ApiErrors.NotFound("referenced_media_not_allowed");
            }
        }
    }
    if (request.Edits.TryGetProperty("audio", out var audio) && audio.ValueKind == System.Text.Json.JsonValueKind.Object)
    {
        if (audio.TryGetProperty("keepOriginal", out var keepOriginal) && keepOriginal.ValueKind != JsonValueKind.True && keepOriginal.ValueKind != JsonValueKind.False) return ApiErrors.BadRequest("invalid_audio");
        if (audio.TryGetProperty("originalVolume", out var originalVolume) && (originalVolume.ValueKind != JsonValueKind.Number || originalVolume.GetDouble() is < 0 or > 2)) return ApiErrors.BadRequest("invalid_audio");
        if (!audio.TryGetProperty("tracks", out var tracks) || tracks.ValueKind != JsonValueKind.Array || tracks.GetArrayLength() > opts.Value.MaxAudioTracks) return ApiErrors.BadRequest("too_many_audio_tracks");
        foreach (var track in tracks.EnumerateArray())
        {
            if (track.ValueKind != System.Text.Json.JsonValueKind.Object || !track.TryGetProperty("mediaId", out var trackId) || !Guid.TryParse(trackId.GetString(), out var audioId)) return ApiErrors.BadRequest("invalid_audio_track");
            if (!track.TryGetProperty("role", out var role) || role.ValueKind != JsonValueKind.String || role.GetString() is not ("music" or "voiceover") || !Range(track, "volume", 0, 2, 1) || !NonNegative(track, "startOffsetMs", 0) || !NonNegative(track, "trimStartMs", 0) || !NonNegative(track, "trimEndMs", double.MaxValue) || !NonNegative(track, "fadeInMs", 0) || !NonNegative(track, "fadeOutMs", 0)) return ApiErrors.BadRequest("invalid_audio_track");
            var audioAsset = await db.MediaAssets.AsNoTracking().SingleOrDefaultAsync(x => x.Id == audioId && x.TenantId == identity.TenantId && !x.IsDeleted, ct);
            if (audioAsset?.ModerationState is ModerationState.Blocked or ModerationState.PendingReview) return ApiErrors.Conflict("source_held");
            if (audioAsset is null || audioAsset.MediaType != MediaType.Audio || audioAsset.ProcessingStatus != ProcessingStatus.Completed || audioAsset.ExpiresAt <= DateTimeOffset.UtcNow || audioAsset.ModerationState != ModerationState.Approved) return ApiErrors.NotFound("referenced_media_not_allowed");
        }
    }
    if (request.Edits.TryGetProperty("audio", out var legacyAudio) && legacyAudio.ValueKind == JsonValueKind.Array) return ApiErrors.BadRequest("unsupported_edit_field", "audio[]");
    if (request.Edits.TryGetProperty("output", out var output) && (output.ValueKind != JsonValueKind.Object || output.TryGetProperty("format", out var format) && (format.ValueKind != JsonValueKind.String || format.GetString() != "mp4"))) return ApiErrors.BadRequest("unsupported_edit_field", "output");
    if (request.Edits.TryGetProperty("crop", out var crop))
    {
        if (crop.ValueKind != System.Text.Json.JsonValueKind.Object) return ApiErrors.BadRequest("invalid_crop");
        var fractional = new[] { "x", "y", "width", "height" }.All(k => crop.TryGetProperty(k, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number);
        var named = crop.TryGetProperty("aspect", out var aspect) && aspect.ValueKind == System.Text.Json.JsonValueKind.String && crop.TryGetProperty("anchor", out var anchor) && anchor.ValueKind == System.Text.Json.JsonValueKind.String;
        if (!fractional && !named) return ApiErrors.BadRequest("invalid_crop");
        if (fractional && crop.EnumerateObject().Where(x => x.Name is "x" or "y" or "width" or "height").Any(x => x.Value.GetDouble() < 0 || x.Value.GetDouble() > 1)) return ApiErrors.BadRequest("invalid_crop");
    }
    if (request.Edits.TryGetProperty("trim", out var trim) && trim.ValueKind == System.Text.Json.JsonValueKind.Object)
    {
        var start = trim.TryGetProperty("startSeconds", out var st) ? st.GetDouble() : 0; var duration = trim.TryGetProperty("durationSeconds", out var du) ? du.GetDouble() : source.DurationSeconds ?? 0;
        if (start < 0 || duration <= 0 || start + duration > (source.DurationSeconds ?? double.MaxValue) + .01) return ApiErrors.BadRequest("invalid_trim");
        if (request.Preview && duration > 10) return ApiErrors.BadRequest("preview_too_long");
        if (!request.Preview && duration > opts.Value.MaxDurationSeconds) return ApiErrors.BadRequest("output_too_long");
    }
    var queued = await db.EditJobs.CountAsync(x => x.TenantId == identity.TenantId && (x.Status == EditJobStatus.Pending || x.Status == EditJobStatus.Running), ct); if (queued >= opts.Value.MaxQueuedPerTenant) return ApiErrors.Error(429, "edit_queue_full");
    var reservedBytes = request.Preview ? 0 : Math.Max(source.FileSize, 1);
    await using var quotaTx = await db.Database.BeginTransactionAsync(ct);
    var quota = await db.StoreQuotas.FromSqlInterpolated($"SELECT * FROM \"StoreQuotas\" WHERE \"TenantId\" = {identity.TenantId} FOR UPDATE").SingleOrDefaultAsync(ct);
    if (!request.Preview && (quota is null || quota.UsedBytes + reservedBytes > quota.MaxBytes || quota.UsedFiles + 1 > quota.MaxFiles)) return ApiErrors.Conflict("quota_exceeded");
    if (!request.Preview && quota is not null) { quota.UsedBytes += reservedBytes; quota.UsedFiles += 1; quota.UpdatedAt = DateTimeOffset.UtcNow; }
    var job = new EditJob { SourceMediaId = source.Id, SourceMedia = source, TenantId = identity.TenantId, OwnerId = identity.OwnerId, Preview = request.Preview, EditJson = request.Edits.GetRawText(), ReservedBytes = reservedBytes, QuotaReserved = !request.Preview }; db.EditJobs.Add(job); db.MediaAuditLogs.Add(new MediaAuditLog { TenantId = identity.TenantId, OwnerId = identity.OwnerId, Action = "edit_created", MediaAssetId = source.Id, DetailsJson = job.EditJson }); await db.SaveChangesAsync(ct); await quotaTx.CommitAsync(ct);
    return Results.Accepted($"/api/v1/media/edits/{job.Id}", new { id = job.Id, status = job.Status.ToString(), preview = job.Preview });
}).RequireRateLimiting("edit-create");
app.MapGet("/api/v1/media/edits/{id:guid}", async (Guid id, MediaDb db, IRequestIdentity identity, CancellationToken ct) => { if (ApiAuth.RequireAny(identity, "edit", "manage") is { } denied) return denied; var j = await db.EditJobs.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.TenantId == identity.TenantId, ct); return j is null ? ApiErrors.NotFound() : Results.Ok(new { id = j.Id, sourceMediaId = j.SourceMediaId, resultMediaId = j.ResultMediaId, status = j.Status.ToString(), progressPercent = j.ProgressPercent, preview = j.Preview, errorCode = j.ErrorCode, createdAt = j.CreatedAt, completedAt = j.CompletedAt }); });
app.MapGet("/api/v1/media/edits", async (int? page, int? pageSize, MediaDb db, IRequestIdentity identity, CancellationToken ct) => { if (ApiAuth.RequireAny(identity, "edit", "manage") is { } denied) return denied; var p = Math.Max(1, page ?? 1); var size = Math.Clamp(pageSize ?? 25, 1, 100); var q = db.EditJobs.AsNoTracking().Where(x => x.TenantId == identity.TenantId).OrderByDescending(x => x.CreatedAt); var total = await q.CountAsync(ct); var items = await q.Skip((p - 1) * size).Take(size).Select(j => new { id = j.Id, sourceMediaId = j.SourceMediaId, resultMediaId = j.ResultMediaId, status = j.Status.ToString(), progressPercent = j.ProgressPercent, preview = j.Preview, errorCode = j.ErrorCode, createdAt = j.CreatedAt }).ToListAsync(ct); return Results.Ok(new { items, page = p, pageSize = size, totalCount = total, totalPages = (int)Math.Ceiling(total / (double)size) }); });
app.MapPost("/api/v1/media/edits/{id:guid}/cancel", async (Guid id, MediaDb db, IRequestIdentity identity, CancellationToken ct) => { if (ApiAuth.RequireAny(identity, "edit", "manage") is { } denied) return denied; var j = await db.EditJobs.SingleOrDefaultAsync(x => x.Id == id && x.TenantId == identity.TenantId, ct); if (j is null) return ApiErrors.NotFound(); if (j.Status is EditJobStatus.Completed or EditJobStatus.Failed or EditJobStatus.Cancelled) return ApiErrors.Conflict("edit_not_cancellable"); j.Status = EditJobStatus.Cancelled; j.LockedUntil = null; j.CompletedAt = DateTimeOffset.UtcNow; if (j.QuotaReserved) { var quota = await db.StoreQuotas.SingleOrDefaultAsync(x => x.TenantId == j.TenantId, ct); if (quota is not null) { quota.UsedBytes = Math.Max(0, quota.UsedBytes - j.ReservedBytes); quota.UsedFiles = Math.Max(0, quota.UsedFiles - 1); quota.UpdatedAt = DateTimeOffset.UtcNow; } j.QuotaReserved = false; } await db.SaveChangesAsync(ct); return Results.Ok(new { id = j.Id, status = j.Status.ToString() }); });
app.MapPost("/api/v1/media/collections", async (JsonElement body, MediaDb db, IRequestIdentity identity, IConfiguration cfg, CancellationToken ct) =>
{
    if (ApiAuth.Require(identity, "manage") is { } denied) return denied;
    var name = body.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null; if (string.IsNullOrWhiteSpace(name)) return ApiErrors.BadRequest("invalid_collection_name");
    Guid? parentId = null; if (body.TryGetProperty("parentId", out var parentValue) && parentValue.ValueKind == JsonValueKind.String && Guid.TryParse(parentValue.GetString(), out var parsedParent)) parentId = parsedParent;
    if (parentId is not null && !await db.MediaCollections.AnyAsync(x => x.Id == parentId && x.TenantId == identity.TenantId, ct)) return ApiErrors.BadRequest("invalid_parent");
    var depth = 0; for (var current = parentId; current is not null; depth++) current = await db.MediaCollections.Where(x => x.Id == current && x.TenantId == identity.TenantId).Select(x => x.ParentId).SingleOrDefaultAsync(ct); if (depth >= (cfg.GetValue<int?>("Collections:MaxDepth") ?? 5)) return ApiErrors.BadRequest("collection_depth_exceeded");
    var c = new MediaCollection { TenantId = identity.TenantId, CreatedBy = identity.OwnerId, Name = name.Trim(), Description = body.TryGetProperty("description", out var d) ? d.GetString() : null, ParentId = parentId }; db.MediaCollections.Add(c); await db.SaveChangesAsync(ct); return Results.Created($"/api/v1/media/collections/{c.Id}", new { id = c.Id, c.Name, c.Description, c.ParentId, c.SortOrder, c.CreatedAt, c.UpdatedAt });
});
app.MapGet("/api/v1/media/collections", async (int? page, int? pageSize, Guid? parentId, MediaDb db, IRequestIdentity identity, CancellationToken ct) => { if (ApiAuth.RequireAny(identity, "read", "manage") is { } denied) return denied; var p = Math.Max(1, page ?? 1); var size = Math.Clamp(pageSize ?? 25, 1, 100); var q = db.MediaCollections.AsNoTracking().Where(x => x.TenantId == identity.TenantId && x.ParentId == parentId).OrderBy(x => x.SortOrder).ThenBy(x => x.Name); var total = await q.CountAsync(ct); var items = await q.Skip((p - 1) * size).Take(size).Select(x => new { x.Id, x.Name, x.Description, x.ParentId, x.SortOrder, itemCount = x.Items.Count, x.CreatedAt, x.UpdatedAt }).ToListAsync(ct); return Results.Ok(new { items, page = p, pageSize = size, totalCount = total, totalPages = (int)Math.Ceiling(total / (double)size) }); });
app.MapGet("/api/v1/media/collections/{id:guid}", async (Guid id, MediaDb db, IRequestIdentity identity, CancellationToken ct) => { if (ApiAuth.RequireAny(identity, "read", "manage") is { } denied) return denied; var c = await db.MediaCollections.AsNoTracking().Include(x => x.Items).SingleOrDefaultAsync(x => x.Id == id && x.TenantId == identity.TenantId, ct); return c is null ? ApiErrors.NotFound() : Results.Ok(new { c.Id, c.Name, c.Description, c.ParentId, c.SortOrder, c.CoverMediaId, items = c.Items.OrderBy(x => x.SortOrder).Select(x => new { mediaId = x.MediaId, x.SortOrder }), c.CreatedAt, c.UpdatedAt }); });
app.MapPut("/api/v1/media/collections/{id:guid}", async (Guid id, JsonElement body, MediaDb db, IRequestIdentity identity, CancellationToken ct) => { if (ApiAuth.Require(identity, "manage") is { } denied) return denied; var c = await db.MediaCollections.SingleOrDefaultAsync(x => x.Id == id && x.TenantId == identity.TenantId, ct); if (c is null) return ApiErrors.NotFound(); if (body.TryGetProperty("name", out var name)) { if (name.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(name.GetString())) return ApiErrors.BadRequest("invalid_collection_name"); c.Name = name.GetString()!.Trim(); } if (body.TryGetProperty("description", out var description)) c.Description = description.ValueKind == JsonValueKind.Null ? null : description.GetString(); if (body.TryGetProperty("sortOrder", out var sort) && sort.ValueKind == JsonValueKind.Number) c.SortOrder = sort.GetInt32(); if (body.TryGetProperty("coverMediaId", out var cover) && cover.ValueKind == JsonValueKind.String && Guid.TryParse(cover.GetString(), out var coverId)) { if (!await db.MediaAssets.AnyAsync(x => x.Id == coverId && x.TenantId == identity.TenantId && !x.IsDeleted && x.ProcessingStatus == ProcessingStatus.Completed && x.ModerationState == ModerationState.Approved, ct)) return ApiErrors.NotFound("media_not_allowed"); c.CoverMediaId = coverId; } c.UpdatedAt = DateTimeOffset.UtcNow; await db.SaveChangesAsync(ct); return Results.Ok(new { c.Id, c.Name, c.Description, c.ParentId, c.SortOrder, c.CoverMediaId, c.CreatedAt, c.UpdatedAt }); });
app.MapPut("/api/v1/media/collections/{id:guid}/items/order", async (Guid id, JsonElement body, MediaDb db, IRequestIdentity identity, CancellationToken ct) => { if (ApiAuth.Require(identity, "manage") is { } denied) return denied; if (!body.TryGetProperty("mediaIds", out var ids) || ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() > 10000) return ApiErrors.BadRequest("invalid_media_ids"); var c = await db.MediaCollections.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.TenantId == identity.TenantId, ct); if (c is null) return ApiErrors.NotFound(); var ordered = ids.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String && Guid.TryParse(x.GetString(), out _)).Select(x => Guid.Parse(x.GetString()!)).ToArray(); var rows = await db.MediaCollectionItems.Where(x => x.CollectionId == id).ToListAsync(ct); if (rows.Count != ordered.Length || rows.Select(x => x.MediaId).Except(ordered).Any()) return ApiErrors.BadRequest("order_must_include_all_items"); var positions = ordered.Select((mediaId, index) => (mediaId, index)).ToDictionary(x => x.mediaId, x => x.index); foreach (var row in rows) row.SortOrder = positions[row.MediaId]; await db.SaveChangesAsync(ct); return Results.Ok(new { ordered = ordered.Length }); });
app.MapDelete("/api/v1/media/collections/{id:guid}", async (Guid id, MediaDb db, IRequestIdentity identity, CancellationToken ct) => { if (ApiAuth.Require(identity, "manage") is { } denied) return denied; var c = await db.MediaCollections.SingleOrDefaultAsync(x => x.Id == id && x.TenantId == identity.TenantId, ct); if (c is null) return ApiErrors.NotFound(); await db.MediaCollectionItems.Where(x => x.CollectionId == id).ExecuteDeleteAsync(ct); await db.MediaCollections.Where(x => x.Id == id).ExecuteDeleteAsync(ct); return Results.NoContent(); });
app.MapPost("/api/v1/media/collections/{id:guid}/items", async (Guid id, JsonElement body, MediaDb db, IRequestIdentity identity, IConfiguration cfg, CancellationToken ct) => { if (ApiAuth.Require(identity, "manage") is { } denied) return denied; var c = await db.MediaCollections.SingleOrDefaultAsync(x => x.Id == id && x.TenantId == identity.TenantId, ct); if (c is null) return ApiErrors.NotFound(); if (!body.TryGetProperty("mediaIds", out var ids) || ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() > 200) return ApiErrors.BadRequest("invalid_media_ids"); var mediaIds = ids.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String && Guid.TryParse(x.GetString(), out _)).Select(x => Guid.Parse(x.GetString()!)).Distinct().ToArray(); var allowed = await db.MediaAssets.Where(x => mediaIds.Contains(x.Id) && x.TenantId == identity.TenantId && !x.IsDeleted && x.ProcessingStatus == ProcessingStatus.Completed && x.ModerationState == ModerationState.Approved).Select(x => x.Id).ToListAsync(ct); if (allowed.Count != mediaIds.Length) return ApiErrors.NotFound("media_not_allowed"); var max = cfg.GetValue<int?>("Collections:MaxItems") ?? 1000; var current = await db.MediaCollectionItems.CountAsync(x => x.CollectionId == id, ct); if (current + allowed.Count > max) return ApiErrors.BadRequest("collection_item_limit"); foreach (var mediaId in allowed) if (!await db.MediaCollectionItems.AnyAsync(x => x.CollectionId == id && x.MediaId == mediaId, ct)) db.MediaCollectionItems.Add(new MediaCollectionItem { CollectionId = id, MediaId = mediaId, SortOrder = current++ }); await db.SaveChangesAsync(ct); return Results.Ok(new { added = allowed.Count }); });
app.MapDelete("/api/v1/media/collections/{id:guid}/items/{mediaId:guid}", async (Guid id, Guid mediaId, MediaDb db, IRequestIdentity identity, CancellationToken ct) => { if (ApiAuth.Require(identity, "manage") is { } denied) return denied; var ok = await db.MediaCollectionItems.Where(x => x.CollectionId == id && x.MediaId == mediaId && x.Collection!.TenantId == identity.TenantId).ExecuteDeleteAsync(ct); return ok == 0 ? ApiErrors.NotFound() : Results.NoContent(); });
app.MapPost("/api/v1/businesses/{businessId:guid}/media", async (Guid businessId, HttpRequest http, MediaService service, MediaDb db, IRequestIdentity identity, IConfiguration config, CancellationToken ct) =>
{
    if (ApiAuth.RequireBusiness(identity, businessId, BusinessTenantMatches, "upload", "manage") is { } denied) return denied;
    if (!http.HasFormContentType) return ApiErrors.BadRequest("multipart_file_required");
    var form = await http.ReadFormAsync(ct); var file = form.Files.GetFile("file");
    if (file is null || file.Length <= 0) return ApiErrors.BadRequest("file_required");
    try
    {
        var session = await service.CreateUploadAsync(new CreateUploadRequest(file.FileName, file.Length, file.ContentType, null, null), ct);
        await using (var stream = file.OpenReadStream()) await service.AppendAsync(session.Id, stream, 0, ct);
        var asset = await service.CompleteAsync(session.Id, ct);
        var saved = await db.MediaAssets.AsNoTracking().Include(x => x.Attachments).SingleAsync(x => x.Id == asset.Id, ct);
        return Results.Created($"/api/v1/media/{saved.Id}", MapBusinessMedia(saved, config["Delivery:PublicBaseUrl"]));
    }
    catch (QuotaExceededException) { return ApiErrors.Error(413, "quota_exceeded"); }
    catch (UnauthorizedAccessException ex) { return ApiErrors.FromUnauthorized(ex, ApiErrors.NotFound()); }
    catch (MediaValidationException ex) { return ApiErrors.BadRequest(ex.Code); }
    catch (InvalidOperationException ex) { return ApiErrors.UploadRejected(ex); }
}).DisableAntiforgery();
app.MapPut("/api/v1/businesses/{businessId:guid}/media/order", async (Guid businessId, ReorderMediaRequest request, MediaDb db, IRequestIdentity identity, CancellationToken ct) =>
{
    if (ApiAuth.RequireBusiness(identity, businessId, BusinessTenantMatches, "manage") is { } denied) return denied;
    if (request.MediaIds is null || request.MediaIds.Count is < 1 or > 200 || request.MediaIds.Distinct().Count() != request.MediaIds.Count) return ApiErrors.BadRequest("invalid_media_order");
    var assets = await db.MediaAssets.Where(x => request.MediaIds.Contains(x.Id) && x.TenantId == identity.TenantId && !x.IsDeleted).ToListAsync(ct);
    if (assets.Count != request.MediaIds.Count) return ApiErrors.NotFound();
    for (var i = 0; i < request.MediaIds.Count; i++) assets.Single(x => x.Id == request.MediaIds[i]).SortOrder = i;
    await db.SaveChangesAsync(ct); return Results.NoContent();
});
app.MapPut("/api/v1/businesses/{businessId:guid}/media/{mediaId:guid}/primary", async (Guid businessId, Guid mediaId, MediaDb db, IRequestIdentity identity, IConfiguration config, CancellationToken ct) =>
{
    if (ApiAuth.RequireBusiness(identity, businessId, BusinessTenantMatches, "manage") is { } denied) return denied;
    var asset = await db.MediaAssets.Include(x => x.Attachments).SingleOrDefaultAsync(x => x.Id == mediaId && x.TenantId == identity.TenantId && !x.IsDeleted, ct);
    if (asset is null || asset.ProcessingStatus != ProcessingStatus.Completed || asset.ModerationState != ModerationState.Approved || asset.ExpiresAt <= DateTimeOffset.UtcNow) return ApiErrors.NotFound();
    await db.MediaAttachments.Where(x => x.EntityType == "business" && x.EntityId == businessId.ToString() && x.Role == "primary" && x.MediaAsset!.TenantId == identity.TenantId).ExecuteDeleteAsync(ct);
    db.MediaAttachments.Add(new MediaAttachment { MediaAssetId = mediaId, EntityType = "business", EntityId = businessId.ToString(), Role = "primary", SortOrder = 0 });
    await db.SaveChangesAsync(ct);
    asset.Attachments = await db.MediaAttachments.Where(x => x.MediaAssetId == mediaId).ToListAsync(ct);
    return Results.Ok(MapBusinessMedia(asset, config["Delivery:PublicBaseUrl"]));
});
app.MapDelete("/api/v1/businesses/{businessId:guid}/media/primary", async (Guid businessId, MediaDb db, IRequestIdentity identity, CancellationToken ct) =>
{
    if (ApiAuth.RequireBusiness(identity, businessId, BusinessTenantMatches, "manage") is { } denied) return denied;
    await db.MediaAttachments.Where(x => x.EntityType == "business" && x.EntityId == businessId.ToString() && x.Role == "primary" && x.MediaAsset!.TenantId == identity.TenantId).ExecuteDeleteAsync(ct);
    return Results.NoContent();
});
app.MapGet("/api/v1/media/{mediaId:guid}/content", async (Guid mediaId, MediaDb db, IObjectStorage storage, IRequestIdentity identity, IMediaAuthorization auth, CancellationToken ct) =>
{
    var asset = await db.MediaAssets.AsNoTracking().SingleOrDefaultAsync(x => x.Id == mediaId && !x.IsDeleted, ct);
    if (asset is null || !ModerationDeliveryAllowed(asset, identity) || !await auth.CanAccessAsync(asset, identity.OwnerId, identity.TenantId, ct)) return ApiErrors.NotFound();
    if (!asset.StorageProvider.Equals(storage.ProviderName, StringComparison.OrdinalIgnoreCase)) return ApiErrors.NotFound();
    try { return Results.File(await storage.OpenReadAsync(asset.OriginalStorageKey, ct), asset.DetectedMimeType, enableRangeProcessing: true); }
    catch (Exception ex) when (StorageObjectNotFound.IsMissing(ex)) { return ApiErrors.NotFound(); }
});
app.MapPost("/api/v1/profile-images", async (ProfileImageRequest request, MediaDb db, IRequestIdentity identity, IConfiguration config, CancellationToken ct) =>
{
    if (ApiAuth.Require(identity, "manage") is { } denied) return denied;
    var slot = request.Slot?.Trim().ToLowerInvariant();
    if (slot is not ("avatar" or "logo" or "cover")) return ApiErrors.BadRequest("invalid_profile_image_slot");
    var asset = await db.MediaAssets.SingleOrDefaultAsync(x => x.Id == request.MediaId && x.TenantId == identity.TenantId && !x.IsDeleted, ct);
    if (asset is null || asset.MediaType != MediaType.Image || asset.ProcessingStatus != ProcessingStatus.Completed || asset.ExpiresAt <= DateTimeOffset.UtcNow || asset.ModerationState != ModerationState.Approved) return ApiErrors.NotFound("media_not_allowed");
    await db.MediaAttachments.Where(x => x.EntityType == "profile-image" && x.EntityId == slot && x.Role == slot && x.MediaAsset!.TenantId == identity.TenantId).ExecuteDeleteAsync(ct);
    db.MediaAttachments.Add(new MediaAttachment { MediaAssetId = asset.Id, EntityType = "profile-image", EntityId = slot!, Role = slot!, SortOrder = 0 });
    await db.SaveChangesAsync(ct);
    var accessUrl = asset.IsPublic && asset.Variants.Count > 0 ? $"{config["Delivery:PublicBaseUrl"]?.TrimEnd('/')}/api/v1/media/download/{asset.Id}/original" : $"/api/v1/media/{asset.Id}/variants/original";
    return Results.Ok(new { mediaId = asset.Id, slot, accessUrl });
});
app.MapDelete("/api/v1/profile-images", async ([FromBody] ProfileImageDeleteRequest request, MediaDb db, IRequestIdentity identity, CancellationToken ct) =>
{
    if (ApiAuth.Require(identity, "manage") is { } denied) return denied;
    var slot = request.Slot?.Trim().ToLowerInvariant();
    if (slot is not ("avatar" or "logo" or "cover")) return ApiErrors.BadRequest("invalid_profile_image_slot");
    var deleted = await db.MediaAttachments.Where(x => x.EntityType == "profile-image" && x.EntityId == slot && x.Role == slot && x.MediaAsset!.TenantId == identity.TenantId).ExecuteDeleteAsync(ct);
    return deleted == 0 ? ApiErrors.NotFound() : Results.NoContent();
});
app.MapPost("/api/v1/businesses/{businessId:guid}/media-showcases", async (Guid businessId, ShowcaseRequest request, MediaDb db, IRequestIdentity identity, IConfiguration config, CancellationToken ct) =>
{
    if (ApiAuth.RequireBusiness(identity, businessId, BusinessTenantMatches, "manage") is { } denied) return denied;
    if (string.IsNullOrWhiteSpace(request.Title) || request.Title.Length > 255) return ApiErrors.BadRequest("invalid_showcase_title");
    var itemRequests = request.Items ?? [];
    if (itemRequests.Count > 200 || itemRequests.Select(x => x.MediaId).Distinct().Count() != itemRequests.Count) return ApiErrors.BadRequest("invalid_showcase_items");
    var ids = itemRequests.Select(x => x.MediaId).Distinct().ToArray();
    var media = await db.MediaAssets.Where(x => ids.Contains(x.Id) && x.TenantId == identity.TenantId && !x.IsDeleted && x.ProcessingStatus == ProcessingStatus.Completed && x.ModerationState == ModerationState.Approved && (x.ExpiresAt == null || x.ExpiresAt > DateTimeOffset.UtcNow)).Include(x => x.Variants).ToDictionaryAsync(x => x.Id, ct);
    if (media.Count != ids.Length) return ApiErrors.NotFound("media_not_allowed");
    var showcase = new MediaShowcase { BusinessId = businessId, TenantId = identity.TenantId!, Title = request.Title.Trim(), Description = request.Description, IsPublished = request.IsPublished ?? false };
    showcase.Items = itemRequests.Select((x, i) => new MediaShowcaseItem { MediaId = x.MediaId, Caption = x.Caption, SortOrder = i }).ToList();
    db.MediaShowcases.Add(showcase); await db.SaveChangesAsync(ct);
    return Results.Created($"/api/v1/businesses/{businessId}/media-showcases/{showcase.Id}", MapShowcase(showcase, media, config["Delivery:PublicBaseUrl"]));
});
app.MapGet("/api/v1/businesses/{businessId:guid}/media-showcases", async (Guid businessId, int? page, int? pageSize, MediaDb db, IRequestIdentity identity, IConfiguration config, CancellationToken ct) =>
{
    if (ApiAuth.RequireBusiness(identity, businessId, BusinessTenantMatches, "read", "manage") is { } denied) return denied;
    var currentPage = Math.Max(1, page ?? 1); var size = Math.Clamp(pageSize ?? 20, 1, 50);
    var query = db.MediaShowcases.AsNoTracking().Where(x => x.BusinessId == businessId && x.TenantId == identity.TenantId).OrderByDescending(x => x.UpdatedAt);
    var total = await query.CountAsync(ct); var showcases = await query.Include(x => x.Items).ThenInclude(x => x.Media).Skip((currentPage - 1) * size).Take(size).ToListAsync(ct);
    var items = showcases.Select(x => MapShowcase(x, x.Items.Where(i => i.Media != null).ToDictionary(i => i.MediaId, i => i.Media!), config["Delivery:PublicBaseUrl"])).ToArray();
    return Results.Ok(new { items, total, page = currentPage, pageSize = size });
});
app.MapGet("/api/v1/businesses/{businessId:guid}/media-showcases/{showcaseId:guid}", async (Guid businessId, Guid showcaseId, MediaDb db, IRequestIdentity identity, IConfiguration config, CancellationToken ct) =>
{
    if (ApiAuth.RequireBusiness(identity, businessId, BusinessTenantMatches, "read", "manage") is { } denied) return denied;
    var showcase = await db.MediaShowcases.AsNoTracking().Include(x => x.Items).ThenInclude(x => x.Media).SingleOrDefaultAsync(x => x.Id == showcaseId && x.BusinessId == businessId && x.TenantId == identity.TenantId, ct);
    if (showcase is null) return ApiErrors.NotFound();
    return Results.Ok(MapShowcase(showcase, showcase.Items.Where(x => x.Media != null).ToDictionary(x => x.MediaId, x => x.Media!), config["Delivery:PublicBaseUrl"]));
});
app.MapPatch("/api/v1/businesses/{businessId:guid}/media-showcases/{showcaseId:guid}", async (Guid businessId, Guid showcaseId, ShowcaseRequest request, MediaDb db, IRequestIdentity identity, IConfiguration config, CancellationToken ct) =>
{
    if (ApiAuth.RequireBusiness(identity, businessId, BusinessTenantMatches, "manage") is { } denied) return denied;
    var showcase = await db.MediaShowcases.Include(x => x.Items).SingleOrDefaultAsync(x => x.Id == showcaseId && x.BusinessId == businessId && x.TenantId == identity.TenantId, ct);
    if (showcase is null) return ApiErrors.NotFound();
    if (string.IsNullOrWhiteSpace(request.Title) || request.Title.Length > 255) return ApiErrors.BadRequest("invalid_showcase_title");
    var itemRequests = request.Items ?? [];
    if (itemRequests.Count > 200 || itemRequests.Select(x => x.MediaId).Distinct().Count() != itemRequests.Count) return ApiErrors.BadRequest("invalid_showcase_items");
    var ids = itemRequests.Select(x => x.MediaId).Distinct().ToArray();
    var media = await db.MediaAssets.Where(x => ids.Contains(x.Id) && x.TenantId == identity.TenantId && !x.IsDeleted && x.ProcessingStatus == ProcessingStatus.Completed && x.ModerationState == ModerationState.Approved && (x.ExpiresAt == null || x.ExpiresAt > DateTimeOffset.UtcNow)).Include(x => x.Variants).ToDictionaryAsync(x => x.Id, ct);
    if (media.Count != ids.Length) return ApiErrors.NotFound("media_not_allowed");
    await using var transaction = await db.Database.BeginTransactionAsync(ct);
    showcase.Title = request.Title.Trim(); showcase.Description = request.Description; showcase.IsPublished = request.IsPublished ?? showcase.IsPublished; db.MediaShowcaseItems.RemoveRange(showcase.Items); showcase.UpdatedAt = DateTimeOffset.UtcNow;
    await db.SaveChangesAsync(ct);
    showcase.Items = itemRequests.Select((x, i) => new MediaShowcaseItem { ShowcaseId = showcase.Id, MediaId = x.MediaId, Caption = x.Caption, SortOrder = i }).ToList();
    db.MediaShowcaseItems.AddRange(showcase.Items);
    await db.SaveChangesAsync(ct);
    await transaction.CommitAsync(ct);
    return Results.Ok(MapShowcase(showcase, media, config["Delivery:PublicBaseUrl"]));
});
app.MapDelete("/api/v1/businesses/{businessId:guid}/media-showcases/{showcaseId:guid}", async (Guid businessId, Guid showcaseId, MediaDb db, IRequestIdentity identity, CancellationToken ct) =>
{
    if (ApiAuth.RequireBusiness(identity, businessId, BusinessTenantMatches, "manage") is { } denied) return denied;
    var deleted = await db.MediaShowcases.Where(x => x.Id == showcaseId && x.BusinessId == businessId && x.TenantId == identity.TenantId).ExecuteDeleteAsync(ct);
    return deleted == 0 ? ApiErrors.NotFound() : Results.NoContent();
});
app.Run();

static double Number(JsonElement element, string name, double fallback) => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : fallback;
static bool Fraction(JsonElement element, string name, double fallback) => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.GetDouble() >= 0 && value.GetDouble() <= 1;
static bool Range(JsonElement element, string name, double minimum, double maximum, double fallback) => !element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Number && value.GetDouble() >= minimum && value.GetDouble() <= maximum;
static bool NonNegative(JsonElement element, string name, double fallback) => !element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Number && value.GetDouble() >= 0;

static bool BusinessTenantMatches(string? tenantId, Guid businessId) => string.Equals(tenantId, "b:" + businessId, StringComparison.OrdinalIgnoreCase) || string.Equals(tenantId, businessId.ToString(), StringComparison.OrdinalIgnoreCase);

static object MapBusinessMedia(MediaAsset asset, string? publicBaseUrl)
{
    var baseUrl = publicBaseUrl?.TrimEnd('/');
    var accessUrl = string.IsNullOrWhiteSpace(baseUrl) ? $"/api/v1/media/{asset.Id}/content" : $"{baseUrl}/api/v1/media/{asset.Id}/content";
    return new
    {
        id = asset.Id,
        businessId = asset.TenantId?.StartsWith("b:", StringComparison.OrdinalIgnoreCase) == true ? asset.TenantId[2..] : asset.TenantId,
        provider = asset.StorageProvider,
        contentType = asset.DetectedMimeType,
        sizeBytes = asset.FileSize,
        sha256 = asset.ContentHash,
        widthPx = asset.Width,
        heightPx = asset.Height,
        status = asset.ProcessingStatus.ToString(),
        accessUrl,
        createdAt = asset.CreatedAt,
        sortOrder = asset.SortOrder,
        isPrimary = asset.Attachments.Any(x => x.EntityType == "business" && x.Role == "primary")
    };
}

static object MapShowcase(MediaShowcase showcase, IReadOnlyDictionary<Guid, MediaAsset> media, string? publicBaseUrl)
{
    return new
    {
        id = showcase.Id,
        businessId = showcase.BusinessId,
        title = showcase.Title,
        description = showcase.Description,
        isPublished = showcase.IsPublished,
        createdAt = showcase.CreatedAt,
        updatedAt = showcase.UpdatedAt,
        items = showcase.Items.OrderBy(x => x.SortOrder).Select(x => new
        {
            mediaId = x.MediaId,
            accessUrl = media.TryGetValue(x.MediaId, out var asset) && asset.IsPublic ? $"{publicBaseUrl?.TrimEnd('/')}/api/v1/media/download/{x.MediaId}/original" : $"/api/v1/media/{x.MediaId}/variants/original",
            caption = x.Caption,
            sortOrder = x.SortOrder,
            widthPx = media.TryGetValue(x.MediaId, out var selected) ? selected.Width ?? 0 : 0,
            heightPx = media.TryGetValue(x.MediaId, out selected) ? selected.Height ?? 0 : 0
        }).ToArray()
    };
}

static IResult StorageMissing(HttpContext http, ILogger logger, string resourceKind, Exception exception)
{
    RuntimeCounters.RecordMissingStorageObject();
    logger.LogWarning("delivery_storage_object_missing correlation_id={CorrelationId} resource_kind={ResourceKind} exception_type={ExceptionType}", http.TraceIdentifier, resourceKind, exception.GetType().Name);
    return ApiErrors.NotFound("not_found");
}

public partial class Program { }

public sealed class FailClosedAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.NoResult());
}
