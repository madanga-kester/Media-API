#!/usr/bin/env bash
set -euo pipefail

if [[ $# -ne 1 || ! -f "$1" || ! -s "$1" ]]; then
  echo "Usage: $0 BACKUP_FILE" >&2
  exit 2
fi
if [[ -z "${POSTGRES_USER:-}" ]]; then
  echo "POSTGRES_USER must be exported to match the Compose stack." >&2
  exit 2
fi
command -v docker >/dev/null || { echo "docker is required." >&2; exit 2; }
command -v mktemp >/dev/null || { echo "mktemp is required." >&2; exit 2; }

archive="$(cd -- "$(dirname -- "$1")" && pwd)/$(basename -- "$1")"
restore_db="restore_test_$(date -u +%Y%m%d%H%M%S)_$$"
created=0
cleanup() {
  if [[ "$created" == 1 ]]; then
    docker compose exec -T postgres sh -ec 'dropdb --if-exists --username="$POSTGRES_USER" "$1"' sh "$restore_db" >/dev/null || {
      echo "Warning: could not drop temporary database $restore_db." >&2
    }
  fi
}
trap cleanup EXIT HUP INT TERM

docker compose exec -T postgres sh -ec 'createdb --template=template0 --username="$POSTGRES_USER" "$1"' sh "$restore_db"
created=1
docker compose exec -T postgres sh -ec 'pg_restore --exit-on-error --no-owner --no-acl --username="$POSTGRES_USER" --dbname="$1" -' sh "$restore_db" <"$archive"
# Confirm the restored database is queryable before removing it.
docker compose exec -T postgres sh -ec 'psql --set=ON_ERROR_STOP=1 --username="$POSTGRES_USER" --dbname="$1" --command="SELECT 1" >/dev/null' sh "$restore_db"
echo "Restore test passed in disposable database $restore_db."
