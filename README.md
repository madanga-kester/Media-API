# Mabiz Media Service

Mabiz Media is a .NET 10 media service for tenant-scoped uploads, malware scanning, metadata, image variants, video processing, HLS playback, quotas, and lifecycle workers.

## Local development

Use PostgreSQL, FFmpeg, ffprobe, and (when exercising S3 paths) a reachable MinIO server. Set configuration with environment variables. Do not use the development connection string or any test signing key in a production deployment.

```bash
export DOTNET_ROOT="$HOME/.dotnet"
export PATH="$DOTNET_ROOT:$DOTNET_ROOT/tools:$PATH"
export ConnectionStrings__MediaDb='Host=127.0.0.1;Port=5432;Database=mabiz_media;Username=mabiz;Password=replace-me'
export Media__Auth__UploadTokenSigningKey='replace-with-32-or-more-random-characters'
export Media__Auth__Issuer='your-issuer'
export Media__Auth__Audience='your-audience'
dotnet restore Mabiz.Media.sln
dotnet build Mabiz.Media.sln --nologo
dotnet test Mabiz.Media.sln --nologo
```

For local migration use `scripts/migrate.sh` with `DATABASE_URL` set to a PostgreSQL connection string. That script generates an EF idempotent SQL script and applies it. Use a backed-up database and review migration changes before Production.

## MinIO integration tests

The 12 real-MinIO integration tests use `MinioFactAttribute`. Without `MINIO_TEST_ENDPOINT`, each is reported as skipped with a reason. To run them, start a real MinIO server and set its endpoint and credentials:

```bash
export MINIO_TEST_ENDPOINT=http://127.0.0.1:9000
export MINIO_TEST_ACCESS_KEY=your-test-access-key
export MINIO_TEST_SECRET_KEY=your-test-secret-key
dotnet test Mabiz.Media.sln --nologo
```

A configured but unreachable endpoint causes test failures rather than skips. Keep test storage isolated; tests create and clean up objects.

## Round 3g validation

Without MinIO, 11 unit tests and 92 integration tests passed; 12 MinIO integration tests skipped and none failed. Three consecutive MinIO-enabled full runs each passed 11 unit tests and 104 integration tests, with no skips or failures. Three real API/Worker S3 smoke runs completed resumable upload, processing, and variant retrieval. The prior-round variant HTTP 500 was not reproduced and its exact cause remains unconfirmed. See [VALIDATION_RESULTS.md](VALIDATION_RESULTS.md) for output and capacity values.

## Production deployment

`compose.yaml` defines PostgreSQL, ClamAV, pinned MinIO, API, and worker services. Provide every required value through a protected `.env` file or secret store. The API and worker images build from multi-stage Dockerfiles, run as a non-root user, include FFmpeg/ffprobe, default to Production, and contain no configured secrets. Run `scripts/migrate.sh` before exposing the API. Run `scripts/smoke-test.sh` after deployment to check ready state, resumable upload, processing completion, and variant retrieval.

The pinned MinIO reference is `minio/minio:RELEASE.2025-09-07T16-13-09Z`. The release pin avoids a moving `latest` tag. MinIO community edition is source-first and no longer publishes the former downloadable binaries. Docker and the Docker Compose CLI are not installed in this sandbox. Compose YAML parsing and schema checks ran, and equivalent API/Worker `dotnet publish` steps ran; Docker builds and Compose execution did not. Hadolint was unavailable from the apt package source, so it was not run.

See [docs/INTEGRATION.md](docs/INTEGRATION.md) for routes, token format, and test configuration. See [docs/OPERATIONS.md](docs/OPERATIONS.md) for configuration, monitoring, capacity measurements, connection budgets, backup/restore, and rollback procedure. Round 3g execution evidence and unresolved checks are in [VALIDATION_RESULTS.md](VALIDATION_RESULTS.md), [OPEN_QUESTIONS.md](OPEN_QUESTIONS.md), and `validation/round3g/`.
