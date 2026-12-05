param(
    [ValidateSet("x64", "arm64", "x86")]
    [string]$Arch = "x64",
    [switch]$SelfContained
)

$ErrorActionPreference = "Stop"
$rid = "win-$Arch"
$outDir = Join-Path $PSScriptRoot "dist\AutoMouser-$rid"

Write-Host "==> Restoring NuGet packages..." -ForegroundColor Cyan
dotnet restore "$PSScriptRoot\AutoMouser.sln"

Write-Host "==> Publishing portable unpackaged AutoMouser ($rid, SelfContained=$SelfContained)..." -ForegroundColor Cyan
$scFlag = if ($SelfContained) { "true" } else { "false" }

dotnet publish "$PSScriptRoot\AutoMouser\AutoMouser.csproj" `
    -c Release `
    -r $rid `
    -p:Platform=$Arch `
    -p:WindowsPackageType=None `
    --self-contained $scFlag `
    -p:WindowsAppSDKSelfContained=true `
    -o $outDir

Write-Host "==> Build complete! Output directory: $outDir" -ForegroundColor Green
