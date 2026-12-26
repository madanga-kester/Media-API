using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Media.Application;
using Media.Domain;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Media.Api.Contract;

public sealed record ErrorResponse(string Error, string Message, string? CorrelationId = null, IReadOnlyList<string>? RequiredScopes = null, string? Field = null);

public sealed record TakedownNoticeBody(string ClaimantReference, string? Notes = null);
public sealed record CounterNoticeBody(string ClaimantReference, string? Notes = null);
public sealed record CreateCollectionBody(string Name, string? Description = null, Guid? ParentId = null);
public sealed record UpdateCollectionBody(string? Name = null, string? Description = null, int? SortOrder = null, Guid? CoverMediaId = null);
public sealed record CollectionItemsBody(IReadOnlyList<Guid> MediaIds);
public sealed record CreateEditBody(Guid SourceMediaId, bool Preview, EditSpecification Edits);
public sealed record EditSpecification(EditTrim? Trim = null, EditCrop? Crop = null, double? Rotate = null, string? Flip = null, EditAdjust? Adjust = null, EditFade? Fade = null, double? Speed = null, IReadOnlyList<EditOverlay>? Overlays = null, EditAudio? Audio = null, EditOutput? Output = null);
public sealed record EditTrim(double? StartSeconds = null, double? DurationSeconds = null);
public sealed record EditCrop(double? X = null, double? Y = null, double? Width = null, double? Height = null, string? Aspect = null, string? Anchor = null);
public sealed record EditAdjust(double? Brightness = null, double? Contrast = null, double? Saturation = null);
public sealed record EditFade(double? StartSeconds = null, double? DurationSeconds = null);
public sealed record EditOverlay(string Type, string? Text = null, Guid? MediaId = null, string? Font = null, double? X = null, double? Y = null, double? Scale = null, double? Rotation = null, double? StartMs = null, double? EndMs = null);
public sealed record EditAudio(IReadOnlyList<EditAudioTrack> Tracks, bool? KeepOriginal = null, double? OriginalVolume = null);
public sealed record EditAudioTrack(Guid MediaId, string Role, double? Volume = null, double? StartOffsetMs = null, double? TrimStartMs = null, double? TrimEndMs = null, double? FadeInMs = null, double? FadeOutMs = null);
public sealed record EditOutput(string? Format = null);

public sealed record SimilarMedia(Guid Id, int Distance, ModerationState ModerationState);
public sealed record MediaSummaryCount(MediaType Type, ProcessingStatus Status, int Count);
public sealed record MediaSummaryResponse(IReadOnlyList<MediaSummaryCount> Counts);
public sealed record ModerationQueueItem(Guid Id, string OriginalFileName, ModerationState ModerationState, string? ModerationReason, DateTimeOffset? ModeratedAt, string? ModeratedBy, DateTimeOffset CreatedAt);
public sealed record ModerationQueuePage(IReadOnlyList<ModerationQueueItem> Items, int Page, int PageSize, int TotalCount);
public sealed record ModerationScoreItem(string Source, string Category, double Score, bool Risky, DateTimeOffset ScannedAt);
public sealed record ModerationDetail(Guid Id, ModerationState ModerationState, string? ModerationReason, DateTimeOffset? ModeratedAt, string? ModeratedBy, IReadOnlyList<MediaModerationEvent> History, string? ScanVerdict, DateTimeOffset? ScannedAt, IReadOnlyList<ModerationScoreItem> Scores);
public sealed record ModerationResult(Guid Id, ModerationState ModerationState, string? ModerationReason, DateTimeOffset? ModeratedAt, string? ModeratedBy);
public sealed record ModerationActionResult(Guid Id, ModerationState ModerationState, string? ModerationReason, DateTimeOffset? ModeratedAt, string? ModeratedBy, Guid EventId);

