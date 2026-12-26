# Production configuration

Use `__` instead of `:` in environment variables, for example `Storage__AccessKey`. The worker needs the same database, auth, delivery, metrics and storage values as the API.

| Name | Required or optional | Default | What breaks if it is wrong |
|---|---|---|---|
| ConnectionStrings:MediaDb | Required | none | API and worker refuse to start in Production, or cannot reach data |
| ASPNETCORE_ENVIRONMENT | Optional | Production | Development skips the secret checks and exposes Swagger |
| ASPNETCORE_URLS | Optional | http://+:8080 in the image | Health checks and clients cannot reach the API |
| DOTNET_ENVIRONMENT | Optional | Production in the worker image | Wrong appsettings file is loaded by the worker |
| Media:Auth:UploadTokenSigningKey | Required (32+ chars) | none | Startup fails; a wrong value rejects every token |
| Media:Auth:PreviousUploadTokenSigningKey | Optional | empty | Tokens signed with the old key fail during rotation |
| Media:Auth:Issuer | Required | none | Startup fails; a wrong value rejects every token |
| Media:Auth:Audience | Required | none | Startup fails; a wrong value rejects every token |
| Media:Auth:TenantIdPattern | Required in Production | permissive-ascii | Production refuses to start unless it is mabiz-strict; unknown values fail startup everywhere; mabiz-strict needs biz_ or usr_ plus 32 lowercase hex in the tenant claim |
| Media:Auth:ServiceSubjects | Optional | service | In mabiz-strict any other sub that is not usr_ plus 32 lowercase hex is rejected (comma separated list) |
| Media:Auth:MaxSessionsPerToken | Optional | 1 | Too low rejects further uploads; too high allows token reuse |
| Media:Auth:ClockSkewSeconds | Optional | 30 | Too low rejects valid tokens; too high extends expired ones |
| Storage:Provider | Optional | local (s3 in Production appsettings) | API and worker cannot see the same files if local or different |
| Storage:RootPath | Optional (local) | ./data | Files are lost or not shared between containers |
| Storage:Bucket | Required for s3 | mabiz-media | Uploads and delivery fail |
| Storage:Endpoint | Required for s3 | localhost:9000 | Uploads, delivery and readiness fail |
| Storage:AccessKey | Required for s3 (16+ chars in Production) | none | Startup fails; a wrong value fails every storage call |
| Storage:SecretKey | Required for s3 (20+ chars in Production) | none | Startup fails; a wrong value fails every storage call |
| Storage:UseSsl | Optional | false (true in Production appsettings) | Connection to storage fails, or traffic is unencrypted |
| Storage:MultipartThresholdBytes | Optional | 16777216 | Large files use single PUT, or small files use multipart |
| Storage:MultipartPartSizeBytes | Optional | 5242880 | Very large values force large client chunks |
| Storage:MultipartUrlExpiryMinutes | Optional | 15 | Slow uploads fail with expired URLs |
| Storage:IncompleteMultipartMaxAgeSeconds | Optional | 86400 | Active uploads aborted, or abandoned parts kept |
| Delivery:SigningSecret | Required (32+ chars) | none | Startup fails; signed links are rejected |
| Delivery:PreviousSigningSecret | Optional | empty | Links issued before rotation stop working |
| Delivery:PublicBaseUrl | Optional | empty (relative links) | Signed and public links point to the wrong host |
| Delivery:AllowedReferers | Optional | empty (off) | Real browsers receive 403 on media |
| Delivery:DownloadLinkMinutes | Optional | 15 (1-1440) | Links expire too soon or live too long |
| Metrics:AccessKey | Required (32+ chars) | none | Startup fails; scrapes with the wrong key get 404 |
| Cors:AllowedOrigins | Optional | empty | Browser calls are blocked, or too many origins allowed |
| ClamAV:Enabled | Required in practice | false (true in Production appsettings) | When false every upload is rejected |
| ClamAV:Required | Optional | false (true in Production appsettings) | Scanner outage handling differs from what you expect |
| ClamAV:Host | Optional | localhost | Uploads and readiness fail |
| ClamAV:Port | Optional | 3310 | Uploads and readiness fail |
| ClamAV:TimeoutSeconds | Optional | 30 | Large files fail scanning |
| Database:MaximumPoolSize | Optional | 40 | Pool exhaustion, or too many Postgres connections |
| Database:ConnectionTimeoutSeconds | Optional | 15 | Requests fail early or hang |
| Database:DbContextPoolSize | Optional | 64 | Extra allocation under load |
| MediaReadCache:CountTtlSeconds | Optional | 15 | Stale counts or more database load |
| Upload:MaxBytes | Optional | 524288000 | Valid uploads rejected, or oversized ones accepted |
| Upload:SessionHours | Optional | 24 | Slow uploads expire, or quota stays reserved |
| RateLimiting:Store | Optional | Local | With several API instances, Local multiplies the limits |
| RateLimiting:UploadSessionsPerMinute | Optional | 60 | 429 for real users, or no protection |
| RateLimiting:PatchPerMinute | Optional | 240 | Resumable uploads receive 429 |
| RateLimiting:ErasePerMinute | Optional | 2 | Erase calls receive 429 |
| RateLimiting:ExportPerMinute | Optional | 2 | Export calls receive 429 |
| Idempotency:RetentionMinutes | Optional | 60 (1-1440) | Late retries run the operation again |
| Processing:FfmpegPath / Processing:FfprobePath | Optional | ffmpeg / ffprobe | Processing and readiness fail |
| Processing:Video:FfmpegPath / FfprobePath | Optional | ffmpeg / ffprobe | Video validation fails |
| Processing:MaxConcurrentJobs | Optional | 2 | Out of memory when high, queue backlog when low |
| Processing:MaxConcurrentFfmpegProcesses | Optional | 2 | Out of memory when high |
| Processing:TimeoutSeconds | Optional | 600 | Long media fails, or hung jobs hold a slot |
| Processing:MaxImageWidth / MaxImageHeight / MaxImagePixels | Optional | 12000 / 12000 / 60000000 | Valid images rejected, or memory spikes |
| Processing:Variants | Required (at least one, unique names) | set in appsettings.json | Startup validation fails |
| Processing:VideoPresets | Optional | mp4 preset in appsettings.json | No playable mp4 output |
| Processing:HlsRenditions | Optional | 360p, 720p, 1080p in appsettings.json | Streaming renditions missing |
| Processing:CropPresets | Optional | square, portrait, story, landscape | Crop variants missing |
| Processing:Video:MaxDurationSeconds / MaxWidth / MaxHeight / MaxFileSize | Optional | 90 / 1920 / 1080 / 524288000 | Valid video rejected, or heavy jobs accepted |
| Processing:Video:AllowedAspectRatios | Optional | 16:9, 9:16, 1:1 in appsettings.json | Valid video rejected |
| Processing:Video:PortraitPreferred | Optional | true | Different orientation handling |
| Processing:Video:StepTimeoutSeconds | Optional | 600 | Video steps fail or hang |
| Processing:Video:TargetFps / TargetLufs / CoverCandidates / HlsSegmentSeconds / SeekThumbSeconds | Optional | 30 / -14 / 12 / 2 / 5 | Output quality, segment size or preview spacing differs |
| Processing:Audio:MaxDurationSeconds / Bitrate / LoudnessLufs / WaveformPoints | Optional | 300 / 96k / -16 / 100 | Audio rejected or encoded wrongly |
| Media:Documents:AllowOffice | Optional | false | Office files rejected, or accepted unintentionally |
| Media:Documents:InlinePdf | Optional | false | PDFs open inline instead of downloading, or the reverse |
| Media:Documents:MaxBytes | Optional | 100000000 | Documents rejected or too large |
| Media:Attachments:EntityTypes / Roles | Optional | empty (any) | Attach calls rejected |
| Media:Expiry:MaxDays / PollSeconds | Optional | 30 / 30 | Media expires too early or late |
| Media:PendingUploads:Hours / MaxHours | Optional | 0 (off) / 720 | Unconfirmed uploads are deleted unexpectedly |
| StoreQuota:DefaultMaxBytes / DefaultMaxFiles | Optional | 5000000000 / 5000 | New tenants get the wrong quota |
| Quota:TopUploaders / WarningPercents | Optional | 10 / 80 and 100 | Usage report or quota warnings differ |
| Moderation:Mode | Optional | Off (Off, Scan, Hold) | Invalid value fails startup; Off publishes unscanned |
| Moderation:Provider | Optional | Disabled (Http) | No scanning happens |
| Moderation:ProviderUrl / ApiKey | Required when Provider is Http | none | Scans fail and follow OnProviderFailure |
| Moderation:OnProviderFailure | Optional | Hold (Hold, Allow) | Allow publishes unscanned content during an outage |
| Moderation:Thresholds:<category> | Optional | none (0-1) | Risky content passes or safe content is held |
| Moderation:HoldNewUploads | Optional | false | All uploads wait for review |
| Moderation:RequestTimeoutSeconds | Optional | 20 | Scans time out |
| Moderation:BlockedRetentionDays | Optional | 30 | Blocked files purged too soon or kept too long |
| Moderation:VideoFrameIntervalSeconds / VideoMaxSampledFrames / ScanMaxAttempts | Optional | 10 / 5 / 3 | Startup fails outside range, or weak scanning |
| Watermark:Mode | Optional | Off | Watermarks missing, or originals hidden under DownloadsOnly |
| Watermark:ImageMediaId / ImagePath | Required when watermarking with an image | none | Watermark step fails |
| Watermark:Position / Scale / Opacity / Margin | Optional | bottom-right / 0.2 / 0.7 / 16 | Watermark looks wrong |
| DuplicateDetection:Mode / HoldDistance | Optional | Off / 8 | False duplicates held, or duplicates missed |
| Collections:MaxDepth / MaxItems | Optional | 5 / 1000 | Collection requests rejected |
| Restrictions:OnMissingClaims | Optional | Deny | Allow exposes restricted media to viewers without claims |
| Restrictions:PublicCountryHeader | Optional | empty | Country blocks fail; only set a header your proxy overwrites |
| Edits:PreviewEnabled | Optional | false | Preview requests rejected |
| Edits:MaxOverlays / MaxAudioTracks / MaxDurationSeconds | Optional | 20 / 4 / 90 | Edits rejected or too heavy |
| Edits:TimeoutSeconds / MaxQueuedPerTenant / RateLimitPerMinute | Optional | 600 / 5 / 10 | Edits fail, or 429 |
| Edits:PreviewRetentionHours / DuckMusicUnderVoiceover | Optional | 24 / true | Previews kept wrongly, or audio mix differs |
| Erase:DefaultGraceDays / MaxGraceDays / PollSeconds | Optional | 0 / 90 / 5 | With 0 grace days an erase cannot be undone |
| Export:MaxBytes / MaxFiles | Optional | 5000000000 / 100000 | Exports fail |
| Export:LinkTtlMinutes / RetentionDays / PollSeconds | Optional | 60 / 7 / 5 | Export links or files expire wrongly |
| PlaybackAnalytics:RetentionDays / MaxBatch / MaxPayloadBytes | Optional | 400 / 50 / 65536 | Data lost early, or events rejected |
| Lifecycle:WebhookUrl | Optional | empty | Your system misses media events |
| Lifecycle:WebhookSecret | Required when WebhookUrl is set (32+ chars) | empty | Startup fails; receiver rejects signatures |
| Lifecycle:WebhookMaxAttempts / WebhookRetryBaseSeconds / OutboxPollIntervalSeconds | Optional | 8 / 2 / 10 | Events dead-letter early or arrive late |
| Lifecycle:DeletedRetentionDays | Optional | 30 | Deleted files purged before they can be restored |
| Lifecycle:OrphanCleanupDryRun / OrphanCleanupGraceHours | Optional | true / 24 | With dry run off and a short grace, live files can be deleted |
| Lifecycle:StuckProcessingTimeoutMinutes / StuckProcessingPollSeconds | Optional | 30 / 60 | Running jobs restarted, or stuck jobs linger |
| Logging:LogLevel:Default | Optional | Information | Missing logs or noise; keep Warning enabled for cleanup alerts |

