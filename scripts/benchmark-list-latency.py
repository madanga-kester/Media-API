#!/usr/bin/env python3
import argparse
import base64
import concurrent.futures
import hashlib
import hmac
import json
import os
import subprocess
import time
import urllib.error
import urllib.request
import uuid


def b64(data):
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode("ascii")


def make_token(tenant):
    now = int(time.time())
    header = b64(json.dumps({"alg": "HS256", "typ": "JWT"}, separators=(",", ":")).encode())
    claims = {
        "iss": os.environ["MEDIA_AUTH_ISSUER"],
        "aud": os.environ["MEDIA_AUTH_AUDIENCE"],
        "sub": "list-benchmark",
        "biz": tenant,
        "jti": uuid.uuid4().hex,
        "iat": now,
        "nbf": now,
        "exp": now + 600,
        "scope": ["read"],
        "types": ["image/png"],
        "maxBytes": "1024",
    }
    payload = b64(json.dumps(claims, separators=(",", ":")).encode())
    unsigned = header + "." + payload
    key = os.environ["MEDIA_AUTH_UPLOAD_TOKEN_SIGNING_KEY"].encode()
    return unsigned + "." + b64(hmac.new(key, unsigned.encode(), hashlib.sha256).digest())


def psql(sql):
    env = os.environ.copy()
    env.setdefault("PGHOST", "127.0.0.1")
    env.setdefault("PGUSER", "mabiz")
    env.setdefault("PGDATABASE", "mabiz_media")
    env.setdefault("PGPASSWORD", "mabiz")
    result = subprocess.run(["psql", "-X", "-v", "ON_ERROR_STOP=1", "-c", sql], env=env, text=True, capture_output=True)
    if result.returncode:
        raise RuntimeError(result.stderr.strip())
    return result.stdout.strip()


def request_once(url, token):
    req = urllib.request.Request(url, headers={"Authorization": "Bearer " + token, "Accept": "application/json"})
    start = time.perf_counter()
    try:
        with urllib.request.urlopen(req, timeout=120) as response:
            response.read()
            return (time.perf_counter() - start) * 1000, response.status
    except urllib.error.HTTPError as exc:
        exc.read()
        return (time.perf_counter() - start) * 1000, exc.code


def percentile_ms(values, quantile):
    ordered = sorted(values)
    index = max(0, min(len(ordered) - 1, int((len(ordered) - 1) * quantile + 0.999999)))
    return ordered[index]


def main():
    parser = argparse.ArgumentParser(description="Benchmark the tenant media list endpoint against a 100k-row fixture.")
    parser.add_argument("--base-url", default=os.getenv("BENCH_BASE_URL", "http://127.0.0.1:8080"))
    parser.add_argument("--concurrency", type=int, default=int(os.getenv("BENCH_CONCURRENCY", "200")))
    parser.add_argument("--requests", type=int, default=None, help="Requests to issue; defaults to concurrency.")
    parser.add_argument("--limit-ms", type=float, default=float(os.getenv("LIST_P95_LIMIT_MS", "500")))
    parser.add_argument("--mode", choices=["cold", "warm"], default="cold")
    parser.add_argument("--cache-ttl-seconds", type=float, default=float(os.getenv("MEDIA_COUNT_CACHE_TTL_SECONDS", "15")))
    parser.add_argument("--skip-seed", action="store_true", help="Use a tenant fixture already seeded by the caller.")
    parser.add_argument("--rows", type=int, default=100000)
    args = parser.parse_args()
    if args.concurrency < 1 or args.limit_ms <= 0 or args.rows < 1:
        parser.error("concurrency, rows, and p95 limit must be positive")
    count = args.requests or args.concurrency
    tenant = os.getenv("BENCH_TENANT", "round4a-list-" + uuid.uuid4().hex)
    token = make_token(tenant)
    url = args.base_url.rstrip("/") + "/api/v1/media?page=1&pageSize=100"
    seeded = not args.skip_seed
    if seeded:
        print(psql(f'''INSERT INTO "MediaAssets" ("Id", "OriginalFileName", "DetectedMimeType", "Extension", "FileSize", "MediaType", "StorageProvider", "OriginalStorageKey", "ProcessingStatus", "OwnerId", "TenantId", "CreatedAt", "UpdatedAt")
SELECT md5('{tenant}-' || g::text)::uuid, 'bench-' || g::text || '.png', 'image/png', '.png', 1, 0, 'local', 'benchmark/' || g::text, 2, 'list-benchmark', '{tenant}', now() - (g || ' seconds')::interval, now()
FROM generate_series(1, {args.rows}) AS g;'''))
    try:
        if args.mode == "warm":
            _, status = request_once(url, token)
            if status != 200:
                raise RuntimeError(f"warmup returned HTTP {status}")
        else:
            print(f"cold_cache_wait_seconds={args.cache_ttl_seconds + 1:.1f}", flush=True)
            time.sleep(args.cache_ttl_seconds + 1)
        print(f"mode={args.mode} concurrency={args.concurrency} requests={count} fixture_rows={args.rows if seeded else 'preseeded'}")
        with concurrent.futures.ThreadPoolExecutor(max_workers=args.concurrency) as pool:
            results = list(pool.map(lambda _: request_once(url, token), range(count)))
        latencies = [latency for latency, _ in results]
        statuses = {}
        for _, status in results:
            statuses[status] = statuses.get(status, 0) + 1
        p50 = percentile_ms(latencies, 0.50)
        p95 = percentile_ms(latencies, 0.95)
        p99 = percentile_ms(latencies, 0.99)
        print(f"statuses={statuses} p50_ms={p50:.2f} p95_ms={p95:.2f} p99_ms={p99:.2f} limit_ms={args.limit_ms:.2f}")
        if any(status != 200 for _, status in results):
            raise SystemExit(1)
        if args.concurrency == 200 and p95 > args.limit_ms:
            raise SystemExit(f"p95 {p95:.2f} ms exceeded limit {args.limit_ms:.2f} ms")
    finally:
        if seeded:
            psql(f'''DELETE FROM "MediaAssets" WHERE "TenantId" = '{tenant}';''')


if __name__ == "__main__":
    main()