public sealed record UploadSessionCreated(Guid Id, long ExpectedLength, long Offset, UploadStatus Status, DateTimeOffset ExpiresAt);
public sealed record UploadProgress(Guid Id, long Offset, UploadStatus Status);
public sealed record UploadSessionState(Guid Id, long Offset, long ExpectedLength, UploadStatus Status, DateTimeOffset ExpiresAt);
public sealed record PresignedUploadResponse(Guid UploadId, int ExpiresInSeconds, string CompleteUrl, int? PartNumber = null, string? Url = null, string? Method = null, string? MultipartUploadId = null, long? PartSizeBytes = null, IReadOnlyList<PresignedPartUpload>? Parts = null);
public sealed record MediaStatusResponse(Guid Id, ProcessingStatus Status);
public sealed record DownloadLinkResponse(string Url, DateTimeOffset ExpiresAt, string AttachmentName);
public sealed record DeletedCountResponse(int Deleted);
public sealed record AttachmentResponse(Guid Id, Guid MediaAssetId, string EntityType, string EntityId, string Role, int SortOrder);
public sealed record EntityAttachmentMedia(Guid Id, string OriginalFileName, string DetectedMimeType, long FileSize);
public sealed record EntityAttachment(Guid Id, string Role, int SortOrder, EntityAttachmentMedia Media);

public sealed record UsageByType(MediaType MediaType, int Files, long Bytes);
public sealed record UsageByMonth(int Year, int Month, int Uploads, long Bytes);
public sealed record UsageByUploader(string? UploadedBy, int Files, long Bytes);
public sealed record UsageResponse(string TenantId, long UsedBytes, long LimitBytes, long UsedFiles, long LimitFiles, double PercentBytes, double PercentFiles, IReadOnlyList<UsageByType> ByMediaType, IReadOnlyList<UsageByMonth> UploadsByMonth, IReadOnlyList<UsageByUploader> TopUploaders);
public sealed record QuotaResponse(string TenantId, long UsedBytes, long UsedFiles, long MaxBytes, long MaxFiles);

public sealed record PlaybackInfo(string? HlsMasterUrl, string FallbackMp4Url, string? PosterUrl, string? Placeholder, double? DurationSeconds, string? AspectRatio, string? WaveformUrl, string? SeekSpriteUrl, string? SeekVttUrl, string? HoverPreviewUrl);
public sealed record PosterItem(string Name, string Url);
public sealed record PostersResponse(string? DefaultPoster, IReadOnlyList<PosterItem> Posters);
public sealed record CoverResponse(Guid Id, string Poster);
public sealed record ConfirmMediaResponse(IReadOnlyList<Guid> Confirmed, IReadOnlyList<Guid> Unavailable);
public sealed record SignedUrlsResponse(IReadOnlyDictionary<string, string> Urls, IReadOnlyList<Guid> Unavailable, DateTimeOffset ExpiresAt);

public sealed record EraseDryRun(int Assets, long Bytes, int Variants, int Exports);
public sealed record EraseAccepted(Guid Id, AccountJobStatus Status, DateTimeOffset? GraceUntil);
public sealed record AccountJobState(Guid Id, AccountJobStatus Status);
public sealed record ShareMetadata(string Title, string Description, string? ImageUrl, string? VideoUrl, int? Width, int? Height, double? Duration, string ContentType);
public sealed record AnalyticsPoint(DateTimeOffset Hour, long Plays, long WatchSeconds, long Completes, long Buffering, long Errors, double AverageCompletion);
public sealed record AnalyticsTotals(long Plays, long WatchSeconds, long Completes, long Buffering, long Errors);
public sealed record AnalyticsResponse(IReadOnlyList<AnalyticsPoint> Series, AnalyticsTotals Totals);
public sealed record TopMediaItem(Guid Id, long Plays, long WatchSeconds, long Completes, long Errors);

public sealed record EditAccepted(Guid Id, string Status, bool Preview);
public sealed record EditSummary(Guid Id, Guid SourceMediaId, Guid? ResultMediaId, string Status, int ProgressPercent, bool Preview, string? ErrorCode, DateTimeOffset CreatedAt);
public sealed record EditDetail(Guid Id, Guid SourceMediaId, Guid? ResultMediaId, string Status, int ProgressPercent, bool Preview, string? ErrorCode, DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt);
public sealed record EditPage(IReadOnlyList<EditSummary> Items, int Page, int PageSize, int TotalCount, int TotalPages);
public sealed record EditState(Guid Id, string Status);

