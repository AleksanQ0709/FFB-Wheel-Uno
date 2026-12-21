# Builds the release assets: launcher exe, firmware zip, SHA256 sums, release notes.
param(
    [string]$Version = "",
    [switch]$SkipBuild
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
Set-Location $root

# --- version: taken from version_info.txt unless explicitly passed
if (-not $Version) {
    $vi = Get-Content "$root\launcher\version_info.txt" -Raw
    if ($vi -match "filevers=\((\d+),\s*(\d+),\s*(\d+),\s*(\d+)\)") {
        $Version = "$($Matches[1]).$($Matches[2]).$($Matches[3])"
    } else {
        throw "Cannot detect version from launcher\version_info.txt"
    }
}

Write-Host "==> Release version: $Version"

if (-not $SkipBuild) {
    Write-Host "==> Building (build.ps1)"
    & "$root\build.ps1"
    if ($LASTEXITCODE -ne 0) { throw "build.ps1 failed" }
}

# --- check artifacts
$exe = "$root\dist\FFBWheelLauncher.exe"
if (-not (Test-Path $exe)) { throw "Not found: $exe - build the project first" }

$fileVersion = (Get-Item $exe).VersionInfo.FileVersion
Write-Host "==> exe version: $fileVersion"
if ($fileVersion -notlike "$Version*") { throw "exe version ($fileVersion) does not match release ($Version). Rebuild the exe." }

$releaseDir = "$root\release"
if (Test-Path $releaseDir) { Remove-Item $releaseDir -Recurse -Force }
New-Item -ItemType Directory -Path $releaseDir | Out-Null

# --- exe
Copy-Item $exe "$releaseDir\FFBWheelLauncher.exe"

# --- firmware zip: folder FFBWheel with .ino and protocol.h
$fwStage = Join-Path $env:TEMP "ffb-firmware-stage"
if (Test-Path $fwStage) { Remove-Item $fwStage -Recurse -Force }
New-Item -ItemType Directory -Path "$fwStage\FFBWheel" | Out-Null
Copy-Item "$root\firmware\FFBWheel\*" "$fwStage\FFBWheel\" -Recurse
$fwZip = "$releaseDir\FFBWheel-firmware-$Version.zip"
Compress-Archive -Path "$fwStage\FFBWheel" -DestinationPath $fwZip -Force
Remove-Item $fwStage -Recurse -Force

# --- SHA256
$hashExe = (Get-FileHash "$releaseDir\FFBWheelLauncher.exe" -Algorithm SHA256).Hash
$hashFw = (Get-FileHash $fwZip -Algorithm SHA256).Hash
"$hashExe *FFBWheelLauncher.exe" | Set-Content "$releaseDir\SHA256SUMS.txt" -Encoding ASCII
"$hashFw *FFBWheel-firmware-$Version.zip" | Add-Content "$releaseDir\SHA256SUMS.txt" -Encoding ASCII

# --- release notes: Russian template if present, otherwise generated English text
$ruTemplate = "$root\docs\release-notes-ru.md"
if (Test-Path $ruTemplate) {
    $text = (Get-Content $ruTemplate -Raw -Encoding UTF8).Replace("{{VERSION}}", $Version)
    [System.IO.File]::WriteAllText("$releaseDir\release-notes.md", $text, (New-Object System.Text.UTF8Encoding($false)))
} else {
    $notes = @(
        "# DIY Formula EX FFB v$Version",
        "",
        "- FFBWheelLauncher.exe - launcher + engine + firmware sources in one file (run as administrator)",
        "- FFBWheel-firmware-$Version.zip - Arduino firmware (FFBWheel.ino + protocol.h)",
        "- SHA256SUMS.txt - checksums",
        "",
        "Full changelog: https://github.com/AleksanQ0709/FFB-Wheel-Uno/blob/main/CHANGELOG.md"
    )
    $notes | Set-Content "$releaseDir\release-notes.md" -Encoding UTF8
}

Write-Host ""
Write-Host "==> Release assets in $releaseDir :"
Get-ChildItem $releaseDir | Select-Object Name, @{n='KB';e={[math]::Round($_.Length/1KB,1)}} | Format-Table -AutoSize
Write-Host "SHA256:"
Get-Content "$releaseDir\SHA256SUMS.txt"