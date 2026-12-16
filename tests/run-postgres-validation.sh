#!/usr/bin/env bash
set -euo pipefail

if ! command -v docker >/dev/null 2>&1; then
  echo "Docker is required; this environment does not provide it." >&2
  exit 2
fi

docker compose -f compose.yaml up -d postgres
trap 'docker compose -f compose.yaml down -v' EXIT

for i in $(seq 1 60); do
  if docker compose -f compose.yaml exec -T postgres pg_isready -U mabiz -d mabiz_media >/dev/null 2>&1; then
    break
  fi
  sleep 2
done

dotnet ef database update --project src/Media.Application --startup-project src/Media.Api

dotnet build src/Media.Api/Media.Api.csproj --nologo
dotnet build src/Media.Worker/Media.Worker.csproj --nologo
dotnet test tests/Media.UnitTests/Media.UnitTests.csproj --nologo
