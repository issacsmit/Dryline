param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug",
    [switch]$NoRestore
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot
try {
    $argsList = @("build", "Dryline.sln", "-c", $Configuration, "-m:1", "--disable-build-servers")
    if ($NoRestore) {
        $argsList += "--no-restore"
    }
    Write-Host "[Dryline] dotnet $($argsList -join ' ')"
    & dotnet @argsList
    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }
} finally {
    Pop-Location
}
