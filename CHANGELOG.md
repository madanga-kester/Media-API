# Changelog

## Breaking changes (old behaviour -> new behaviour)

### Authentication and errors
- Missing, invalid or expired token: 403 with an empty body -> 401 `unauthenticated`.
- Token without the needed scope: 403 with an empty body -> 403 `insufficient_scope` with `requiredScopes` (any one of the listed scopes).
- Another owner's upload session, another tenant's media, a missing file: 403 with an empty body -> 404 `not_found`. This covers signed-url, bulk-delete, reorder, `GET /uploads/{id}` and every route that checks access to one file.
- Every error response now has the body `{"error","message","correlationId"}`. Before, many errors were empty or only had `error`. Framework errors (unknown route, bad method, binding failure) use the same shape.
- 400 bodies of `uploads/{id}/complete`, `presigned/complete` and business upload: the raw exception text -> fixed codes: content_type_not_allowed, unsupported_media_content, image_payload_rejected, upload_rejected_by_scan, upload_not_ready, upload_expired, upload_length_exceeded, upload_size_mismatch, presigned_object_missing, upload_storage_inconsistent, invalid_part_list, upload_failed.
- 413 quota, 503 signing, 409 duplicate attachment and signed-download 401: empty bodies -> `quota_exceeded`, `signing_unavailable`, `attachment_exists`, `link_expired` or `invalid_signature`.

### Status values
- `status` in the upload create, chunk and status responses: number (0 to 7) -> name (Pending, Uploading, Uploaded, Processing, Completed, Failed, Cancelled, Expired).
- `status` in erase and export responses: number (0 to 4) -> name (Pending, Running, Completed, Failed, Cancelled).
- Erase and export job field `error` (raw exception text) -> `errorCode` (fixed codes: erase_failed, erase_storage_delete_failed, export_failed, export_limits_exceeded, export_attempts_exceeded, storage_delete_failed while retrying).
- Export `manifest.json`: `moderationState` as a number -> a name, and `manifestVersion: 2` added.
- Responses replayed from an Idempotency-Key stored before the upgrade still contain the old numbers for up to `Idempotency:RetentionMinutes` (60 by default).

### Public delivery
- Public media variants without Referer or Origin: 404 -> served.
- With `Delivery:AllowedReferers` set, requests with neither header: 403 -> allowed. Set `Delivery:AllowMissingReferer=false` to keep the old rule.
- Public `Cache-Control`: `public, max-age=31536000, immutable` -> `public, max-age=86400` (`Delivery:PublicMaxAgeSeconds`). `Vary: Referer, Origin` is added when an allow-list is set.
- `publicUrls` in the media response: links to the signed download route without a signature (never worked) -> permanent addresses under `/variants/{name}`, `/hls/...` and `/posters/default`.
- Audio files: `Content-Disposition: attachment` -> `inline`.

### Configuration and startup
- Production now refuses to start unless `Media__Auth__TenantIdPattern=mabiz-strict`. Unknown values fail startup in every environment.
- In strict mode the tenant claim must be `biz_` or `usr_` plus 32 lowercase hex characters, and `sub` must be `usr_` plus 32 hex or one of `Media:Auth:ServiceSubjects` (default `service`). Run `scripts/check-tenant-ids.ps1` on existing data first.
- New migration `20261220120000_AccountJobAttempts` (adds `Attempts` to `EraseJobs` and `ExportJobs`). Apply it before starting this version.

### Behaviour fixes
- `/metrics`: rows were joined without line breaks -> one row per line.
- An erase job with failed storage deletes was retried immediately, forever -> retried after `Erase:RetryDelayMinutes`, and Failed after `Erase:MaxAttempts`.
- An export job left Running by a stopped worker was never picked up -> reclaimed after `Export:LeaseMinutes`, and Failed after `Export:MaxAttempts`.
- Reference issuer `docs/MabizMediaUploadTokenIssuer.cs`: types `["*/*"]` (never accepted) -> the explicit list of 16 types.

## Added
- `GET /api/v1/media/{id}/hls-link` and signed HLS addresses `/api/v1/media/{id}/hls/s/{token}/...` for private video.
- HEAD on variants, download, posters and HLS routes.
- CORS exposes Retry-After, ETag, Content-Range, Accept-Ranges, Location, X-Correlation-Id and Upload-Offset.
- Webhook events `erase-completed`, `erase-failed`, `export-ready`, `export-failed`.
- Cloudflare cache purge after block, hold, takedown, delete and expiry (`Cdn:Purge:*`).
- S3 reads use ranged requests instead of copying the whole object to a temporary file.