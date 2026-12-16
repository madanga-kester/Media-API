#!/usr/bin/env bash
set -euo pipefail

: "${DATABASE_URL:?Set DATABASE_URL to a PostgreSQL libpq connection URI or keyword string}"
command -v dotnet >/dev/null || { echo "dotnet SDK is required on the migration host." >&2; exit 2; }
command -v psql >/dev/null || { echo "psql is required on the migration host." >&2; exit 2; }
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
tmp="$(mktemp)"
trap 'rm -f "$tmp"' EXIT
cd "$root"
dotnet ef migrations script --idempotent --project src/Media.Application --startup-project src/Media.Api --output "$tmp"
psql "$DATABASE_URL" -v ON_ERROR_STOP=1 -f "$tmp"
