param(
    [string]$TargetRepo = "D:\Code\AutoMouser",
    [string]$DriveSyncDir = "G:\我的云端硬盘\Gemini\AutoMouser",
    [switch]$InitGit,
    [switch]$SyncDrive
)

$ErrorActionPreference = "Stop"
$sourceDir = $PSScriptRoot

Write-Host "==> Syncing AutoMouser source to $TargetRepo ..." -ForegroundColor Cyan
New-Item -ItemType Directory -Force -Path $TargetRepo | Out-Null

# Mirror source files into D:\Code\AutoMouser without touching .git or local build outputs
& robocopy $sourceDir $TargetRepo /MIR /XD ".git" "bin" "obj" "dist" ".vs" "certs" /XF "*.pfx" "*.cer" "cookies.json" "settings.json" "log.txt" "lock.file" "dump.dat"
if ($LASTEXITCODE -ge 8) {
    throw "robocopy failed with exit code $LASTEXITCODE"
}
$global:LASTEXITCODE = 0

if ($InitGit -and -not (Test-Path (Join-Path $TargetRepo ".git"))) {
    Write-Host "==> Initializing Git repository in $TargetRepo ..." -ForegroundColor Cyan
    Push-Location $TargetRepo
    try {
        git init
        git add .
        git commit -m "feat(core): 使用 .NET 10 + WinUI 3 与 MSIX 架构重构 AutoMouser"
    } finally {
        Pop-Location
    }
}

if ($SyncDrive) {
    Write-Host "==> Mirroring $TargetRepo to $DriveSyncDir ..." -ForegroundColor Cyan
    New-Item -ItemType Directory -Force -Path $DriveSyncDir | Out-Null
    & robocopy $TargetRepo $DriveSyncDir /MIR /XD ".git" "bin" "obj" "dist" ".vs" "certs" /XF "*.pfx" "*.cer" "cookies.json" "settings.json" "log.txt" "lock.file" "dump.dat"
    if ($LASTEXITCODE -ge 8) {
        throw "robocopy to Google Drive failed with exit code $LASTEXITCODE"
    }
    $global:LASTEXITCODE = 0
}

Write-Host "==> Done! Project synced to: $TargetRepo" -ForegroundColor Green