public sealed record CollectionCreated(Guid Id, string Name, string? Description, Guid? ParentId, int SortOrder, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);
public sealed record CollectionListItem(Guid Id, string Name, string? Description, Guid? ParentId, int SortOrder, int ItemCount, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);
public sealed record CollectionPage(IReadOnlyList<CollectionListItem> Items, int Page, int PageSize, int TotalCount, int TotalPages);
public sealed record CollectionMember(Guid MediaId, int SortOrder);
public sealed record CollectionDetail(Guid Id, string Name, string? Description, Guid? ParentId, int SortOrder, Guid? CoverMediaId, IReadOnlyList<CollectionMember> Items, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);
public sealed record CollectionUpdated(Guid Id, string Name, string? Description, Guid? ParentId, int SortOrder, Guid? CoverMediaId, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);
public sealed record CollectionOrderResponse(int Ordered);
public sealed record CollectionAddedResponse(int Added);

public sealed record BusinessMedia(Guid Id, string? BusinessId, string Provider, string ContentType, long SizeBytes, string? Sha256, int? WidthPx, int? HeightPx, string Status, string AccessUrl, DateTimeOffset CreatedAt, int SortOrder, bool IsPrimary);
public sealed record ProfileImageResponse(Guid MediaId, string Slot, string AccessUrl);
public sealed record ShowcaseItemResponse(Guid MediaId, string AccessUrl, string? Caption, int SortOrder, int WidthPx, int HeightPx);
public sealed record ShowcaseResponse(Guid Id, Guid BusinessId, string Title, string? Description, bool IsPublished, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, IReadOnlyList<ShowcaseItemResponse> Items);
public sealed record ShowcasePage(IReadOnlyList<ShowcaseResponse> Items, int Total, int Page, int PageSize);

public sealed record Operation(string Scope, int Status, Type? Response, string Errors, Type? Body = null, string? BodyType = null, string? FileType = null, string? RateLimit = null, bool Anonymous = false);

public static class ApiContract
{
    private const string Read = "read or manage";
    private const string Manage = "manage";
    private const string Moderate = "moderate";
    private const string Upload = "upload";
    private const string Edit = "edit or manage";
    private const string Export = "export or manage";
    private const string Erase = "erase";
    private const string AnyToken = "any valid token";
    private const string PublicOrRead = "none for public media, otherwise read or manage";
    private const string Signature = "none (signed query string)";
    private const string Json = "application/json";

    private static Operation Op(string scope, int status, Type? response, string errors, Type? body = null, string? bodyType = null, string? file = null, string? rate = null, bool anonymous = false) =>
        new(scope, status, response, errors, body, bodyType ?? (body is null ? null : Json), file, rate, anonymous);

    private static Operation File(string scope, string contentType, string errors, bool anonymous) =>
        new(scope, 200, null, errors, FileType: contentType, Anonymous: anonymous);

