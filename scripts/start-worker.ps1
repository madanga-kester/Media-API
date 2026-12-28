$root = Split-Path $PSScriptRoot -Parent
Set-Location $root

# Share the API's storage folder with the worker
$api = "$root\src\Media.Api\data"
$worker = "$root\src\Media.Worker\data"
New-Item -ItemType Directory -Force $api | Out-Null
$item = Get-Item $worker -ErrorAction SilentlyContinue
if ($item.LinkType -ne "Junction") {
    if ($item) { Rename-Item $worker "data.old-$(Get-Date -Format yyyyMMddHHmmss)" }
    New-Item -ItemType Junction -Path $worker -Target $api | Out-Null
}

# Use the same local settings as the API
$launch = Get-Content "$root\src\Media.Api\Properties\launchSettings.json" -Raw | ConvertFrom-Json
$apiProfile = $launch.profiles.PSObject.Properties.Value | Where-Object { $_.environmentVariables.ConnectionStrings__MediaDb } | Select-Object -First 1
$apiProfile.environmentVariables.PSObject.Properties | ForEach-Object { Set-Item "Env:$($_.Name)" $_.Value }
$env:DOTNET_ENVIRONMENT = "Development"
$env:ASPNETCORE_ENVIRONMENT = "Development"

dotnet run --no-launch-profile --project "$root\src\Media.Worker"
