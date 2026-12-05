param(
    [ValidateSet("x64", "arm64", "x86")]
    [string]$Arch = "x64",
    [switch]$Install
)

$ErrorActionPreference = "Stop"
$rid = "win-$Arch"
$certDir = Join-Path $PSScriptRoot "certs"
$cerPath = Join-Path $certDir "AutoMouser_DevCert.cer"
$outDir = Join-Path $PSScriptRoot "dist\msix\"
$manifestPath = Join-Path $PSScriptRoot "AutoMouser\Package.appxmanifest"

New-Item -ItemType Directory -Force -Path $certDir | Out-Null
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

# 自动递增修订号实现原地覆盖更新
$manifestText = Get-Content $manifestPath -Raw
if ($manifestText -match 'Version="(\d+)\.(\d+)\.(\d+)\.(\d+)"') {
    $newRev = [int]$Matches[4] + 1
    $newVer = "$($Matches[1]).$($Matches[2]).$($Matches[3]).$newRev"
    $manifestText = $manifestText -replace 'Version="\d+\.\d+\.\d+\.\d+"', "Version=""$newVer"""
    Set-Content -Encoding UTF8 $manifestPath $manifestText
    Write-Host "==> Auto-bumped MSIX version to $newVer" -ForegroundColor Cyan
}

$cert = Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.Subject -eq "CN=AutoMouserDev" -and $_.HasPrivateKey } | Sort-Object NotAfter -Descending | Select-Object -First 1
if (-not $cert) {
    $cert = New-SelfSignedCertificate `
        -Type Custom `
        -Subject "CN=AutoMouserDev" `
        -KeyUsage DigitalSignature `
        -FriendlyName "AutoMouser Dev Signing Cert" `
        -CertStoreLocation "Cert:\CurrentUser\My" `
        -TextExtension @("2.5.29.37={text}1.3.6.1.5.5.7.3.3", "2.5.29.19={text}")
}
Export-Certificate -Cert $cert -FilePath $cerPath | Out-Null
$thumbprint = $cert.Thumbprint

Write-Host "==> Building signed MSIX package ($Arch)..." -ForegroundColor Cyan
dotnet publish "$PSScriptRoot\AutoMouser\AutoMouser.csproj" `
    -c Release `
    -r $rid `
    -p:Platform=$Arch `
    -p:WindowsPackageType=MSIX `
    -p:GenerateAppxPackageOnBuild=true `
    -p:AppxPackageDir="$outDir" `
    -p:PackageCertificateThumbprint="$thumbprint" `
    -p:SelfContained=true `
    -p:WindowsAppSDKSelfContained=true

$msixFile = Get-ChildItem -Path $outDir -Filter "*.msix" -Recurse | Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $msixFile) { throw "MSIX package was not found under $outDir" }
Write-Host "==> MSIX package ready: $($msixFile.FullName)" -ForegroundColor Green

if ($Install) {
    Add-AppxPackage -Path $msixFile.FullName -ForceApplicationShutdown
    Write-Host "==> AutoMouser upgraded/installed successfully!" -ForegroundColor Green
}
