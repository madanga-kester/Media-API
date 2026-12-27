$root = Resolve-Path (Join-Path $PSScriptRoot '..')
$settings = Get-Content (Join-Path $root 'src\Media.Api\Properties\launchSettings.json') -Raw | ConvertFrom-Json

$env:ConnectionStrings__MediaDb = $settings.profiles.'Media.Api'.environmentVariables.ConnectionStrings__MediaDb
$env:DOTNET_ENVIRONMENT = "Development"
$env:ASPNETCORE_ENVIRONMENT = "Development"
$env:Storage__Provider = "local"
$env:Storage__RootPath = Join-Path $root 'src\Media.Api\data'
$env:ClamAV__Enabled = "true"
$env:ClamAV__Host = "localhost"
$env:ClamAV__Port = "13310"

Set-Location (Join-Path $root 'src\Media.Worker')
dotnet run