    public static readonly IReadOnlyDictionary<string, Operation> Operations = new Dictionary<string, Operation>(StringComparer.OrdinalIgnoreCase)
    {
        ["GET /api/v1/media"] = Op(Read, 200, typeof(MediaPage), "400,401,403"),
        ["GET /api/v1/media/search"] = Op(Read, 200, typeof(MediaPage), "400,401,403"),
        ["POST /api/v1/media/lookup"] = Op(Read, 200, typeof(IReadOnlyList<MediaLookupItem>), "400,403", typeof(MediaLookupRequest)),
        ["GET /api/v1/media/{id}/similar"] = Op(Read, 200, typeof(IReadOnlyList<SimilarMedia>), "403,404"),
        ["GET /api/v1/media/summary"] = Op(Read, 200, typeof(MediaSummaryResponse), "403"),
        ["GET /api/v1/media/moderation"] = Op(Moderate, 200, typeof(ModerationQueuePage), "400,403"),
        ["GET /api/v1/media/{id}/moderation"] = Op(Moderate, 200, typeof(ModerationDetail), "403,404"),
        ["POST /api/v1/media/{id}/moderation/approve"] = Op(Moderate, 200, typeof(ModerationActionResult), "400,403,404", typeof(ModerationActionRequest)),
        ["POST /api/v1/media/{id}/moderation/block"] = Op(Moderate, 200, typeof(ModerationActionResult), "400,403,404", typeof(ModerationActionRequest)),
        ["POST /api/v1/media/{id}/moderation/hold"] = Op(Moderate, 200, typeof(ModerationActionResult), "400,403,404", typeof(ModerationActionRequest)),
        ["POST /api/v1/media/{id}/moderation/takedown"] = Op(Moderate, 200, typeof(ModerationResult), "400,403,404", typeof(TakedownNoticeBody)),
        ["POST /api/v1/media/{id}/moderation/counter-notice"] = Op(Moderate, 200, typeof(ModerationResult), "400,403,404", typeof(CounterNoticeBody)),
        ["POST /api/v1/media/uploads"] = Op(Upload, 201, typeof(UploadSessionCreated), "400,403,413,429", typeof(CreateUploadRequest), rate: "upload-session"),
        ["POST /api/v1/media/uploads/presigned"] = Op(Upload, 201, typeof(PresignedUploadResponse), "400,403,413,429,501", typeof(PresignedUploadRequest), rate: "upload-session"),
        ["PATCH /api/v1/media/uploads/{id}"] = Op(Upload, 200, typeof(UploadProgress), "400,403,404,409,413,429", typeof(byte[]), "application/octet-stream", rate: "upload-patch"),
        ["POST /api/v1/media/uploads/{id}/complete"] = Op(Upload, 202, typeof(MediaStatusResponse), "400,403,404"),
        ["POST /api/v1/media/uploads/{id}/presigned/complete"] = Op(Upload, 202, typeof(MediaStatusResponse), "400,403,404", typeof(MultipartCompleteRequest)),
        ["POST /api/v1/media/uploads/{id}/presigned/abort"] = Op(Upload, 204, null, "400,403,404"),
        ["GET /api/v1/media/uploads/{id}"] = Op(AnyToken, 200, typeof(UploadSessionState), "403,404"),
        ["DELETE /api/v1/media/uploads/{id}"] = Op(AnyToken, 204, null, "400,403,404"),
        ["GET /api/v1/media/{id}"] = Op(Read, 200, typeof(MediaDto), "403,404"),
        ["GET /api/v1/media/{id}/status"] = Op(Read, 200, typeof(MediaStatusResponse), "403,404"),
        ["GET /api/v1/media/{id}/variants"] = Op(Read, 200, typeof(IReadOnlyList<VariantDto>), "403,404"),
        ["GET /api/v1/media/{id}/variants/{name}"] = File(PublicOrRead, "application/octet-stream", "403,404", true),
        ["GET /api/v1/media/{id}/hls/master.m3u8"] = File(PublicOrRead, "application/vnd.apple.mpegurl", "403,404", true),
        ["GET /api/v1/media/{id}/hls/{rendition}/{segment}"] = File(PublicOrRead, "video/mp2t", "403,404", true),
        ["GET /api/v1/media/{id}/hls-link"] = Op(Read, 200, typeof(HlsLinkResponse), "403,404,503"),
        ["GET /api/v1/media/{id}/hls/s/{token}/master.m3u8"] = File(Signature, "application/vnd.apple.mpegurl", "401,404", true),
        ["GET /api/v1/media/{id}/hls/s/{token}/{rendition}/{segment}"] = File(Signature, "video/mp2t", "401,404", true),
        ["GET /api/v1/media/{id}/signed-url"] = Op(Read, 200, typeof(SignedUrlResponse), "403,404,503"),
        ["GET /api/v1/media/{id}/download-link"] = Op("read or manage (the original variant needs manage)", 200, typeof(DownloadLinkResponse), "403,404,503"),
        ["GET /api/v1/media/download/{id}/{name}"] = File(Signature, "application/octet-stream", "400,401,404", true),
        ["DELETE /api/v1/media/{id}"] = Op(Manage, 204, null, "403,404"),
        ["POST /api/v1/media/bulk-delete"] = Op(Manage, 200, typeof(DeletedCountResponse), "400,403", typeof(Guid[])),
        ["PUT /api/v1/media/{id}/metadata"] = Op(Manage, 200, typeof(MediaDto), "400,403,404", typeof(UpdateMediaMetadataRequest)),
        ["POST /api/v1/media/reorder"] = Op(Manage, 204, null, "400,403", typeof(ReorderMediaRequest)),
        ["POST /api/v1/media/{id}/attachments"] = Op(Manage, 201, typeof(AttachmentResponse), "400,403,404,409", typeof(AttachMediaRequest)),
        ["DELETE /api/v1/media/{id}/attachments/{attachmentId}"] = Op(Manage, 204, null, "403,404"),
        ["GET /api/v1/media/by-entity/{entityType}/{entityId}"] = Op(Read, 200, typeof(IReadOnlyList<EntityAttachment>), "400,403"),
        ["POST /api/v1/media/{id}/restore"] = Op(Manage, 204, null, "403,404,409,413"),
        ["POST /api/v1/media/{id}/retry"] = Op(Manage, 202, null, "403,404,409"),
        ["POST /api/v1/media/{id}/reprocess"] = Op(Manage, 202, null, "403,404,409"),
        ["GET /api/v1/media/usage"] = Op(Read, 200, typeof(UsageResponse), "403"),
        ["GET /api/v1/media/quota"] = Op(AnyToken, 200, typeof(QuotaResponse), "403"),
        ["PUT /api/v1/media/quota"] = Op("quota", 200, typeof(QuotaResponse), "400,403,409", typeof(SetQuotaRequest)),
        ["GET /api/v1/media/{id}/playback"] = Op(PublicOrRead, 200, typeof(PlaybackInfo), "403,404", anonymous: true),
        ["GET /api/v1/media/{id}/posters"] = Op(PublicOrRead, 200, typeof(PostersResponse), "403,404", anonymous: true),
        ["GET /api/v1/media/{id}/posters/{name}"] = File(PublicOrRead, "image/jpeg", "403,404", true),
        ["POST /api/v1/media/{id}/cover"] = Op("manage (a file upload also needs upload)", 200, typeof(CoverResponse), "400,403,404,413,429", typeof(CoverRequest), rate: "upload-session"),
        ["POST /api/v1/media/confirm"] = Op(Manage, 200, typeof(ConfirmMediaResponse), "400,403", typeof(ConfirmMediaRequest)),
        ["POST /api/v1/media/signed-urls"] = Op("read", 200, typeof(SignedUrlsResponse), "400,403,503", typeof(SignedUrlsRequest)),
        ["POST /api/v1/media/erase"] = Op(Erase, 202, typeof(EraseAccepted), "400,403,409,429", typeof(EraseRequest), rate: "account-erase"),
        ["GET /api/v1/media/erase/{id}"] = Op(Erase, 200, typeof(AccountJobDto), "403,404"),
        ["POST /api/v1/media/erase/{id}/cancel"] = Op(Erase, 200, typeof(AccountJobState), "403,404,409"),
        ["POST /api/v1/media/export"] = Op(Export, 202, typeof(AccountJobState), "403,409,429", typeof(ExportRequest), rate: "account-export"),
        ["GET /api/v1/media/export/{id}"] = Op(Export, 200, typeof(AccountJobDto), "403,404"),
        ["GET /api/v1/media/export/{id}/download"] = Op(Export, 200, typeof(ExportDownloadDto), "403,404,503"),
        ["GET /api/v1/media/export/download/{id}"] = File(Signature, "application/zip", "400,401,404", true),
        ["GET /api/v1/media/{id}/share"] = Op("read", 200, typeof(ShareMetadata), "403,404"),
        ["POST /api/v1/media/{id}/events"] = Op("read", 202, null, "400,403,404", typeof(PlaybackEventsRequest)),
        ["GET /api/v1/media/{id}/analytics"] = Op(Read, 200, typeof(AnalyticsResponse), "403"),
        ["GET /api/v1/media/analytics/top"] = Op(Read, 200, typeof(IReadOnlyList<TopMediaItem>), "400,403"),
        ["POST /api/v1/media/edits"] = Op(Edit, 202, typeof(EditAccepted), "400,403,404,409,429", typeof(CreateEditBody), rate: "edit-create"),
        ["GET /api/v1/media/edits/{id}"] = Op(Edit, 200, typeof(EditDetail), "403,404"),
        ["GET /api/v1/media/edits"] = Op(Edit, 200, typeof(EditPage), "403"),
        ["POST /api/v1/media/edits/{id}/cancel"] = Op(Edit, 200, typeof(EditState), "403,404,409"),
        ["POST /api/v1/media/collections"] = Op(Manage, 201, typeof(CollectionCreated), "400,403", typeof(CreateCollectionBody)),
        ["GET /api/v1/media/collections"] = Op(Read, 200, typeof(CollectionPage), "403"),
        ["GET /api/v1/media/collections/{id}"] = Op(Read, 200, typeof(CollectionDetail), "403,404"),
        ["PUT /api/v1/media/collections/{id}"] = Op(Manage, 200, typeof(CollectionUpdated), "400,403,404", typeof(UpdateCollectionBody)),
        ["PUT /api/v1/media/collections/{id}/items/order"] = Op(Manage, 200, typeof(CollectionOrderResponse), "400,403,404", typeof(CollectionItemsBody)),
        ["DELETE /api/v1/media/collections/{id}"] = Op(Manage, 204, null, "403,404"),
        ["POST /api/v1/media/collections/{id}/items"] = Op(Manage, 200, typeof(CollectionAddedResponse), "400,403,404", typeof(CollectionItemsBody)),
        ["DELETE /api/v1/media/collections/{id}/items/{mediaId}"] = Op(Manage, 204, null, "403,404"),
        ["POST /api/v1/businesses/{businessId}/media"] = Op("upload, and the token tenant must match businessId", 201, typeof(BusinessMedia), "400,403,413", typeof(IFormFile), "multipart/form-data"),
        ["PUT /api/v1/businesses/{businessId}/media/order"] = Op("manage, and the token tenant must match businessId", 204, null, "400,403,404", typeof(ReorderMediaRequest)),
        ["PUT /api/v1/businesses/{businessId}/media/{mediaId}/primary"] = Op("manage, and the token tenant must match businessId", 200, typeof(BusinessMedia), "403,404"),
        ["DELETE /api/v1/businesses/{businessId}/media/primary"] = Op("manage, and the token tenant must match businessId", 204, null, "403"),
        ["GET /api/v1/media/{mediaId}/content"] = File(Read, "application/octet-stream", "404", false),
        ["POST /api/v1/profile-images"] = Op(Manage, 200, typeof(ProfileImageResponse), "400,403,404", typeof(ProfileImageRequest)),
        ["DELETE /api/v1/profile-images"] = Op(Manage, 204, null, "400,403,404", typeof(ProfileImageDeleteRequest)),
        ["POST /api/v1/businesses/{businessId}/media-showcases"] = Op("manage, and the token tenant must match businessId", 201, typeof(ShowcaseResponse), "400,403,404", typeof(ShowcaseRequest)),
        ["GET /api/v1/businesses/{businessId}/media-showcases"] = Op("read or manage, and the token tenant must match businessId", 200, typeof(ShowcasePage), "403"),
        ["GET /api/v1/businesses/{businessId}/media-showcases/{showcaseId}"] = Op("read or manage, and the token tenant must match businessId", 200, typeof(ShowcaseResponse), "403,404"),
        ["PATCH /api/v1/businesses/{businessId}/media-showcases/{showcaseId}"] = Op("manage, and the token tenant must match businessId", 200, typeof(ShowcaseResponse), "400,403,404", typeof(ShowcaseRequest)),
        ["DELETE /api/v1/businesses/{businessId}/media-showcases/{showcaseId}"] = Op("manage, and the token tenant must match businessId", 204, null, "403,404")
    };
}

