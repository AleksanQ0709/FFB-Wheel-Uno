# Cборка DIY Formula EX FFB v2.0: движок -> самотесты -> прошивка -> лаунчер.
# Требуется: .NET SDK 10, Python 3.11+ (customtkinter, pyserial, pyinstaller), arduino-cli (опционально).
param(
    [switch]$SkipFirmware
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root

New-Item -ItemType Directory -Force -Path "$root\build\engine" | Out-Null

Write-Host "==> [1/4] C# engine publish"
dotnet publish "$root\engine\FFBWheel.csproj" -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:DebugType=none -o "$root\build\engine"
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

Write-Host "==> [2/4] Engine self-test"
& "$root\build\engine\FFBWheel.exe" --selftest
if ($LASTEXITCODE -ne 0) { throw "engine self-test failed" }

Write-Host "==> [3/4] Firmware compile check"
if (-not $SkipFirmware) {
    $cli = Get-Command arduino-cli -ErrorAction SilentlyContinue
    if ($cli) {
        & $cli.Source compile --fqbn arduino:avr:uno "$root\firmware\FFBWheel"
        if ($LASTEXITCODE -ne 0) { throw "firmware compile failed" }
    } else {
        Write-Host "arduino-cli not found - firmware compile check skipped"
    }
}

Write-Host "==> [4/4] Launcher exe (PyInstaller onefile)"
python -m PyInstaller --noconfirm --clean --onefile --windowed --uac-admin `
    --name FFBWheelLauncher --distpath "$root\dist" --workpath "$root\build\pyinstaller" `
    --specpath "$root\build" `
    --version-file "$root\launcher\version_info.txt" `
    --add-data "$root\build\engine\FFBWheel.exe;engine" `
    --add-data "$root\firmware;firmware" `
    --collect-all customtkinter "$root\launcher\launcher.py"
if ($LASTEXITCODE -ne 0) { throw "pyinstaller failed" }

Write-Host "Done: $root\dist\FFBWheelLauncher.exe"
