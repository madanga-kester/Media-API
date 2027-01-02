Set-Location (Join-Path $PSScriptRoot '..')

$line = dotnet user-secrets list --project ..\MabizApp\src\Mabiz.Api\Mabiz.Api.csproj | Where-Object { $_ -like "MediaApi:SigningKey = *" }
if (-not $line) {
    Write-Host "Key not found."
    return
}

$env:Media__Auth__UploadTokenSigningKey = ($line -split " = ", 2)[1]
$env:Media__Auth__Issuer = "mabiz-api"
$env:Media__Auth__Audience = "mabiz-media"
$env:Media__Auth__TenantIdPattern = "mabiz-strict"
$env:Cors__AllowedOrigins__0 = "http://127.0.0.1:5173"
$env:Cors__AllowedOrigins__1 = "http://localhost:5173"
$env:Cors__AllowedOrigins__2 = "https://mabiz-web.madangakester.workers.dev"
$env:ClamAV__Enabled = "true"
$env:ClamAV__Host = "localhost"
$env:ClamAV__Port = "13310"

$secret = [Environment]::GetEnvironmentVariable("Delivery__SigningSecret", "User")
if ($secret) { $env:Delivery__SigningSecret = $secret }
dotnet run --project src\Media.Api --launch-profile Media.Api