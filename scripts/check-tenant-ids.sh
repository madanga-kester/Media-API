#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
: "${MEDIA_DB_CONNECTION:?Set MEDIA_DB_CONNECTION to a libpq connection string or URL}"
output=$(psql "$MEDIA_DB_CONNECTION" -v ON_ERROR_STOP=1 -f check-tenant-ids.sql 2>&1)
echo "$output" | sed -n 's/^.*NOTICE:  //p'
if echo "$output" | grep -q 'non-matching rows: 0$'; then
  echo "OK: every tenant id and owner id matches the strict format."
else
  echo "Some rows do not match the strict format. Fix or migrate them before enabling mabiz-strict."
  exit 1
fi