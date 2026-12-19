$ErrorActionPreference = 'Stop'
Set-Location (Resolve-Path (Join-Path $PSScriptRoot '..'))

function Assert-Success($step) {
    if ($LASTEXITCODE -ne 0) { throw "$step failed with exit code $LASTEXITCODE" }
}

function New-Secret($length) {
    $chars = '0123456789abcdefghijklmnopqrstuvwxyz'
    -join (1..$length | ForEach-Object { $chars[[System.Security.Cryptography.RandomNumberGenerator]::GetInt32($chars.Length)] })
}

function Get-EnvValue($name, $default) {
    $line = Get-Content .env | Where-Object { $_ -match "^$name=" } | Select-Object -First 1
    if ($line) { return ($line -split '=', 2)[1].Trim() }
    return $default
}

function Wait-Healthy($service, $timeoutSeconds) {
    $deadline = (Get-Date).AddSeconds($timeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        $id = docker compose ps -q $service
        if ($id) {
            $status = docker inspect --format '{{.State.Health.Status}}' $id
            if ($status -eq 'healthy') { return }
        }
        Start-Sleep -Seconds 5
    }
    throw "$service did not become healthy within $timeoutSeconds seconds"
}

docker version --format '{{.Server.Version}}' | Out-Null
Assert-Success 'Docker engine check (start Docker Desktop first)'

if (-not (Test-Path .env)) {
    @"
POSTGRES_DB=mabiz_media
POSTGRES_USER=mabiz
POSTGRES_PASSWORD=$(New-Secret 24)
MINIO_ROOT_USER=$(New-Secret 20)
MINIO_ROOT_PASSWORD=$(New-Secret 32)
MEDIA_AUTH_ISSUER=mabiz-local
MEDIA_AUTH_AUDIENCE=mabiz-media-local
MEDIA_AUTH_UPLOAD_TOKEN_SIGNING_KEY=$(New-Secret 48)
DELIVERY_SIGNING_SECRET=$(New-Secret 48)
METRICS_ACCESS_KEY=$(New-Secret 48)
"@ | Set-Content -Encoding ascii .env
    Write-Host 'Created .env'
}

$dbUser = Get-EnvValue 'POSTGRES_USER' 'mabiz'
$dbName = Get-EnvValue 'POSTGRES_DB' 'mabiz_media'
$apiPort = Get-EnvValue 'API_PORT' '8080'

if (-not (dotnet tool list --global | Select-String 'dotnet-ef')) {
    dotnet tool install --global dotnet-ef
    Assert-Success 'dotnet-ef install'
}

$migration = Join-Path $env:TEMP 'mabiz-media-migrate.sql'
dotnet ef migrations script --idempotent --project src/Media.Application --startup-project src/Media.Api --output $migration
Assert-Success 'Migration script generation'

docker compose up -d postgres
Assert-Success 'Postgres start'
Wait-Healthy 'postgres' 180

docker compose cp $migration postgres:/tmp/migrate.sql
Assert-Success 'Migration copy'
docker compose exec -T postgres psql -U $dbUser -d $dbName -v ON_ERROR_STOP=1 -q -f /tmp/migrate.sql
Assert-Success 'Migration'
try { Remove-Item -LiteralPath $migration -Force } catch { }

docker compose up --build -d
Assert-Success 'Stack start'

$deadline = (Get-Date).AddMinutes(10)
$ready = $false
while ((Get-Date) -lt $deadline) {
    try {
        $response = Invoke-WebRequest -Uri "http://127.0.0.1:$apiPort/health/ready" -UseBasicParsing -TimeoutSec 5
        if ($response.StatusCode -eq 200) { $ready = $true; break }
    } catch { }
    Start-Sleep -Seconds 5
}

docker compose ps
if (-not $ready) { throw "API did not report ready within 10 minutes. Run: docker compose logs --tail 40 api worker" }
Write-Host "Ready: http://127.0.0.1:$apiPort/health/ready"
