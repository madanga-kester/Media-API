

## Final caller contract and business-media compatibility

The external Mabiz.Api caller sends an HS256 bearer token with `sub`, `jti`, `iat`, `exp`, `maxBytes`, `scope`, and one business/tenant claim. The business claim may be named `biz`, `tenant`, `businessId`, or `business_id`; the resulting tenant should normally be `b:{businessId}`. Issuer, audience, signature, lifetime, replay state, tenant, upload size, and content-type restrictions are all validated by Media.Api.

Scopes accepted by the compatibility layer are both the existing short names and the future names: `read`/`media:read`, `upload`/`media:upload`, `manage`/`media:manage`, `delete`/`media:delete`, `moderate`/`media:moderate`, `edit`/`media:edit`, `quota`/`media:quota`, `export`/`media:export`, and `erase`/`media:erase`. A future scope is normalized to its existing permission; the original scope remains available for audit and diagnostics. `media:delete` is therefore sufficient for delete-only callers, while `media:manage` remains the normal compatibility permission for attachment and profile/showcase mutations.

Additional business-media paths are:

| Method and path | Required scope | Purpose |
|---|---|---|
| `POST /api/v1/businesses/{businessId}/media` | `upload` or `media:upload` | Multipart upload using field `file`; the response describes the created media asset. |
| `PUT /api/v1/businesses/{businessId}/media/order` | `manage` or `media:manage` | Replace the business media ordering; send an ordered media-id list. |
| `PUT /api/v1/businesses/{businessId}/media/{mediaId}/primary` | `manage` or `media:manage` | Attach the asset to the business `primary` role and clear the previous business primary. |
| `DELETE /api/v1/businesses/{businessId}/media/primary` | `manage` or `media:manage` | Remove the business primary attachment without deleting the media asset. |
| `GET /api/v1/media/{mediaId}/content` | `read` or `media:read` | Deliver approved media content through the normal authorization and delivery policy. |
| `GET /api/v1/businesses/{businessId}/media-showcases` | `read` or `media:read` | List the business showcases with pagination. |

Product and service media use the existing generic attachment API. Create an attachment with `entityType=product` or `entityType=service`, the Mabiz product/service UUID as `entityId`, and a role such as `gallery` or `primary`. Use `sortOrder` for gallery order. A product or service primary is an attachment role, not a second copy of the file; replacing it should delete or supersede the old attachment while retaining the underlying media asset unless the caller explicitly deletes that asset.

## Mutation retries

Mutation routes accept an optional `Idempotency-Key` header (1–128 printable ASCII characters). For the same tenant, method, path, query, key, and request body, a successful 2xx response is persisted in PostgreSQL and replayed for 60 minutes by default; replay responses include `Idempotency-Replayed: true`. Reusing a key with different request content returns `409 idempotency_key_reused`, while a concurrent request using the same key returns `409 idempotency_request_in_progress`. Use a new key after changing the request. Expired records are cleaned up when idempotent mutations arrive, and the unique database key makes the guarantee shared across API instances using the same database.