public sealed class ApiContractOperationFilter : IOperationFilter
{
    private static readonly Regex RouteConstraint = new(":[^}]+\\}", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        var method = context.ApiDescription.HttpMethod ?? "";
        var lookupMethod = method == "HEAD" ? "GET" : method;
        var key = lookupMethod + " /" + RouteConstraint.Replace(context.ApiDescription.RelativePath?.TrimEnd('/') ?? "", "}");
        if (!ApiContract.Operations.TryGetValue(key, out var contract)) return;
        var mutation = method is "POST" or "PUT" or "PATCH" or "DELETE";

        var scopeText = "Required scope: " + contract.Scope + ".";
        operation.Description = scopeText;
        operation.Extensions ??= new Dictionary<string, IOpenApiExtension>();
        operation.Extensions["x-required-scopes"] = new JsonNodeExtension(JsonValue.Create(contract.Scope)!);
        if (contract.Scope.StartsWith("none", StringComparison.Ordinal))
            operation.Security = contract.Scope == "none (signed query string)" ? [] : [new OpenApiSecurityRequirement(), new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference("Bearer", context.Document)] = [] }];

        AddHeaderParameter(operation, "X-Correlation-Id", "Optional. 1 to 128 characters of A-Z a-z 0-9 . _ -. Generated when missing or invalid, and always echoed on the response.", false);
        if (mutation) AddHeaderParameter(operation, "Idempotency-Key", "Optional. Up to 128 visible ASCII characters. A successful response is replayed for the same key and body; the same key with a different body returns 409.", false);
        if (key == "PATCH /api/v1/media/uploads/{id}") AddHeaderParameter(operation, "Upload-Offset", "Byte offset of this chunk.", true);

        if (contract.Body is not null) operation.RequestBody = Body(contract, context);

        var responses = new OpenApiResponses();
        var success = new OpenApiResponse { Description = "Success", Content = new Dictionary<string, OpenApiMediaType>(), Headers = new Dictionary<string, IOpenApiHeader>() };
        if (contract.FileType is not null)
            success.Content[contract.FileType] = new OpenApiMediaType { Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary" } };
        else if (contract.Response is not null)
            success.Content["application/json"] = new OpenApiMediaType { Schema = context.SchemaGenerator.GenerateSchema(contract.Response, context.SchemaRepository) };
        if (mutation) AddHeader(success, "Idempotency-Replayed", "Present with value true when a stored response is replayed.");
        responses[contract.Status.ToString()] = success;
        if (key == "POST /api/v1/media/erase")
            responses["200"] = JsonResponse("Dry run result", typeof(EraseDryRun), context);
        if (contract.FileType is not null)
        {
            responses["206"] = new OpenApiResponse { Description = "Partial content (Range request)" };
            responses["416"] = new OpenApiResponse { Description = "Range not satisfiable" };
            responses["304"] = new OpenApiResponse { Description = "Not modified (If-None-Match)" };
        }

        var errors = contract.Errors.Split(',').Select(int.Parse).ToHashSet();
        var path = key[(key.IndexOf(' ') + 1)..];
        if (contract.Scope == "any valid token") errors.Remove(403);
        if (contract.Scope != "none (signed query string)") errors.Add(401);
        if (path.Contains('{') || key.StartsWith("POST /api/v1/media/bulk-delete", StringComparison.Ordinal) || key.StartsWith("POST /api/v1/media/reorder", StringComparison.Ordinal)) errors.Add(404);
        if (mutation) { errors.Add(400); errors.Add(409); errors.Add(413); }
        if (contract.Body is not null) errors.Add(415);
        errors.Add(500);
        foreach (var status in errors.Order())
        {
            var response = JsonResponse(Describe(status, contract), typeof(ErrorResponse), context);
            response.Headers = new Dictionary<string, IOpenApiHeader>();
            if (status == 429 && contract.RateLimit is not null) AddHeader(response, "Retry-After", "Seconds to wait before retrying. Sent by the rate limiter.");
            responses[status.ToString()] = response;
        }

        foreach (var response in responses.Values.OfType<OpenApiResponse>())
        {
            response.Headers ??= new Dictionary<string, IOpenApiHeader>();
            AddHeader(response, "X-Correlation-Id", "Correlation id of this request.");
        }
        operation.Responses = responses;
    }

    private static OpenApiRequestBody Body(Operation contract, OperationFilterContext context)
    {
        var content = new Dictionary<string, OpenApiMediaType>();
        var binary = new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary" };
        var fileForm = new OpenApiSchema { Type = JsonSchemaType.Object, Properties = new Dictionary<string, IOpenApiSchema> { ["file"] = binary }, Required = new HashSet<string> { "file" } };
        if (contract.BodyType == "application/octet-stream") content[contract.BodyType] = new OpenApiMediaType { Schema = binary };
        else if (contract.BodyType == "multipart/form-data") content[contract.BodyType] = new OpenApiMediaType { Schema = fileForm };
        else content["application/json"] = new OpenApiMediaType { Schema = context.SchemaGenerator.GenerateSchema(contract.Body!, context.SchemaRepository) };
        if (contract.Body == typeof(CoverRequest)) content["multipart/form-data"] = new OpenApiMediaType { Schema = fileForm };
        var optional = contract.Body == typeof(ModerationActionRequest) || contract.Body == typeof(MultipartCompleteRequest);
        return new OpenApiRequestBody { Required = !optional, Content = content };
    }

    private static OpenApiResponse JsonResponse(string description, Type type, OperationFilterContext context) => new()
    {
        Description = description,
        Content = new Dictionary<string, OpenApiMediaType> { ["application/json"] = new() { Schema = context.SchemaGenerator.GenerateSchema(type, context.SchemaRepository) } }
    };

    private static string Describe(int status, Operation contract) => status switch
    {
        400 => "Invalid request: an error code and message. Includes invalid_idempotency_key and invalid_request.",
        401 => "unauthenticated (missing, invalid or expired token), or link_expired and invalid_signature on signed addresses.",
        403 => "insufficient_scope (requiredScopes lists the accepted scopes, any one of them), or referer_not_allowed.",
        404 => "not_found: missing, another tenant's or owner's, hidden by moderation, expired or restricted.",
        409 => "State conflict, idempotency_key_reused or idempotency_request_in_progress.",
        413 => "request_too_large or quota_exceeded.",
        415 => "unsupported_media_type.",
        429 => contract.RateLimit is null ? "Too many requests." : "rate_limit_exceeded (policy " + contract.RateLimit + ") or edit_queue_full.",
        501 => "The configured storage provider does not support this operation.",
        503 => "signing_unavailable: signed delivery is not configured.",
        _ => "internal_error"
    };

    private static void AddHeaderParameter(OpenApiOperation operation, string name, string description, bool required)
    {
        operation.Parameters ??= [];
        operation.Parameters.Add(new OpenApiParameter { Name = name, In = ParameterLocation.Header, Required = required, Description = description, Schema = new OpenApiSchema { Type = JsonSchemaType.String } });
    }

    private static void AddHeader(OpenApiResponse response, string name, string description)
    {
        response.Headers ??= new Dictionary<string, IOpenApiHeader>();
        response.Headers[name] = new OpenApiHeader { Description = description, Schema = new OpenApiSchema { Type = JsonSchemaType.String } };
    }
}

