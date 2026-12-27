using System.Data;
using System.IO.Compression;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Media.Domain;
using System.Text.Json;

namespace Media.Application;

public sealed class MediaService(MediaDb db, IObjectStorage storage, IMultipartUploadStorage multipartStorage, IMediaAuthorization auth, IMalwareScanner scanner, IMediaUploadValidator validator, UploadPolicy policy, IRequestIdentity identity, IOptions<QuotaPolicyOptions> quotaOptions, IOptions<ModerationUploadOptions> moderationOptions, IOptions<MediaExpiryOptions>? expiryOptions = null, IOptions<PendingUploadsOptions>? pendingOptions = null, IOptions<DocumentsOptions>? documentOptions = null, IOptions<UsageOptions>? usageOptions = null)
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SemaphoreSlim> SessionLocks = new();
    private static string TempPath(Guid id) => Path.Combine(Path.GetTempPath(), "mabiz-media", $"{id:N}.upload");

    private async Task RecordQuotaWarningAsync(StoreQuota quota, UsageOptions options, CancellationToken ct)
    {
        var percent = Math.Max(quota.MaxBytes <= 0 ? 0 : (int)(quota.UsedBytes * 100 / quota.MaxBytes), quota.MaxFiles <= 0 ? 0 : (int)(quota.UsedFiles * 100 / quota.MaxFiles));
        var thresholds = (options.WarningPercents ?? [80, 100]).Distinct().Where(x => x > 0 && x <= 100).OrderBy(x => x).ToArray();
        var state = await db.QuotaWarningStates.SingleOrDefaultAsync(x => x.TenantId == quota.TenantId, ct); var isNew = state is null; state ??= new QuotaWarningState { TenantId = quota.TenantId };
        if (thresholds.Length == 0) return;
        if (percent < thresholds[0]) state.LastWarningPercent = 0;
        else { var threshold = thresholds.LastOrDefault(x => percent >= x); if (threshold > state.LastWarningPercent) { var payload = $"{{\"tenantId\":\"{quota.TenantId}\",\"percent\":{threshold},\"cycle\":\"{Guid.NewGuid():N}\"}}"; db.OutboxEvents.Add(new OutboxEvent { EventType = "quota-warning", TenantId = quota.TenantId, PayloadJson = payload }); state.LastWarningPercent = threshold; } }
        if (isNew) db.QuotaWarningStates.Add(state); else db.QuotaWarningStates.Update(state);
    }

    public async Task<UploadSession> CreateUploadAsync(CreateUploadRequest request, CancellationToken ct)
    {
        var token = identity as IUploadTokenContext;
        var effectiveMaxBytes = token is null || token.MaxBytes <= 0 ? policy.MaxBytes : Math.Min(policy.MaxBytes, token.MaxBytes);
        if (string.IsNullOrWhiteSpace(request.FileName) || request.Length <= 0 || request.Length > effectiveMaxBytes)
            throw new InvalidOperationException("Invalid upload request.");
        if (token is not null && token.AllowedTypes.Count > 0 && (string.IsNullOrWhiteSpace(request.ContentType) || !token.AllowedTypes.Contains(request.ContentType)))
            throw new InvalidOperationException("Content type is not allowed by upload token.");
        var ownerId = identity.OwnerId;
        var tenantId = identity.TenantId;
        if (ownerId is null || tenantId is null || !await auth.CanUploadAsync(ownerId, tenantId, ct)) throw new UnauthorizedAccessException();
        if (token is not null && !await token.TryConsumeUploadSessionAsync(ct)) throw new UnauthorizedAccessException("upload_token_session_limit");

        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                var quota = await db.StoreQuotas.FromSqlInterpolated($"SELECT * FROM \"StoreQuotas\" WHERE \"TenantId\" = {tenantId} FOR UPDATE").SingleOrDefaultAsync(ct);
                if (quota is null)
                {
                    quota = new StoreQuota { TenantId = tenantId, MaxBytes = quotaOptions.Value.DefaultMaxBytes, MaxFiles = quotaOptions.Value.DefaultMaxFiles };
                    db.StoreQuotas.Add(quota);
                    await db.SaveChangesAsync(ct);
                }
                if (quota.UsedBytes > quota.MaxBytes - request.Length || quota.UsedFiles >= quota.MaxFiles) throw new QuotaExceededException();
                quota.UsedBytes += request.Length; quota.UsedFiles++; quota.UpdatedAt = DateTimeOffset.UtcNow; if (usageOptions is not null) await RecordQuotaWarningAsync(quota, usageOptions.Value, ct);
                var requestedExpiry = request.ExpiresAt ?? (request.ExpiresInSeconds is > 0 ? DateTimeOffset.UtcNow.AddSeconds(request.ExpiresInSeconds.Value) : null); if (requestedExpiry is not null) requestedExpiry = requestedExpiry.Value > DateTimeOffset.UtcNow.AddDays(Math.Max(1, expiryOptions?.Value.MaxDays ?? 30)) ? DateTimeOffset.UtcNow.AddDays(Math.Max(1, expiryOptions?.Value.MaxDays ?? 30)) : requestedExpiry;
                var session = new UploadSession { OriginalFileName = Path.GetFileName(request.FileName), ExpectedLength = request.Length, DeclaredContentType = request.ContentType, OwnerId = ownerId, TenantId = tenantId, TempKey = $"quarantine/{Guid.NewGuid():N}.upload", Status = UploadStatus.Uploading, ExpiresAt = DateTimeOffset.UtcNow + policy.SessionLifetime, MediaExpiresAt = requestedExpiry };
                session.FocalX = request.FocalX; session.FocalY = request.FocalY; session.ApplyWatermark = request.ApplyWatermark; session.IsPublic = request.IsPublic; session.AltText = request.AltText; session.Title = request.Title; session.TagsJson = JsonSerializer.Serialize(request.Tags ?? []);
                db.UploadSessions.Add(session);
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return session;
            }
            catch (DbUpdateException) when (attempt < 3)
            {
                db.ChangeTracker.Clear();
                await Task.Delay(TimeSpan.FromMilliseconds(25 * (attempt + 1)), ct);
            }
            catch (PostgresException) when (attempt < 3)
            {
                db.ChangeTracker.Clear();
                await Task.Delay(TimeSpan.FromMilliseconds(25 * (attempt + 1)), ct);
            }
            catch (InvalidOperationException ex) when (attempt < 3 && ex.InnerException is PostgresException { SqlState: "40001" })
            {
                db.ChangeTracker.Clear();
                await Task.Delay(TimeSpan.FromMilliseconds(25 * (attempt + 1)), ct);
            }
        }
        throw new InvalidOperationException("Could not reserve upload quota.");
    }

    public async Task AppendAsync(Guid id, Stream chunk, long offset, CancellationToken ct)
    {
        if (offset < 0) throw new InvalidOperationException("Invalid upload offset.");
        var gate = SessionLocks.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlRawAsync("SET TRANSACTION ISOLATION LEVEL SERIALIZABLE", ct);
            var session = await db.UploadSessions.SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw new KeyNotFoundException();
            if (session.OwnerId != identity.OwnerId || session.TenantId != identity.TenantId || !await auth.CanUploadAsync(identity.OwnerId, identity.TenantId, ct)) throw new UnauthorizedAccessException();
            if (session.ExpiresAt <= DateTimeOffset.UtcNow) { session.Status = UploadStatus.Expired; await db.SaveChangesAsync(ct); throw new InvalidOperationException("Upload expired."); }
            if (session.Status != UploadStatus.Uploading) throw new InvalidOperationException("Upload is not writable.");
            if (offset != session.Offset) throw new InvalidOperationException("Upload offset conflict.");
            var path = TempPath(id); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var existingLength = File.Exists(path) ? new FileInfo(path).Length : 0;
            if (existingLength != session.Offset) throw new InvalidOperationException("Upload storage is inconsistent; restart the upload.");
            await using (var output = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan)) await chunk.CopyToAsync(output, ct);
            var newLength = new FileInfo(path).Length;
            if (newLength > session.ExpectedLength) { File.Delete(path); throw new InvalidOperationException("Upload exceeds declared length."); }
            session.Offset = newLength; session.Status = newLength == session.ExpectedLength ? UploadStatus.Uploaded : UploadStatus.Uploading; session.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { File.Delete(TempPath(id)); } catch { }
            try
            {
                var session = await db.UploadSessions.SingleOrDefaultAsync(x => x.Id == id, CancellationToken.None);
                if (session is not null) await ReleaseUploadReservationAsync(session, CancellationToken.None);
            }
            catch { }
            throw;
        }
        finally { gate.Release(); }
    }

    public async Task<MediaAsset> CompletePresignedAsync(Guid id, IReadOnlyList<MultipartPart>? parts, CancellationToken ct)
    {
        var session = await db.UploadSessions.SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw new KeyNotFoundException();
        if (session.OwnerId != identity.OwnerId || session.TenantId != identity.TenantId || !await auth.CanUploadAsync(identity.OwnerId, identity.TenantId, ct)) throw new UnauthorizedAccessException();
        var path = TempPath(id);
        try
        {
            if (session.ExpiresAt <= DateTimeOffset.UtcNow) { await ExpireAsync(id, ct); throw new InvalidOperationException("Upload expired."); }
            if (session.Status != UploadStatus.Uploading) throw new InvalidOperationException("Upload is incomplete or not ready.");
            if (session.MultipartUploadId is not null)
            {
                if (parts is null || parts.Count == 0 || parts.Count > 10000) throw new InvalidOperationException("Multipart part list is missing or invalid.");
                await multipartStorage.CompleteMultipartAsync(session.TempKey, session.MultipartUploadId, parts, ct);
                session.MultipartUploadId = null;
            }
            else if (parts is not null && parts.Count > 0) throw new InvalidOperationException("A part list is not valid for a single-part upload.");
            if (!await storage.ExistsAsync(session.TempKey, ct)) throw new InvalidOperationException("Presigned upload object is missing.");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using (var remote = await storage.OpenReadAsync(session.TempKey, ct))
            await using (var local = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                await remote.CopyToAsync(local, ct);
            var actualLength = new FileInfo(path).Length;
            if (actualLength != session.ExpectedLength) throw new InvalidOperationException("Uploaded object size does not match the declared length.");
            session.Offset = actualLength; session.Status = UploadStatus.Uploaded; session.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            return await CompleteAsync(id, ct);
        }
        catch
        {
            try { if (session.MultipartUploadId is not null) await multipartStorage.AbortMultipartAsync(session.TempKey, session.MultipartUploadId, CancellationToken.None); } catch { }
            try { await storage.DeleteAsync(session.TempKey, CancellationToken.None); } catch { }
            try { File.Delete(path); } catch { }
            try { await ReleaseUploadReservationAsync(session, CancellationToken.None); } catch { }
            throw;
        }
    }

    public async Task AbortPresignedAsync(Guid id, CancellationToken ct)
    {
        var session = await db.UploadSessions.SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw new KeyNotFoundException();
        if (session.OwnerId != identity.OwnerId || session.TenantId != identity.TenantId || !await auth.CanUploadAsync(identity.OwnerId, identity.TenantId, ct)) throw new UnauthorizedAccessException();
        if (session.Status is UploadStatus.Completed or UploadStatus.Processing) throw new InvalidOperationException("Upload cannot be cancelled in its current state.");
        if (session.MultipartUploadId is not null) await multipartStorage.AbortMultipartAsync(session.TempKey, session.MultipartUploadId, ct);
        try { await storage.DeleteAsync(session.TempKey, ct); } catch { }
        await CancelAsync(id, identity.OwnerId, identity.TenantId, ct);
    }

    public async Task ExpireAsync(Guid id, CancellationToken ct)
    {
        var session = await db.UploadSessions.SingleOrDefaultAsync(x => x.Id == id, ct);
        if (session is null || session.ExpiresAt > DateTimeOffset.UtcNow || session.Status is not (UploadStatus.Uploading or UploadStatus.Pending)) return;
        if (session.MultipartUploadId is not null) try { await multipartStorage.AbortMultipartAsync(session.TempKey, session.MultipartUploadId, ct); } catch { }
        try { await storage.DeleteAsync(session.TempKey, ct); } catch { }
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var quota = session.TenantId is null ? null : await db.StoreQuotas.FromSqlInterpolated($"SELECT * FROM \"StoreQuotas\" WHERE \"TenantId\" = {session.TenantId} FOR UPDATE").SingleOrDefaultAsync(ct);
        if (quota is not null) { quota.UsedBytes = Math.Max(0, quota.UsedBytes - session.ExpectedLength); quota.UsedFiles = Math.Max(0, quota.UsedFiles - 1); quota.UpdatedAt = DateTimeOffset.UtcNow; }
        session.Status = UploadStatus.Expired; session.UpdatedAt = DateTimeOffset.UtcNow; session.MultipartUploadId = null;
        await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
        try { File.Delete(TempPath(id)); } catch { }
    }

    public async Task<UploadSession> GetAsync(Guid id, CancellationToken ct) => await db.UploadSessions.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw new KeyNotFoundException();

    public async Task<MediaAsset> CompleteAsync(Guid id, CancellationToken ct, bool requireImage = false)
    {
        var session = await db.UploadSessions.SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw new KeyNotFoundException();
        if (session.OwnerId != identity.OwnerId || session.TenantId != identity.TenantId || !await auth.CanUploadAsync(identity.OwnerId, identity.TenantId, ct)) throw new UnauthorizedAccessException();
        if (session.Status != UploadStatus.Uploaded || session.Offset != session.ExpectedLength) throw new InvalidOperationException("Upload is incomplete or not ready.");
        var path = TempPath(id);
        try
        {
            if (!File.Exists(path) && await storage.ExistsAsync(session.TempKey, ct)) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); await using var remote = await storage.OpenReadAsync(session.TempKey, ct); await using var local = File.Create(path); await remote.CopyToAsync(local, ct); }
            if (!File.Exists(path) || new FileInfo(path).Length != session.ExpectedLength) throw new InvalidOperationException("Upload storage is inconsistent.");
            await using var input = File.OpenRead(path);
            var scan = await scanner.ScanAsync(input, ct);
            if (!scan.Clean) throw new InvalidOperationException("Upload rejected by malware scanning.");
            input.Position = 0;
            var detected = FileSignature.Detect(input);
            if (detected is null && FileSignature.IsUnsupportedHeicOrAvif(input)) throw new MediaValidationException("unsupported_media_format");
            if (detected is null || !policy.AllowedMimeTypes.Contains(detected.Value.mime)) throw new InvalidOperationException("Unsupported media content.");
            if (detected.Value.mime.StartsWith("application/vnd.openxmlformats", StringComparison.OrdinalIgnoreCase) && !(documentOptions?.Value.AllowOffice ?? false)) throw new InvalidOperationException("office_documents_disabled");
            if (detected.Value.mime.StartsWith("application/vnd.ms-", StringComparison.OrdinalIgnoreCase) || detected.Value.mime.Contains("macroenabled", StringComparison.OrdinalIgnoreCase) || FileSignature.HasMacroPayload(input)) throw new InvalidOperationException("macro_enabled_documents_disabled");
            if ((detected.Value.mime == "application/pdf" || detected.Value.mime.StartsWith("application/vnd.", StringComparison.OrdinalIgnoreCase)) && session.ExpectedLength > (documentOptions?.Value.MaxBytes ?? 100000000)) throw new InvalidOperationException("document_too_large");
            if (FileSignature.HasTrailingImagePayload(input, detected.Value.mime)) throw new InvalidOperationException("Image content contains a trailing payload.");
            if (requireImage && !detected.Value.mime.StartsWith("image/", StringComparison.Ordinal)) throw new MediaValidationException("image_required");
            if (identity is IUploadTokenContext tokenContext && tokenContext.AllowedTypes.Count > 0 && !tokenContext.AllowedTypes.Contains(detected.Value.mime)) throw new InvalidOperationException("Content type is not allowed by upload token.");
            input.Position = 0;
            var validation = await validator.ValidateAsync(input, detected.Value.mime, session.ExpectedLength, ct);
            if (!validation.Valid) throw new MediaValidationException(validation.ErrorCode ?? "invalid_media");
            input.Position = 0;
            var asset = new MediaAsset { OriginalFileName = session.OriginalFileName, DetectedMimeType = detected.Value.mime, Extension = detected.Value.ext, FileSize = session.ExpectedLength, MediaType = detected.Value.mime.StartsWith("video/", StringComparison.Ordinal) ? MediaType.Video : detected.Value.mime.StartsWith("audio/", StringComparison.Ordinal) ? MediaType.Audio : detected.Value.mime == "application/pdf" || detected.Value.mime.StartsWith("application/vnd.openxmlformats", StringComparison.Ordinal) ? MediaType.Document : MediaType.Image, Width = validation.Width, Height = validation.Height, DurationSeconds = validation.DurationSeconds, HasAudio = validation.HasAudio, AudioLoudnessDb = validation.LoudnessDb, AspectRatio = validation.AspectRatio, OwnerId = session.OwnerId, TenantId = session.TenantId, StorageProvider = storage.ProviderName, ModerationState = moderationOptions.Value.HoldNewUploads ? ModerationState.PendingReview : ModerationState.Approved, ModerationReason = moderationOptions.Value.HoldNewUploads ? "new_upload_review" : null, ModeratedAt = moderationOptions.Value.HoldNewUploads ? DateTimeOffset.UtcNow : null, ModeratedBy = moderationOptions.Value.HoldNewUploads ? "system" : null, FocalX = session.FocalX, FocalY = session.FocalY, ApplyWatermark = session.ApplyWatermark ?? false, OriginalStorageKey = $"originals/{Guid.NewGuid():N}{detected.Value.ext}", ExpiresAt = session.MediaExpiresAt, IsPublic = session.IsPublic ?? false, AltText = session.AltText, Title = session.Title, TagsJson = session.TagsJson, IsPending = Math.Max(pendingOptions?.Value.Hours ?? 0, (identity as IUploadTokenContext)?.PendingHours ?? 0) > 0 };
            if (asset.IsPending) asset.ExpiresAt = DateTimeOffset.UtcNow.AddHours(Math.Min(pendingOptions?.Value.MaxHours ?? 720, Math.Max(pendingOptions?.Value.Hours ?? 0, (identity as IUploadTokenContext)?.PendingHours ?? 0)));
            input.Position = 0;
            await storage.PutAsync(asset.OriginalStorageKey, input, asset.DetectedMimeType, ct);
            session.Status = UploadStatus.Processing;
            db.MediaAssets.Add(asset); db.MediaProcessingJobs.Add(new MediaProcessingJob { MediaAsset = asset });
            db.MediaProcessingSteps.AddRange(new[] { "validate", "hash", "scan", "video-quality", "transcode-ladder", "hls", "cover-selection", "previews", "posters", "crop-presets", "watermark", "placeholders", "safety-scan" }.Select(step => new MediaProcessingStep { MediaAssetId = asset.Id, Step = step }));
            try { File.Delete(path); } catch { }
            try { await storage.DeleteAsync(session.TempKey, ct); } catch { }
            await db.SaveChangesAsync(ct);
            return asset;
        }
        catch
        {
            try { File.Delete(path); } catch { }
            await ReleaseUploadReservationAsync(session, ct);
            throw;
        }
    }

    private async Task ReleaseUploadReservationAsync(UploadSession session, CancellationToken ct)
    {
        if (session.Status is not (UploadStatus.Uploaded or UploadStatus.Uploading)) return;
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var quota = session.TenantId is null ? null : await db.StoreQuotas.FromSqlInterpolated($"SELECT * FROM \"StoreQuotas\" WHERE \"TenantId\" = {session.TenantId} FOR UPDATE").SingleOrDefaultAsync(ct);
        if (quota is not null) { quota.UsedBytes = Math.Max(0, quota.UsedBytes - session.ExpectedLength); quota.UsedFiles = Math.Max(0, quota.UsedFiles - 1); quota.UpdatedAt = DateTimeOffset.UtcNow; }
        session.Status = UploadStatus.Cancelled; session.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task CancelAsync(Guid id, string? ownerId, string? tenantId, CancellationToken ct)
    {
        var session = await db.UploadSessions.SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw new KeyNotFoundException();
        if (session.OwnerId != ownerId || session.TenantId != tenantId) throw new UnauthorizedAccessException();
        if (session.Status is UploadStatus.Completed or UploadStatus.Processing) throw new InvalidOperationException("Upload cannot be cancelled in its current state.");
        if (session.Status is UploadStatus.Uploading or UploadStatus.Uploaded)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var quota = session.TenantId is null ? null : await db.StoreQuotas.FromSqlInterpolated($"SELECT * FROM \"StoreQuotas\" WHERE \"TenantId\" = {session.TenantId} FOR UPDATE").SingleOrDefaultAsync(ct);
            if (quota is not null) { quota.UsedBytes = Math.Max(0, quota.UsedBytes - session.ExpectedLength); quota.UsedFiles = Math.Max(0, quota.UsedFiles - 1); quota.UpdatedAt = DateTimeOffset.UtcNow; }
            session.Status = UploadStatus.Cancelled; session.UpdatedAt = DateTimeOffset.UtcNow; await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
        }
        else { session.Status = UploadStatus.Cancelled; session.UpdatedAt = DateTimeOffset.UtcNow; await db.SaveChangesAsync(ct); }
        try { File.Delete(TempPath(id)); } catch { }
        try { await storage.DeleteAsync(session.TempKey, ct); } catch { }
    }
}

