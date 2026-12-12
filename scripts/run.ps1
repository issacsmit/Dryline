param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug"
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$exePath = Join-Path $repoRoot "src\Dryline.App\bin\$Configuration\net10.0-windows10.0.19041.0\Dryline.exe"

# A running instance may be holding an unsaved capture or pending undo snapshots.
if (Get-Process -Name "Dryline" -ErrorAction SilentlyContinue) {
    throw "Dryline is running. Quit it from the tray before starting a development build."
}

if (-not (Test-Path $exePath)) {
    & (Join-Path $PSScriptRoot "build.ps1") -Configuration $Configuration
}

Write-Host "[Dryline] Launching $exePath"
Start-Process -FilePath $exePath
