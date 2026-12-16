#!/usr/bin/env bash
set -euo pipefail

if [[ $# -ne 1 ]]; then
  echo "Usage: $0 BACKUP_FILE" >&2
  exit 2
fi
out="$1"
if [[ -e "$out" ]]; then
  echo "Refusing to overwrite existing path: $out" >&2
  exit 2
fi
for name in POSTGRES_DB POSTGRES_USER; do
  if [[ -z "${!name:-}" ]]; then
    echo "$name must be exported to match the Compose stack." >&2
    exit 2
  fi
done
command -v docker >/dev/null || { echo "docker is required." >&2; exit 2; }
command -v mktemp >/dev/null || { echo "mktemp is required." >&2; exit 2; }

parent="$(dirname -- "$out")"
mkdir -p -- "$parent"
tmp="$(mktemp "${out}.tmp.XXXXXX")"
cleanup() { rm -f -- "$tmp"; }
trap cleanup EXIT HUP INT TERM

docker compose exec -T postgres sh -ec 'pg_dump --format=custom --no-owner --no-acl --username="$POSTGRES_USER" --dbname="$POSTGRES_DB"' >"$tmp"
if [[ ! -s "$tmp" ]]; then
  echo "pg_dump returned an empty backup." >&2
  exit 1
fi
chmod 600 "$tmp"
# Link creation is atomic and fails if another process created the target.
ln -- "$tmp" "$out"
rm -f -- "$tmp"
trap - EXIT HUP INT TERM
echo "Backup written: $out"