public sealed class DenyAuthorization : IMediaAuthorization { public Task<bool> CanUploadAsync(string? ownerId, string? tenantId, CancellationToken ct) => Task.FromResult(false); public Task<bool> CanAccessAsync(MediaAsset asset, string? ownerId, string? tenantId, CancellationToken ct) => Task.FromResult(false); }
public sealed class NullRequestIdentity : IRequestIdentity { public string? OwnerId => null; public string? TenantId => null; }
public sealed class RejectingMalwareScanner : IMalwareScanner { public Task<ScanResult> ScanAsync(Stream content, CancellationToken ct) => Task.FromResult(new ScanResult(false, "No malware scanner has been configured.")); }

public static class FileSignature
{
    public static bool HasTrailingImagePayload(Stream stream, string mime)
    {
        if (!stream.CanSeek || stream.Length > int.MaxValue) return true;
        var bytes = new byte[(int)stream.Length]; stream.Position = 0; stream.ReadExactly(bytes); stream.Position = 0;
        if (mime == "image/png")
        {
            if (bytes.Length < 20 || !bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return false;
            var offset = 8;
            while (offset <= bytes.Length - 12)
            {
                var chunkLength = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4));
                if (chunkLength > int.MaxValue || offset + 12L + chunkLength > bytes.Length) return true;
                var isEnd = bytes.AsSpan(offset + 4, 4).SequenceEqual("IEND"u8); offset += 12 + (int)chunkLength;
                if (isEnd) return offset != bytes.Length;
            }
            return true;
        }
        if (mime == "image/jpeg") return bytes.Length < 2 || bytes[^2] != 0xff || bytes[^1] != 0xd9;
        if (mime == "image/gif") return bytes.Length == 0 || bytes[^1] != 0x3b;
        if (mime == "image/webp") return bytes.Length < 12 || System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4, 4)) + 8 != bytes.Length;
        return false;
    }

    public static bool IsUnsupportedHeicOrAvif(Stream stream)
    {
        Span<byte> b = stackalloc byte[16]; var n = stream.Read(b); stream.Position = 0;
        if (n < 12 || !b[4..8].SequenceEqual("ftyp"u8)) return false;
        var brand = System.Text.Encoding.ASCII.GetString(b[8..12]);
        return brand is "heic" or "heix" or "hevc" or "hevx" or "mif1" or "msf1";
    }

    public static (string mime, string ext)? Detect(Stream stream)
    {
        if (IsUnsupportedHeicOrAvif(stream)) return null;
        Span<byte> b = stackalloc byte[16]; var n = stream.Read(b); stream.Position = 0;
        if (n >= 3 && b[..3].SequenceEqual(new byte[] { 0xFF, 0xD8, 0xFF })) return ("image/jpeg", ".jpg");
        if (n >= 8 && b[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return ("image/png", ".png");
        if (n >= 6 && (b[..6].SequenceEqual("GIF87a"u8) || b[..6].SequenceEqual("GIF89a"u8))) return ("image/gif", ".gif");
        if (n >= 12 && b[..4].SequenceEqual("RIFF"u8) && b[8..12].SequenceEqual("WEBP"u8)) return ("image/webp", ".webp");
        if (n >= 12 && b[4..8].SequenceEqual("ftyp"u8))
        {
            var brand = System.Text.Encoding.ASCII.GetString(b[8..12]);
            if (brand is "avif" or "avis") return ("image/avif", ".avif");
            if (brand is "M4A " or "M4B " or "mp42") return ("audio/mp4", ".m4a");
            return ("video/mp4", ".mp4");
        }
        if (n >= 3 && b[..3].SequenceEqual("ID3"u8)) return ("audio/mpeg", ".mp3");
        if (n >= 2 && b[0] == 0xff && (b[1] & 0xe0) == 0xe0) return ("audio/mpeg", ".mp3");
        if (n >= 4 && b[..4].SequenceEqual("OggS"u8)) return ("audio/ogg", ".ogg");
        if (n >= 12 && b[..4].SequenceEqual("RIFF"u8) && b[8..12].SequenceEqual("WAVE"u8)) return ("audio/wav", ".wav");
        if (n >= 4 && b[..4].SequenceEqual(new byte[] { 0x25, 0x50, 0x44, 0x46 })) return ("application/pdf", ".pdf");
        if (n >= 4 && b[..4].SequenceEqual(new byte[] { 0x50, 0x4b, 0x03, 0x04 }))
        {
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, true);
            var names = archive.Entries.Select(x => x.FullName).ToArray();
            if (names.Any(x => x.StartsWith("word/", StringComparison.OrdinalIgnoreCase))) return ("application/vnd.openxmlformats-officedocument.wordprocessingml.document", ".docx");
            if (names.Any(x => x.StartsWith("xl/", StringComparison.OrdinalIgnoreCase))) return ("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", ".xlsx");
            if (names.Any(x => x.StartsWith("ppt/", StringComparison.OrdinalIgnoreCase))) return ("application/vnd.openxmlformats-officedocument.presentationml.presentation", ".pptx");
        }
        if (n >= 4 && b[..4].SequenceEqual(new byte[] { 0x1A, 0x45, 0xDF, 0xA3 })) return ("video/webm", ".webm");
        return null;
    }

    public static bool HasMacroPayload(Stream stream)
    {
        if (!stream.CanSeek) return false;
        try
        {
            stream.Position = 0;
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, true);
            return archive.Entries.Any(x => x.FullName.EndsWith("vbaProject.bin", StringComparison.OrdinalIgnoreCase));
        }
        catch (InvalidDataException) { return false; }
        finally { stream.Position = 0; }
    }
}
public sealed class QuotaExceededException : Exception;
