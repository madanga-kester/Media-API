

## Status polling and processing events

After upload completion, callers can poll `GET /api/v1/media/{id}/status` using a token with `read`/`media:read`. Treat `pending`, `processing`, and `queued` as non-terminal states; only expose a media asset to end users after the status is completed and its moderation state is approved. A failed status is retryable according to the API's retry/reprocess policy, but callers should not create a second upload merely because processing is still running.

The webhook outbox is the preferred notification path. In addition to `media-ready`, `processing-failed`, moderation, deletion, expiry, quota, and edit events listed above, deployments should treat event delivery as at-least-once: persist `eventId`, acknowledge duplicates successfully, and reconcile missed events through status polling. A webhook says that state changed; the receiver should fetch the current status rather than assuming an event arrived in order. Configure the lifecycle webhook URL and signing secret through deployment secrets, and monitor pending and dead-letter outbox counts.
