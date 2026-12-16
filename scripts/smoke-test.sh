#!/usr/bin/env bash
set -euo pipefail

base_url="${SMOKE_BASE_URL:-http://127.0.0.1:8080}"
key="${MEDIA_AUTH_UPLOAD_TOKEN_SIGNING_KEY:-}"
issuer="${MEDIA_AUTH_ISSUER:-}"
audience="${MEDIA_AUTH_AUDIENCE:-}"
manage_stack="${SMOKE_MANAGE_STACK:-1}"
workdir="$(mktemp -d)"
export STORAGE_PROVIDER="${STORAGE_PROVIDER:-s3}"
export MEDIA_BUCKET="${MEDIA_BUCKET:-mabiz-media}"
export STORAGE_ENDPOINT="${STORAGE_ENDPOINT:-minio:9000}"
export STORAGE_USE_SSL="${STORAGE_USE_SSL:-false}"
cleanup() {
  rm -rf "$workdir"
  if [[ "$manage_stack" == 1 ]]; then docker compose down; fi
}
trap cleanup EXIT

if [[ ${#key} -lt 32 || -z "$issuer" || -z "$audience" ]]; then
  echo "Set MEDIA_AUTH_UPLOAD_TOKEN_SIGNING_KEY (32+ chars), MEDIA_AUTH_ISSUER, and MEDIA_AUTH_AUDIENCE." >&2
  exit 2
fi
for cmd in curl python3 base64; do command -v "$cmd" >/dev/null || { echo "$cmd is required." >&2; exit 2; }; done
if [[ "$manage_stack" == 1 ]]; then
  command -v docker >/dev/null || { echo "docker is required when SMOKE_MANAGE_STACK=1." >&2; exit 2; }
  if [[ "$STORAGE_PROVIDER" != s3 ]]; then echo "The Compose smoke path requires STORAGE_PROVIDER=s3." >&2; exit 2; fi
  docker compose up -d --build
  for setting in Storage__Provider Storage__Bucket Storage__Endpoint Storage__UseSsl Storage__AccessKey Storage__SecretKey; do
    api_value="$(docker compose exec -T api printenv "$setting")"
    worker_value="$(docker compose exec -T worker printenv "$setting")"
    if [[ "$api_value" != "$worker_value" ]]; then
      echo "API/Worker storage setting mismatch: $setting" >&2
      exit 1
    fi
  done
  echo "API/Worker storage settings match (values redacted)."
fi

ready=0
for _ in $(seq 1 120); do
  if curl --fail --silent "$base_url/health/ready" >/dev/null; then ready=1; break; fi
  sleep 1
done
if [[ "$ready" != 1 ]]; then echo "API did not become ready at $base_url/health/ready within 120 seconds." >&2; exit 1; fi
curl --fail --silent --show-error "$base_url/health/live" >/dev/null

token="$(MEDIA_AUTH_UPLOAD_TOKEN_SIGNING_KEY="$key" MEDIA_AUTH_ISSUER="$issuer" MEDIA_AUTH_AUDIENCE="$audience" python3 - <<'PY'
import base64, hashlib, hmac, json, os, time, uuid

def enc(value):
    return base64.urlsafe_b64encode(value).rstrip(b"=").decode("ascii")

now = int(time.time())
header = {"alg": "HS256", "typ": "JWT"}
payload = {
    "iss": os.environ["MEDIA_AUTH_ISSUER"], "aud": os.environ["MEDIA_AUTH_AUDIENCE"],
    "sub": "round3f-smoke", "biz": "round3f-smoke", "maxBytes": "1024",
    "jti": uuid.uuid4().hex, "iat": now, "nbf": now, "exp": now + 300,
    "scope": ["upload", "read"], "types": ["image/png"]
}
message = enc(json.dumps(header, separators=(",", ":")).encode()) + "." + enc(json.dumps(payload, separators=(",", ":")).encode())
signature = hmac.new(os.environ["MEDIA_AUTH_UPLOAD_TOKEN_SIGNING_KEY"].encode(), message.encode(), hashlib.sha256).digest()
print(message + "." + enc(signature))
PY
)"

# Create a valid 2x2 RGBA PNG using only Python's standard library.
python3 - "$workdir/smoke.png" <<'PY'
import struct, sys, zlib

def chunk(kind, data):
    return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data) & 0xffffffff)

image = b"\x89PNG\r\n\x1a\n"
image += chunk(b"IHDR", struct.pack(">IIBBBBB", 2, 2, 8, 6, 0, 0, 0))
row = b"\x00" + bytes((255, 0, 0, 255, 0, 255, 0, 255))
image += chunk(b"IDAT", zlib.compress(row + row))
image += chunk(b"IEND", b"")
open(sys.argv[1], "wb").write(image)
PY
length="$(wc -c < "$workdir/smoke.png" | tr -d ' ')"

upload="$(curl --fail --silent --show-error -X POST "$base_url/api/v1/media/uploads" \
  -H "Authorization: Bearer $token" -H 'Content-Type: application/json' \
  -d "{\"fileName\":\"round3f-smoke.png\",\"length\":$length,\"contentType\":\"image/png\"}")"
upload_id="$(python3 -c 'import json,sys; print(json.load(sys.stdin)["id"])' <<<"$upload")"

curl --fail --silent --show-error -X PATCH "$base_url/api/v1/media/uploads/$upload_id" \
  -H "Authorization: Bearer $token" -H 'Upload-Offset: 0' \
  -H 'Content-Type: application/offset+octet-stream' --data-binary "@$workdir/smoke.png" >/dev/null
complete="$(curl --fail --silent --show-error -X POST "$base_url/api/v1/media/uploads/$upload_id/complete" -H "Authorization: Bearer $token")"
media_id="$(python3 -c 'import json,sys; print(json.load(sys.stdin)["id"])' <<<"$complete")"

status=""
for _ in $(seq 1 60); do
  status_json="$(curl --fail --silent --show-error "$base_url/api/v1/media/$media_id/status" -H "Authorization: Bearer $token")"
  status="$(python3 -c 'import json,sys; print(json.load(sys.stdin)["status"])' <<<"$status_json")"
  if [[ "$status" == "Completed" || "$status" == "2" ]]; then break; fi
  if [[ "$status" == "Failed" || "$status" == "3" ]]; then echo "Smoke upload processing failed." >&2; exit 1; fi
  sleep 2
done
if [[ "$status" != "Completed" && "$status" != "2" ]]; then echo "Smoke upload did not reach Completed within 120 seconds." >&2; exit 1; fi

variants="$(curl --fail --silent --show-error "$base_url/api/v1/media/$media_id/variants" -H "Authorization: Bearer $token")"
variant_url="$(python3 -c 'import json,sys; items=json.load(sys.stdin); print(items[0]["url"] if items else "")' <<<"$variants")"
if [[ -z "$variant_url" ]]; then echo "No processed variant was returned." >&2; exit 1; fi
if [[ "$variant_url" == http* ]]; then fetch_url="$variant_url"; else fetch_url="$base_url$variant_url"; fi
curl --fail --silent --show-error "$fetch_url" -H "Authorization: Bearer $token" -o "$workdir/fetched-variant"
test -s "$workdir/fetched-variant"

echo "Smoke test completed: upload_id=$upload_id media_id=$media_id status=$status variant_bytes=$(wc -c < "$workdir/fetched-variant" | tr -d ' ')."
