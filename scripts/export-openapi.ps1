$ErrorActionPreference = 'Stop'
$env:ASPNETCORE_ENVIRONMENT = 'Development'
if (-not $env:ConnectionStrings__MediaDb) { $env:ConnectionStrings__MediaDb = 'Host=127.0.0.1;Port=5432;Database=mabiz_media;Username=postgres;Password=postgres' }
$process = Start-Process dotnet -ArgumentList 'run --project src/Media.Api --no-launch-profile --urls http://127.0.0.1:5087' -PassThru -RedirectStandardOutput "$env:TEMP\mabiz-media-openapi.log" -RedirectStandardError "$env:TEMP\mabiz-media-openapi.err"
try { for ($i=0; $i -lt 30; $i++) { try { Invoke-WebRequest http://127.0.0.1:5087/swagger/v1/swagger.json -OutFile docs/media-api.openapi.json; exit 0 } catch { Start-Sleep -Seconds 1 } }; Get-Content "$env:TEMP\mabiz-media-openapi.log"; Get-Content "$env:TEMP\mabiz-media-openapi.err"; exit 1 } finally { Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue }
