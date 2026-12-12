param(
    [ValidateSet("win-x64", "win-arm64")]
    [string]$Runtime = "win-x64",
    [version]$PackageVersion = "1.0.0.0",
    [string]$IdentityName = "Dryline.LocalPreview",
    [string]$Publisher = "CN=Dryline Local Preview",
    [string]$PublisherDisplayName = "Dryline",
    [uri]$AppInstallerUri,
    [uri]$PackageUri,
    [switch]$NoRestore
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
if ($PackageVersion.Major -lt 1 -or $PackageVersion.Build -lt 0 -or $PackageVersion.Revision -ne 0 -or
    ($PackageVersion.Major, $PackageVersion.Minor, $PackageVersion.Build | Where-Object { $_ -gt 65535 })) {
    throw "Use a four-part MSIX version with nonzero major, zero revision and each part below 65536."
}
if ($AppInstallerUri -or $PackageUri) {
    foreach ($uri in @($AppInstallerUri, $PackageUri)) {
        if (!$uri -or !$uri.IsAbsoluteUri -or $uri.Scheme -ne "https" -or $uri.UserInfo -or $uri.Fragment) {
            throw "Provide both an HTTPS AppInstallerUri and HTTPS PackageUri without credentials or fragments."
        }
    }
}
$kitBin = Join-Path ${env:ProgramFiles(x86)} "Windows Kits\10\bin"
$makeAppx = Get-ChildItem -Path "$kitBin\10.*\x64\makeappx.exe" |
    Sort-Object { [version]$_.Directory.Parent.Name } -Descending | Select-Object -First 1
if (!$makeAppx) { throw "Install the Windows 10/11 SDK with MakeAppx.exe." }

function Export-DrylineLogos([string]$Directory) {
    Add-Type -AssemblyName System.Drawing
    $source = Join-Path $repoRoot "src\Dryline.App\Assets\dryline.ico"
    $icon = [Drawing.Icon]::new($source, 256, 256)
    $bitmap = $icon.ToBitmap()
    try {
        foreach ($size in @(44, 50, 150)) {
            $name = if ($size -eq 50) { "StoreLogo" } else { "Square$($size)x$($size)Logo" }
            $image = [Drawing.Bitmap]::new($size, $size)
            $context = [Drawing.Graphics]::FromImage($image)
            try {
                $context.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                $context.DrawImage($bitmap, 0, 0, $size, $size)
                $image.Save((Join-Path $Directory "$name.png"), [Drawing.Imaging.ImageFormat]::Png)
            } finally {
                $context.Dispose()
                $image.Dispose()
            }
        }
    } finally {
        $bitmap.Dispose()
        $icon.Dispose()
    }
}

Push-Location $repoRoot
try {
    # Never mix files from a previous publish with a fresh package.
    $output = Join-Path $repoRoot "artifacts\msix\$PackageVersion-$Runtime-$([guid]::NewGuid().ToString('N').Substring(0,8))"
    $payload = Join-Path $output "payload"
    $assets = Join-Path $payload "Assets"
    New-Item -ItemType Directory -Path $assets -Force | Out-Null
    $publishArgs = @("publish", "src\Dryline.App\Dryline.App.csproj", "-c", "Release", "-r", $Runtime,
        "--self-contained", "true", "-p:PublishSingleFile=false", "-p:DebugType=None", "-p:DebugSymbols=false",
        "-m:1", "-o", $payload)
    if ($NoRestore) { $publishArgs += "--no-restore" }
    & dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed." }

    Export-DrylineLogos $assets
    [xml]$manifest = Get-Content -LiteralPath "packaging\AppxManifest.xml" -Raw -Encoding UTF8
    $identity = $manifest.Package.Identity
    $identity.SetAttribute("Name", $IdentityName)
    $identity.SetAttribute("Publisher", $Publisher)
    $identity.SetAttribute("Version", $PackageVersion.ToString())
    $identity.SetAttribute("ProcessorArchitecture", $Runtime.Substring(4))
    $manifest.Package.Properties.PublisherDisplayName = $PublisherDisplayName
    $manifest.Save((Join-Path $payload "AppxManifest.xml"))
    $package = Join-Path $output "Dryline-$PackageVersion-$Runtime.msix"
    & $makeAppx.FullName pack /d $payload /p $package /h SHA256 /o /v *> (Join-Path $output "makeappx.log")
    if ($LASTEXITCODE -ne 0) {
        Get-Content -LiteralPath (Join-Path $output "makeappx.log") -Tail 12
        throw "MakeAppx validation failed."
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($package)
    try {
        foreach ($required in @("AppxManifest.xml", "AppxBlockMap.xml", "Dryline.exe", "Dryline.dll",
                "coreclr.dll", "PresentationFramework.dll", "Assets/Square44x44Logo.png",
                "Assets/Square150x150Logo.png", "Assets/StoreLogo.png")) {
            if (!$archive.GetEntry($required)) { throw "MSIX is missing $required." }
        }
        if ($archive.Entries.Name -match '^(settings\.json|index\.json|.*\.(pdb|log))$') {
            throw "Unexpected local files in the MSIX."
        }
    } finally {
        $archive.Dispose()
    }
    if ($AppInstallerUri) {
        [xml]$feed = Get-Content -LiteralPath "packaging\Dryline.appinstaller" -Raw -Encoding UTF8
        $feed.AppInstaller.SetAttribute("Version", $PackageVersion.ToString())
        $feed.AppInstaller.SetAttribute("Uri", $AppInstallerUri.AbsoluteUri)
        foreach ($attribute in @("Name", "Publisher", "Version", "ProcessorArchitecture")) {
            $feed.AppInstaller.MainPackage.SetAttribute($attribute, $identity.GetAttribute($attribute))
        }
        $feed.AppInstaller.MainPackage.SetAttribute("Uri", $PackageUri.AbsoluteUri)
        $feed.Save((Join-Path $output "Dryline.appinstaller"))
    }
    Write-Host "Unsigned MSIX (not installable as-is): $package"
} finally {
    Pop-Location
}
