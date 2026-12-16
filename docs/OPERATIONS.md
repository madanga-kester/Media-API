

## Delivery, signing, and retry configuration

Set `Delivery:PublicBaseUrl` to the externally reachable HTTPS origin used for media delivery, without a trailing slash. Keep it empty when the API must return relative or internal delivery locations. Set `Delivery:SigningSecret` from a secret manager and rotate by placing the previous value in `Delivery:PreviousSigningSecret`; deploy the new current secret, wait for the maximum signed-link lifetime plus clock skew, then remove the previous secret. Never commit either secret. `Delivery:AllowedReferers` is optional browser protection and is not a replacement for bearer authorization.

Use private object storage in production. Media.Api should issue short-lived signed delivery URLs or proxy content according to the configured delivery policy; the bucket itself should not be made public merely to support browser playback. Verify that the configured public base URL, reverse-proxy path, HTTPS scheme, and worker-generated variant URLs agree before rollout.

Mutation callers may send `Idempotency-Key`. The default PostgreSQL-backed retention is `Idempotency:RetentionMinutes=60`. Same-body retries replay successful responses; a changed body with the same key returns 409 and a concurrent in-progress request returns 409. Apply the `Round15PersistentIdempotency` migration before enabling this in a new environment. The unique database key makes the guarantee cluster-wide for Media.Api instances sharing the same database.
