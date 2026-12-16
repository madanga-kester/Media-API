# Restrictions

Media may define `blockedCountries` and `minViewerAge`. Round 10 audited `GET /api/v1/media/{id}/variants/{name}`, `GET /api/v1/media/{id}/download-link`, `GET /api/v1/media/download/{id}/{name}`, `GET /api/v1/media/{id}/hls/master.m3u8`, `GET /api/v1/media/{id}/hls/{rendition}/{segment}`, `GET /api/v1/media/{id}/posters/{name}`, `GET /api/v1/media/{id}/playback`, `GET /api/v1/media/{id}/share`, and `GET /api/v1/media/{id}`.

The shared delivery predicate checks blocked country and minimum age. Missing country and age claims deny by default. `Restrictions:OnMissingClaims=Allow` permits missing claims when explicitly configured. A country header is used only when `Restrictions:PublicCountryHeader` names a configured trusted header, and it is considered only for public assets. Manage scope bypasses both restrictions. Restriction fields can be changed only through the manage-scoped metadata route, and invalid values are rejected.

Restricted assets remain visible to their owning business in list and DTO responses with `blockedCountries` and `minViewerAge`. Delivery routes return 404 and do not open storage bytes. The cover mutation selects an existing poster or media object and does not serve bytes; poster delivery is covered by the predicate.

Round 10 focused results were 6 passed, 0 failed, and 0 skipped. Each of the three full integration runs had 161 passed, 0 failed, 12 skipped, and 173 total. The 12 skips are MinIO-gated tests because no MinIO runtime or endpoint was available.
