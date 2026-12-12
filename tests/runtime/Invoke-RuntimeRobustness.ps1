<#
.SYNOPSIS
    Run the Dryline regression suites using only synthetic images and isolated data.
.EXAMPLE
    .\tests\runtime\Invoke-RuntimeRobustness.ps1 -Coverage -IdleSampleSeconds 60
#>
[CmdletBinding()]
param(
    [switch]$NoRestore,
    [switch]$Coverage,
    [ValidateRange(0, 604800)]
    [int]$IdleSampleSeconds = 0
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$solution = Join-Path $root 'Dryline.sln'
$run = (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N')
$results = (New-Item -ItemType Directory -Path (Join-Path $root "artifacts\robustness\$run")).FullName
Write-Host "Results in $results"
$testArgs = @('test', $solution, '-c', 'Release', '-m:1', '--disable-build-servers',
    '--logger', 'trx', '--results-directory', $results)
if ($NoRestore) { $testArgs += '--no-restore' }
if ($Coverage) { $testArgs += '--collect:XPlat Code Coverage' }
& dotnet @testArgs
if ($LASTEXITCODE -ne 0) { throw "Regression run failed. See $results" }

$reports = @(Get-ChildItem -LiteralPath $results -File -Filter '*.trx')
$expected = @(Select-String -LiteralPath $solution -Pattern '\.Tests\.csproj"')
if ($reports.Count -eq 0 -or $reports.Count -ne $expected.Count) {
    throw "Expected $($expected.Count) test reports, got $($reports.Count)."
}
$total = 0
foreach ($report in $reports) {
    [xml]$xml = [IO.File]::ReadAllText($report.FullName)
    $counts = $xml.TestRun.ResultSummary.Counters
    if ([int]$counts.total -eq 0 -or [int]$counts.passed -ne [int]$counts.total) {
        throw "Empty, failed or skipped tests in $($report.Name)."
    }
    $total += [int]$counts.total
}
Write-Host "$total tests passed in $($reports.Count) suites."
if ($Coverage) {
    # Each TRX attachment also has a nested copy under In/<machine>. Count only the originals.
    $files = @(Get-ChildItem -LiteralPath $results -Filter 'coverage.cobertura.xml' -Depth 1 -File)
    if ($files.Count -ne $reports.Count) { throw 'Incomplete coverage data.' }
    if (Get-Command reportgenerator -ErrorAction SilentlyContinue) {
        & reportgenerator "-reports:$results/*/coverage.cobertura.xml" "-targetdir:$results/merged" '-reporttypes:TextSummary;Cobertura'
        if ($LASTEXITCODE -ne 0) { throw 'Coverage merge failed.' }
        Get-Content -LiteralPath (Join-Path $results 'merged\Summary.txt') -TotalCount 20
    } else {
        Write-Host 'Raw Cobertura reports are available. Install ReportGenerator to merge them.'
    }
}

if ($IdleSampleSeconds -gt 0) {
    # The probe is the test executable. It owns a separate mutex, clipboard stub,
    # watched folder, logs, settings and mock recycle destination under this run.
    $project = Join-Path $root 'tests\Dryline.Platform.Tests\Dryline.Platform.Tests.csproj'
    $probe = & dotnet msbuild $project -nologo -getProperty:TargetPath -property:Configuration=Release
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $probe -PathType Leaf)) {
        throw 'Cannot resolve the isolated WPF test assembly.'
    }
    $data = (New-Item -ItemType Directory -Path (Join-Path $results 'idle')).FullName
    $null = New-Item -ItemType Directory -Path (Join-Path $data 'screenshots')
    $output = Join-Path $data 'stdout.txt'
    $errors = Join-Path $data 'stderr.txt'
    $csv = Join-Path $data 'samples.csv'
    $childArgs = @(('"' + $probe + '"'), 'hold', ('"' + $data + '"'))
    $process = Start-Process -FilePath 'dotnet' -ArgumentList $childArgs -WindowStyle Hidden -PassThru -RedirectStandardOutput $output -RedirectStandardError $errors
    try {
        $timer = [Diagnostics.Stopwatch]::StartNew()
        while (!(Select-String -LiteralPath $output -Pattern '^ready:0:' -Quiet)) {
            if ($process.HasExited -or $timer.Elapsed.TotalSeconds -gt 30) {
                throw "Idle probe did not start. See $data"
            }
            Start-Sleep -Milliseconds 200
        }
        $timer.Restart()
        do {
            $remaining = $IdleSampleSeconds * 1000 - $timer.ElapsedMilliseconds
            if ($process.WaitForExit([int][Math]::Min([Math]::Max([long]$remaining, [long]0), [long]10000))) {
                throw "Idle probe exited early. See $data"
            }
            $process.Refresh()
            [pscustomobject]@{
                Seconds = [Math]::Round($timer.Elapsed.TotalSeconds, 2)
                Handles = $process.HandleCount
                Threads = $process.Threads.Count
                PrivateMB = [Math]::Round($process.PrivateMemorySize64 / 1MB, 2)
                CpuSeconds = $process.TotalProcessorTime.TotalSeconds
            } | Export-Csv -LiteralPath $csv -Append -Encoding UTF8
        } while ($timer.Elapsed.TotalSeconds -lt $IdleSampleSeconds)
        Write-Host "Idle samples in $csv"
    } finally {
        if (!$process.HasExited) {
            $process.Kill()
            $process.WaitForExit()
        }
        $process.Dispose()
    }
}
