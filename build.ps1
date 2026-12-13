$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$appDir = Join-Path $root "App"
New-Item -ItemType Directory -Force -Path $appDir | Out-Null

dotnet build (Join-Path $root "TrayMinimizer.csproj") -c Release
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

dotnet build (Join-Path $root "DisableTool\DisableTrayMinimizer.csproj") -c Release
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$mainOut = Join-Path $root "bin\Release\net8.0-windows"
$disOut  = Join-Path $root "DisableTool\bin\Release\net8.0-windows"

foreach ($f in @("TrayMinimizer.exe", "TrayMinimizer.dll", "TrayMinimizer.deps.json", "TrayMinimizer.runtimeconfig.json")) {
    Copy-Item (Join-Path $mainOut $f) (Join-Path $appDir $f) -Force
}
foreach ($f in @("DisableTrayMinimizer.exe", "DisableTrayMinimizer.dll", "DisableTrayMinimizer.deps.json", "DisableTrayMinimizer.runtimeconfig.json")) {
    Copy-Item (Join-Path $disOut $f) (Join-Path $appDir $f) -Force
}

Write-Host "Built successfully into: $appDir" -ForegroundColor Green
