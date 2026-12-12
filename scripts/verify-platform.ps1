param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug"
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$exePath = Join-Path $repoRoot "src\Dryline.App\bin\$Configuration\net10.0-windows10.0.19041.0\Dryline.exe"
$reportPath = Join-Path $repoRoot "artifacts\platform-verify.json"

New-Item -ItemType Directory -Force -Path (Split-Path -Parent $reportPath) | Out-Null

if (-not (Test-Path $exePath)) {
    throw "Dryline.exe not found at $exePath. Run scripts/build.ps1 first."
}

Write-Host "[Dryline] Running headless platform verification..."
$proc = Start-Process -FilePath $exePath -ArgumentList @("--verify-platform", $reportPath) -PassThru -Wait
$exitCode = $proc.ExitCode

if (Test-Path $reportPath) {
    Get-Content $reportPath -Raw | Write-Host
} else {
    Write-Error "Verification report was not generated at $reportPath (exit code: $exitCode)"
}

exit $exitCode
