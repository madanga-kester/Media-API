# Collections

Collections are tenant-scoped albums or folders. Creation, updates, deletion, item mutation, and ordering require `manage`; listing and detail require `read` or `manage`. Items detach when a collection is deleted and are never deleted as media. Add media with `POST /api/v1/media/collections/{id}/items` using at most 200 IDs per call; only ready, approved media in the same tenant are accepted. `GET /api/v1/media` accepts the additive `collectionId` filter. `Collections:MaxDepth` defaults to 5 and `Collections:MaxItems` defaults to 1000.

Round 10 tests cover root and nested creation, batch limits, same-tenant ready-approved item checks, incomplete reorder rejection, rename, item removal, collection filtering, collection deletion, tenant isolation, and read/manage scope enforcement. The focused class completed with 6 passed, 0 failed, and 0 skipped. The full integration suite completed three consecutive times with 161 passed, 0 failed, 12 skipped, and 173 total per run.
