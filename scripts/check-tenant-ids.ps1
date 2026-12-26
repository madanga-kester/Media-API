$ErrorActionPreference = 'Continue'
Set-Location (Resolve-Path (Join-Path $PSScriptRoot '..'))

function Get-EnvValue($name, $default) {
    $line = Get-Content .env -ErrorAction SilentlyContinue | Where-Object { $_ -match "^$name=" } | Select-Object -First 1
    if ($line) { return ($line -split '=', 2)[1].Trim() }
    return $default
}

$dbUser = Get-EnvValue 'POSTGRES_USER' 'mabiz'
$dbName = Get-EnvValue 'POSTGRES_DB' 'mabiz_media'
$sql = Get-Content (Join-Path $PSScriptRoot 'check-tenant-ids.sql') -Raw

$output = $sql | docker compose exec -T postgres psql -U $dbUser -d $dbName -v ON_ERROR_STOP=1 -f - 2>&1 | ForEach-Object { "$_" }
$output | Where-Object { $_ -match 'NOTICE' } | ForEach-Object { $_ -replace '^.*NOTICE:\s*', '' }

if (($output -join "`n") -match 'non-matching rows: 0\s*$') { Write-Host 'OK: every tenant id and owner id matches the strict format.'; exit 0 }
Write-Host 'The check did not report zero non-matching rows. Raw output:'
$output | ForEach-Object { Write-Host $_ }
exit 1