| Delivery:AllowMissingReferer | Optional | true | With an allow-list set and this false, apps that send no Referer or Origin get 403 on public media |
| Delivery:PublicMaxAgeSeconds | Optional | 86400 | Too high delays takedowns at the CDN; 0 turns browser and CDN caching of public media off |
| Delivery:HlsLinkDefaultSeconds | Optional | 1800 | Private video links last too short or too long; expiry is rounded up to the next hour |
| Delivery:HlsLinkMaxSeconds | Optional | 21600 | Callers cannot ask for longer private video links |
| Erase:MaxAttempts | Optional | 5 | Erase jobs end as Failed with erase_storage_delete_failed after this many tries |
| Erase:RetryDelayMinutes | Optional | 5 | Wait before an erase job with failed storage deletes is retried |
| Export:MaxAttempts | Optional | 3 | Export jobs end as Failed with export_attempts_exceeded |
| Export:LeaseMinutes | Optional | 15 | A running export is reclaimed after this time; too low steals live jobs |
| Storage:ReadBlockBytes | Optional | 1048576 | Size of each ranged read from S3; grows to 8 MiB on sequential reads |
| Cdn:Purge:Provider | Optional | None | Cloudflare turns on purge after block, hold, takedown, delete and expiry |
| Cdn:Purge:Cloudflare:ZoneId | Required with Cloudflare | none | Startup fails in Production |
| Cdn:Purge:Cloudflare:ApiToken | Required with Cloudflare (20+ chars) | none | Startup fails; the token needs the Cache Purge permission |
| Cdn:Purge:Cloudflare:ApiBaseUrl | Optional | https://api.cloudflare.com/client/v4 | Purge calls go to the wrong host |
| Cdn:Purge:BatchSize | Optional | 30 | URLs per purge request; above your plan limit Cloudflare rejects the request |
| Cdn:Purge:MaxAttempts | Optional | 8 | After this many failures the purge is dead-lettered and cdn_purge_failed is logged |
| Cdn:Purge:RetryBaseSeconds | Optional | 2 | Retry delay base for failed purges |
| Cdn:Purge:PollSeconds | Optional | 5 | How often the worker looks for purge requests |
| Cdn:Purge:TimeoutSeconds | Optional | 15 | Purge calls to Cloudflare time out |

## Running the worker inside the API process

There is no setting for this. `Media.Api/Program.cs` passes `includeWorkers: false`, so workers only run in `Media.Worker`. Memory needed in-process has not been measured.

## Storage cleanup alert

Alert on the log message `storage_cleanup_failed` (Warning, event id 4100) from both API and worker. The API also exposes `mabiz_storage_cleanup_failures_total` on `/metrics`; the worker has no metrics endpoint, so use the log alert for it. Local temp file deletes are not covered.