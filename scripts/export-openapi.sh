#!/usr/bin/env bash
set -euo pipefail
export PATH="${HOME}/.dotnet:${HOME}/.dotnet/tools:${PATH}"
export DOTNET_ROOT="${DOTNET_ROOT:-${HOME}/.dotnet}"
export ASPNETCORE_ENVIRONMENT=Development
export ConnectionStrings__MediaDb="${ConnectionStrings__MediaDb:-Host=127.0.0.1;Port=5432;Database=mabiz_media;Username=postgres;Password=postgres}"
dotnet run --project src/Media.Api --no-launch-profile --urls http://127.0.0.1:5087 >/tmp/mabiz-media-openapi.log 2>&1 & pid=$!
trap 'kill "$pid" 2>/dev/null || true' EXIT
for i in $(seq 1 30); do curl -fsS http://127.0.0.1:5087/swagger/v1/swagger.json -o docs/media-api.openapi.json && exit 0; sleep 1; done
cat /tmp/mabiz-media-openapi.log
exit 1
