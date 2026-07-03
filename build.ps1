<#
    build.ps1 — build the Windows single-file EXE (and optionally the Linux publish folder).

    Output: .\dist\DVDMaker.exe   (self-contained, trimmed, ~20 MB; no .NET needed on target)

    Requires the .NET 8 SDK on THIS machine (winget install Microsoft.DotNet.SDK.8).
    The Linux AppImage is built by CI (or on any Linux box: dotnet publish -r linux-x64
    -p:PublishSingleFile=false, then packaging/linux/build-appimage.sh).
#>

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Definition
Set-Location $root

$null = Get-Command dotnet -ErrorAction SilentlyContinue
if (-not $?) {
    throw "The .NET 8 SDK was not found. Install it with:  winget install Microsoft.DotNet.SDK.8"
}

$dist = Join-Path $root 'dist'
if (Test-Path $dist) { Remove-Item $dist -Recurse -Force }

Write-Host "Publishing DVDMaker (win-x64, self-contained, trimmed single file)..." -ForegroundColor Cyan
dotnet publish .\DVDMaker.csproj -c Release -r win-x64 -o $dist

Write-Host ""
Write-Host "Done:" -ForegroundColor Green
Get-Item (Join-Path $dist 'DVDMaker.exe') | ForEach-Object {
    Write-Host ("    {0}  ({1:N1} MB)" -f $_.FullName, ($_.Length / 1MB))
}
Write-Host "The only runtime requirement on the target PC is FFmpeg (the app offers to install it)."
