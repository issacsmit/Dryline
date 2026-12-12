param(
    [ValidateSet("win-x64", "win-arm64")]
    [string]$Runtime = "win-x64",
    [switch]$SelfContained,
    [switch]$NoRestore,
    [string]$OutputDir
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$outDir = if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    Join-Path $repoRoot "publish\Dryline-$Runtime"
} else {
    $OutputDir
}

Push-Location $repoRoot
try {
    $selfContainedVal = if ($SelfContained) { "true" } else { "false" }
    $argsList = @(
        "publish",
        "src\Dryline.App\Dryline.App.csproj",
        "-c", "Release",
        "-r", $Runtime,
        "--self-contained", $selfContainedVal,
        "-p:PublishSingleFile=true",
        "-p:IncludeNativeLibrariesForSelfExtract=true",
        "-p:DebugType=none",
        "-p:DebugSymbols=false",
        "-m:1",
        "--disable-build-servers",
        "-o", $outDir
    )

    if ($SelfContained) {
        $argsList += "-p:EnableCompressionInSingleFile=true"
    }

    if ($NoRestore) {
        $argsList += "--no-restore"
    }

    Write-Host "[Dryline] Publishing to $outDir (SelfContained=$selfContainedVal)..."
    & dotnet @argsList
    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }

    $exe = Join-Path $outDir "Dryline.exe"
    if (Test-Path $exe) {
        $info = Get-Item $exe
        $mb = [Math]::Round($info.Length / 1MB, 2)
        Write-Host "[Dryline] Published: $($info.FullName) ($mb MB)"
    }
} finally {
    Pop-Location
}
