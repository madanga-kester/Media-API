# Moderation

## Configuration

`Moderation:Mode` accepts `Off` (default), `Scan`, or `Hold`. `Off` does not invoke the scanner and completes the persisted `safety-scan` step with `{"skipped":"mode_off"}`. `Scan` records scanner results without holding assets. `Hold` changes assets to `PendingReview` when a configured category threshold is reached. `Moderation:OnProviderFailure` defaults to `Hold`; set it to `Allow` only when provider outages should not block publication. `Moderation:HoldNewUploads` defaults to `false`; when true, uploads start in `PendingReview` until a moderator approves them.

`Moderation:Provider` defaults to `Disabled` (no vendor call). Set it to `Http` to use the generic HTTP scanner. `Moderation:ScanMaxAttempts` defaults to 3 and is clamped to the range 1 through 5; it bounds provider retries per asset before the `OnProviderFailure` decision is applied.

`Moderation:VideoFrameIntervalSeconds` defaults to 10 and `Moderation:VideoMaxSampledFrames` defaults to 5. The sampler runs `ffmpeg` with `fps=1/<interval>,scale='min(720,iw)':-2` and stops after the configured frame count. Sampled frames are written to a temporary directory that is deleted after scanning; only per-category scores and frame labels in the step outputs are persisted.

`Moderation:BlockedRetentionDays` defaults to 30. The purge worker removes blocked assets at the retention boundary, subject to shared-object reference checks. The existing soft-delete retention setting continues to govern user-deleted assets.

Invalid values (unknown mode or failure policy, negative intervals, frame count outside 0 through 60, scan attempts outside 1 through 5, non-positive timeout, non-positive retention, thresholds outside 0 through 1) stop startup through the options validator.

## Scanner integration

The default scanner is disabled and reports provider unavailability when invoked, so the `OnProviderFailure` policy applies instead of silently treating the asset as clean. The generic HTTP scanner uses `Moderation:ProviderUrl`, optional `Moderation:ApiKey`, and `Moderation:RequestTimeoutSeconds`. It sends a multipart POST containing `file` (filename `media`) and `mediaType`, with the API key as a bearer token when configured. It expects JSON in this shape:

```json
{"scores":[{"category":"violence","score":0.91}]}
```

Scores are clamped to the range 0 through 1. A score at or above the corresponding `Moderation:Thresholds:<category>` value is risky. The scanner does not include vendor SDKs.

## Scan inputs and outputs

For each asset the safety scan evaluates the original bytes, every generated poster (`poster-1`, `poster-2`, and so on), and, for videos, the sampled frames (`frame-1` and so on). Each evaluated source produces one row per category in `MediaModerationScores`, unique on asset, source, and category. The asset stores the latest verdict in `ModerationScanVerdict` (`clean`, `risky`, `failed`, or `null`) and the scan time in `ModerationScannedAt`.

Scores are exposed only on `GET /api/v1/media/{id}/moderation`, which requires the `moderate` scope and is tenant-scoped. The response adds `scanVerdict`, `scannedAt`, and a `scores` array. List, lookup, and delivery routes do not expose scores.

## Persisted, resumable step

The safety scan runs after the virus scan as the `safety-scan` processing step. The worker claims the step row with a conditional `UPDATE`, so two workers cannot scan the same asset twice; the losing worker leaves the job untouched. Attempts, status, timestamps, and outputs (`verdict`, `frames`, `sources`, `skipped`) are persisted on the step row. A completed step with saved outputs is reused on retry. If the asset is already claimed or completed elsewhere, the job is finalized without repeating provider calls. When the step row does not exist yet (assets created before this round), the worker creates it.

The dedup transaction wraps processing and the safety scan, so a thrown scan failure rolls back the attempt counter as well. Retry budgets therefore use the job attempt count, and a provider failure either retries up to `Moderation:ScanMaxAttempts` or applies `Moderation:OnProviderFailure`.

## Exact hash blocklist

The worker computes SHA-256 before media processing and checks `BlockedHashes`. A match changes the asset to `Blocked`, records a `moderation_blocked` audit row, and skips media processing. Manual block actions can add the file hash to the list.

Exact hashes do not catch re-encoded files. Matching against industry perceptual-hash lists, including child sexual abuse material lists, requires a vendor or agency agreement and is not part of this round. `IKnownHashList` is the extension point for an authorized provider.

## Visibility and manual review

Pending-review and blocked media are hidden from delivery routes unless the token has `moderate`. They return the normal 404 response to other callers. Read/manage list and lookup responses expose non-approved records only when a moderation-state filter is supplied for the same tenant. The moderation API is tenant-scoped and requires `moderate` for queue, state/history, approve, block, and hold operations. Read and manage tokens cannot approve, block, or hold.

Each manual action records one moderation history row, one audit row, and one outbox event: `media-held` for hold and automatic holds, `media-blocked` for block and blocklist matches, and `media-approved` for approval.

## Metrics

`/metrics` reports `mabiz_moderation_assets{state="<ModerationState>"}` with asset counts per state and `mabiz_moderation_scans{verdict="<verdict>"}` with asset counts per latest scan verdict. The endpoint still requires the configured metrics key.

## Test coverage

Round 4a-1 tests cover threshold hold with no delivery route serving the file, below-threshold approval, provider failure with both `Hold` and `Allow`, video frame and poster scanning, blocklist blocking before processing, hold/approve/block with moderate scope and tenant isolation, read/manage approval rejection, score persistence and exposure only with `moderate`, `HoldNewUploads`, blocked retention purge with shared references, quota accounting for held and blocked assets, resume after a forced failure, two workers scanning once, and `Mode=Off` leaving existing behaviour unchanged.
