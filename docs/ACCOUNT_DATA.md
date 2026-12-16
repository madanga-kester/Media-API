# Account data

Account data supports scoped asynchronous erase and export jobs. Erase requires the `erase` scope and confirmation `tenant:<tenant-id>` or `uploader:<uploader-id>`. Export requires `export` or `manage`; blocked and pending-review media are excluded from ZIP contents and recorded in `manifest.json`.

Erase has a configurable grace period (`Erase:DefaultGraceDays`, maximum 90 days), supports cancellation during grace, removes database records and unreferenced storage objects, adjusts quota, and writes identifier/count-only audit data. Export limits and retention are configurable under `Export`.

## Round 4d
Erase jobs lease rows with `FOR UPDATE SKIP LOCKED`, retain failed storage keys for retry, include previously soft-deleted tenant assets, and track the erase job on assets it soft-deletes so cancellation restores only its own changes. Export claims use the same lease pattern.
