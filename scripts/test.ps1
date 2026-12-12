param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug",
    [switch]$NoBuild
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot
try {
    $argsList = @("test", "Dryline.sln", "-c", $Configuration, "--verbosity", "normal", "--disable-build-servers", "-m:1")
    if ($NoBuild) {
        $argsList += "--no-build"
    }
    Write-Host "[Dryline] dotnet $($argsList -join ' ')"
    & dotnet @argsList
    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }
} finally {
    Pop-Location
}
