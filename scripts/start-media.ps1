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

dotnet run --project src\Media.Api --launch-profile Media.Api