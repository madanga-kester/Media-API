using Media.Domain;
using Microsoft.Extensions.Options;
using System.Text.Json;
namespace Media.Application;
public sealed record UploadPolicy(long MaxBytes, TimeSpan SessionLifetime, IReadOnlySet<string> AllowedMimeTypes);
public interface IRequestIdentity { string? OwnerId { get; } string? TenantId { get; } IReadOnlySet<string> Scopes => new HashSet<string>(StringComparer.OrdinalIgnoreCase); string? ViewerCountry => null; int? ViewerAge => null; string? TrustedViewerCountry => null; string RestrictionOnMissingClaims => "Deny"; }
public interface IUploadTokenContext { long MaxBytes { get; } IReadOnlySet<string> AllowedTypes { get; } int? PendingHours { get; } Task<bool> TryConsumeUploadSessionAsync(CancellationToken ct); }
public interface IMediaAuthorization { Task<bool> CanUploadAsync(string? ownerId, string? tenantId, CancellationToken ct); Task<bool> CanAccessAsync(MediaAsset asset, string? ownerId, string? tenantId, CancellationToken ct); }
public interface IMalwareScanner { Task<ScanResult> ScanAsync(Stream content, CancellationToken ct); }
public interface IMediaUploadValidator { Task<UploadValidationResult> ValidateAsync(Stream content, string mimeType, long length, CancellationToken ct); }
public interface IMediaProcessor { Task<IReadOnlyList<MediaVariant>> ProcessAsync(MediaAsset asset, string sourceKey, CancellationToken ct); }
public interface IKnownHashList { Task<BlockedHash?> FindAsync(string sha256, CancellationToken ct); }
public sealed record UploadValidationResult(bool Valid, string? ErrorCode, int? Width, int? Height, double? DurationSeconds, bool HasAudio, double? LoudnessDb, string? AspectRatio);
public sealed class MediaValidationException(string code) : InvalidOperationException(code) { public string Code { get; } = code; }
public sealed record ScanResult(bool Clean, string? Reason = null);
public interface IObjectStorage { string ProviderName { get; } Task PutAsync(string key, Stream content, string contentType, CancellationToken ct); Task<Stream> OpenReadAsync(string key, CancellationToken ct); Task DeleteAsync(string key, CancellationToken ct); Task DeletePrefixAsync(string prefix, CancellationToken ct); Task<bool> ExistsAsync(string key, CancellationToken ct); Task<IReadOnlyList<string>> ListKeysAsync(CancellationToken ct); }
public interface IPresignedUploadStorage { Task<string> CreatePresignedPutAsync(string key, string contentType, TimeSpan lifetime, CancellationToken ct); }
public interface IMultipartUploadStorage
{
    Task<string> InitiateMultipartAsync(string key, string contentType, CancellationToken ct);
    Task<IReadOnlyList<PresignedPartUpload>> CreatePresignedPartsAsync(string key, string uploadId, int partCount, TimeSpan lifetime, CancellationToken ct);
    Task CompleteMultipartAsync(string key, string uploadId, IReadOnlyList<MultipartPart> parts, CancellationToken ct);
    Task AbortMultipartAsync(string key, string uploadId, CancellationToken ct);
    Task<IReadOnlyList<IncompleteMultipartUpload>> ListIncompleteMultipartUploadsAsync(CancellationToken ct);
}
public sealed record MultipartPart(int PartNumber, string ETag);
public sealed record PresignedPartUpload(int PartNumber, string Url);
public sealed record IncompleteMultipartUpload(string Key, string UploadId, DateTime InitiatedAt);
public sealed record PresignedUploadRequest(string FileName, long Length, string? ContentType, int Parts = 1, DateTimeOffset? ExpiresAt = null, int? ExpiresInSeconds = null, double? FocalX = null, double? FocalY = null, bool? ApplyWatermark = null, bool? IsPublic = null, string? AltText = null, string? Title = null, IReadOnlyList<string>? Tags = null);
public sealed record MultipartCompleteRequest(IReadOnlyList<MultipartPart> Parts);
public sealed record CreateUploadRequest(string FileName, long Length, string? ContentType, string? OwnerId, string? TenantId, DateTimeOffset? ExpiresAt = null, int? ExpiresInSeconds = null, double? FocalX = null, double? FocalY = null, bool? ApplyWatermark = null, bool? IsPublic = null, string? AltText = null, string? Title = null, IReadOnlyList<string>? Tags = null);
public sealed record MediaDto(Guid Id,string UploadedBy,string OriginalFileName,string MimeType,long Size,MediaType MediaType,ProcessingStatus Status,int? Width,int? Height,double? DurationSeconds,bool HasAudio,string? AspectRatio,string? Placeholder,string? DominantColor,string? HlsMasterUrl,string? DefaultPosterUrl,IReadOnlyList<string> PosterUrls,IReadOnlyList<VariantDto> Variants,IReadOnlyList<ProcessingStepDto> ProcessingSteps = null!, ModerationState ModerationState = ModerationState.Approved, DateTimeOffset? ExpiresAt = null, double? FocalX = null, double? FocalY = null, IReadOnlyList<string>? BlockedCountries = null, int? MinViewerAge = null, bool IsAiGenerated = false, string? Label = null, IReadOnlyDictionary<string,string>? PublicUrls = null, bool IsPending = false, string? AltText = null, string? Title = null, IReadOnlyList<string>? Tags = null, int SortOrder = 0, bool IsPublic = false, bool ApplyWatermark = false);
public sealed record ProcessingStepDto(string Step, ProcessingStepStatus Status, int Attempts, string? LastError, DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt);
public sealed record VariantDto(string Name,string ContentType,long Size,int? Width,int? Height,string Url);
public sealed record MediaListQuery(int Page = 1, int PageSize = 25, MediaType? MediaType = null, ProcessingStatus? Status = null, string? MimeType = null, string? FileName = null, long? MinSize = null, long? MaxSize = null, DateTimeOffset? CreatedFrom = null, DateTimeOffset? CreatedTo = null, string? Tags = null, string? UploadedBy = null, string Sort = "created_desc", string? Cursor = null, ModerationState? ModerationState = null, Guid? CollectionId = null);
public sealed record MediaPage(IReadOnlyList<MediaDto> Items, int Page, int PageSize, int TotalCount, int TotalPages, string? NextCursor = null);
public sealed record MediaLookupRequest(IReadOnlyList<Guid> MediaIds, ModerationState? ModerationState = null);
public sealed record MediaLookupItem(Guid Id, bool Exists, bool Available, ProcessingStatus? Status, MediaType? Type, ModerationState? ModerationState = null);
public sealed record UpdateMediaMetadataRequest(string? AltText, string? Title, IReadOnlyList<string>? Tags, int? SortOrder, bool? IsPublic, DateTimeOffset? ExpiresAt = null, double? FocalX = null, double? FocalY = null, IReadOnlyList<string>? BlockedCountries = null, int? MinViewerAge = null, bool? IsAiGenerated = null, string? Label = null, bool? ApplyWatermark = null);
public sealed record ReorderMediaRequest(IReadOnlyList<Guid> MediaIds);
public sealed record AttachMediaRequest(string EntityType, string EntityId, string Role, int SortOrder = 0);
public sealed record ProfileImageRequest(Guid MediaId, string Slot);
public sealed record ProfileImageDeleteRequest(string Slot);
public sealed record ShowcaseItemRequest(Guid MediaId, string? Caption = null);
public sealed record ShowcaseRequest(string Title, string? Description, bool? IsPublished, IReadOnlyList<ShowcaseItemRequest>? Items);
public sealed record SignedUrlResponse(string Url, DateTimeOffset ExpiresAt);
public sealed record SetQuotaRequest(long MaxBytes, long MaxFiles);
public sealed record ModerationActionRequest(string? ReasonCode = null, bool AddToBlocklist = false);
public sealed record CoverRequest(string? PosterName, string? StorageKey, Guid? MediaId = null);
public sealed class DocumentsOptions { public bool AllowOffice { get; set; } = false; public bool InlinePdf { get; set; } = false; public long MaxBytes { get; set; } = 100000000; }
public sealed class AudioProcessingOptions { public double MaxDurationSeconds { get; set; } = 300; public string Bitrate { get; set; } = "96k"; public double LoudnessLufs { get; set; } = -16; public int WaveformPoints { get; set; } = 100; }
public sealed class QuotaPolicyOptions { public long DefaultMaxBytes { get; set; } = 5000000000; public long DefaultMaxFiles { get; set; } = 5000; }
public sealed class ModerationUploadOptions { public bool HoldNewUploads { get; set; } }
public sealed record EraseRequest(string Target, string? UploadedBy, string Confirm, int? GraceDays, string? Reason, bool DryRun = false);
public sealed record ExportRequest(string? UploadedBy, DateTimeOffset? CreatedFrom, DateTimeOffset? CreatedTo, MediaType? MediaType, string? EntityType, string? EntityId);
public sealed record AccountJobDto(Guid Id, AccountJobStatus Status, int AssetCount, int DeletedAssetCount, long DeletedBytes, int FileCount, int ExcludedCount, long TotalBytes, long ExportBytes, DateTimeOffset? GraceUntil, DateTimeOffset? ExpiresAt, string? ErrorCode);
public sealed record ExportDownloadDto(string Url, DateTimeOffset ExpiresAt);
public sealed class EraseOptions { public int DefaultGraceDays { get; set; } public int MaxGraceDays { get; set; } = 90; public int PollSeconds { get; set; } = 5; public int MaxAttempts { get; set; } = 5; public int RetryDelayMinutes { get; set; } = 5; }
public sealed class ExportOptions { public long MaxBytes { get; set; } = 5000000000; public int MaxFiles { get; set; } = 100000; public int LinkTtlMinutes { get; set; } = 60; public int RetentionDays { get; set; } = 7; public int PollSeconds { get; set; } = 5; public int MaxAttempts { get; set; } = 3; public int LeaseMinutes { get; set; } = 15; }
public sealed class MediaExpiryOptions { public int MaxDays { get; set; } = 30; public int PollSeconds { get; set; } = 30; }
public sealed class PendingUploadsOptions { public int Hours { get; set; } = 0; public int MaxHours { get; set; } = 720; }
public sealed record ConfirmMediaRequest(IReadOnlyList<Guid> Ids, int? ExpiresInHours = null);
public sealed record SignedUrlsRequest(IReadOnlyList<Guid> Ids, string? Variant, int TtlSeconds = 300);
public sealed class UsageOptions { public int TopUploaders { get; set; } = 10; public int[] WarningPercents { get; set; } = [80, 100]; }
public sealed record PlaybackEvent(string Type, long WatchedMs, double Position);
public sealed record PlaybackEventsRequest(IReadOnlyList<PlaybackEvent> Events);
public sealed class PlaybackAnalyticsOptions { public int RetentionDays { get; set; } = 400; public int MaxBatch { get; set; } = 50; public int MaxPayloadBytes { get; set; } = 65536; }

public sealed record CreateEditRequest(Guid SourceMediaId, bool Preview, JsonElement Edits);
public sealed partial class EditOptions { public int MaxOverlays { get; set; } = 20; public int TimeoutSeconds { get; set; } = 600; public int MaxQueuedPerTenant { get; set; } = 5; public int PreviewRetentionHours { get; set; } = 24; public int MaxDurationSeconds { get; set; } = 90; public bool PreviewEnabled { get; set; } }