public sealed class ResponseRequiredSchemaFilter : ISchemaFilter
{
    private static readonly Type[] Shared = [typeof(MediaDto), typeof(VariantDto), typeof(ProcessingStepDto), typeof(MediaPage), typeof(MediaLookupItem), typeof(SignedUrlResponse), typeof(AccountJobDto), typeof(ExportDownloadDto), typeof(MediaModerationEvent), typeof(HlsLinkResponse)];
    private static readonly Type[] RequestTypes = [typeof(TakedownNoticeBody), typeof(CounterNoticeBody), typeof(CreateCollectionBody), typeof(UpdateCollectionBody), typeof(CollectionItemsBody), typeof(CreateEditBody), typeof(EditSpecification), typeof(EditTrim), typeof(EditCrop), typeof(EditAdjust), typeof(EditFade), typeof(EditOverlay), typeof(EditAudio), typeof(EditAudioTrack), typeof(EditOutput)];

    public void Apply(IOpenApiSchema schema, SchemaFilterContext context)
    {
        if (schema is not OpenApiSchema { Properties: { } properties } target) return;
        if (context.Type == typeof(ErrorResponse)) { target.Required = new HashSet<string> { "error", "message" }; return; }
        if (context.Type == typeof(PresignedUploadResponse)) { target.Required = new HashSet<string> { "uploadId", "expiresInSeconds", "completeUrl" }; return; }
        var isResponse = Shared.Contains(context.Type) || context.Type.Namespace == typeof(ErrorResponse).Namespace && !RequestTypes.Contains(context.Type);
        if (isResponse) target.Required = properties.Keys.ToHashSet();
    }
}

public sealed class ReadableEnumSchemaFilter : ISchemaFilter
{
    private static readonly Type[] Readable = [typeof(MediaType), typeof(ModerationState), typeof(ProcessingStatus), typeof(ProcessingStepStatus), typeof(UploadStatus), typeof(AccountJobStatus)];

    public void Apply(IOpenApiSchema schema, SchemaFilterContext context)
    {
        if (schema is not OpenApiSchema target || !Readable.Contains(context.Type)) return;
        target.Type = JsonSchemaType.String;
        target.Format = null;
        target.Enum = Enum.GetNames(context.Type).Select(name => (JsonNode)JsonValue.Create(name)!).ToList();
        target.Description = "Responses use the name. Requests accept the name or the number (" + string.Join(", ", Enum.GetNames(context.Type).Select((name, index) => index + " = " + name)) + ").";
    }
}