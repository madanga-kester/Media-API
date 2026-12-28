param([string]$Filter = '')
$ErrorActionPreference = 'Stop'
Set-Location (Resolve-Path (Join-Path $PSScriptRoot '..'))

$testContainer = 'mabiz-test-pg'
$stopped = @()
$exitCode = 1

function Remove-TestContainer {
    $existing = docker ps -aq --filter "name=^$testContainer$"
    if ($existing) { docker rm -f $testContainer | Out-Null }
}

try {
    docker version --format '{{.Server.Version}}' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Docker is not running. Start Docker Desktop first.' }

    Remove-TestContainer

    $holders = @(docker ps --filter 'publish=5432' --format '{{.Names}}')
    foreach ($name in $holders) {
        if ($name) {
            Write-Host "Stopping $name (it holds port 5432, it will be restarted at the end)"
            docker stop $name | Out-Null
            $stopped += $name
        }
    }

    $deadline = (Get-Date).AddSeconds(90)
    while ((Get-Date) -lt $deadline) {
        if (-not (netstat -ano | Select-String ':5432\s+.*LISTENING')) { break }
        Start-Sleep -Seconds 3
    }
    if (netstat -ano | Select-String ':5432\s+.*LISTENING') {
        throw 'Port 5432 is still in use. Close whatever listens on it and run this again.'
    }

    Write-Host 'Starting the test database on port 5432'
    docker run -d --name $testContainer -e POSTGRES_USER=mabiz -e POSTGRES_PASSWORD=mabiz -p 5432:5432 postgres:16.6-bookworm -c fsync=off -c synchronous_commit=off -c full_page_writes=off -c max_connections=500 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Could not start the test database.' }

    $deadline = (Get-Date).AddSeconds(120)
    $ready = $false
    while ((Get-Date) -lt $deadline) {
        docker exec $testContainer pg_isready -h 127.0.0.1 -U mabiz | Out-Null
        if ($LASTEXITCODE -eq 0) { $ready = $true; break }
        Start-Sleep -Seconds 3
    }
    if (-not $ready) { throw 'The test database did not become ready.' }
    Start-Sleep -Seconds 5

    Write-Host 'Running the tests. Do not close this window.'
    $testArgs = @('test', '--nologo', '--logger', 'console;verbosity=normal', '--blame-hang-timeout', '20m', '--blame-hang-dump-type', 'none')
    if ($Filter) { $testArgs += @('--filter', $Filter) }
    $previousPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        dotnet @testArgs 2>&1 | ForEach-Object { "$_" } | Tee-Object -FilePath 'test-results.log'
    }
    finally {
        $ErrorActionPreference = $previousPreference
    }
    $exitCode = $LASTEXITCODE
}
finally {
    Write-Host 'Cleaning up'
    Remove-TestContainer
    foreach ($name in $stopped) {
        Write-Host "Restarting $name"
        docker start $name | Out-Null
    }
}

Write-Host ''
if ($exitCode -eq 0) {
    Write-Host 'ALL TESTS PASSED'
} else {
    Write-Host "Tests did not pass (exit code $exitCode)."
    if (Test-Path 'test-results.log') {
        Write-Host 'Failed test names:'
        Select-String -Path 'test-results.log' -Pattern '^\s*(failed|Failed) ' | ForEach-Object { $_.Line.Trim() }
    }
}