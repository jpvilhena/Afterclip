[CmdletBinding()]
param(
    [Parameter(Mandatory)][version] $Version,
    [Parameter(Mandatory)][string] $SdkBin,
    [ValidateSet('x64', 'arm64')][string] $Architecture = 'x64',
    [string] $CertificateThumbprint,
    [string] $DotNet = 'dotnet'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$staging = Join-Path ([System.IO.Path]::GetTempPath()) ('afterclip-msix-' + [guid]::NewGuid())
$output = Join-Path $root 'src/Afterclip.App/bin/packages'
$packageVersion = [version]::new($Version.Major, $Version.Minor, [Math]::Max(0, $Version.Build), 0)
if ($Version.Revision -gt 0) { throw 'Use a major.minor.patch release version.' }

try {
    & $DotNet publish (Join-Path $root 'src/Afterclip.App/Afterclip.App.csproj') -c Release `
        -r "win-$Architecture" --self-contained -o $staging "-p:Version=$($packageVersion.ToString(3))"
    if ($LASTEXITCODE -ne 0) { throw 'Publishing Afterclip failed.' }
    [xml] $manifest = Get-Content (Join-Path $PSScriptRoot 'AppxManifest.xml') -Raw
    $manifest.Package.Identity.Version = $packageVersion.ToString()
    $manifest.Package.Identity.ProcessorArchitecture = $Architecture
    if ($CertificateThumbprint) {
        $cert = Get-Item "Cert:\CurrentUser\My\$CertificateThumbprint"
        $manifest.Package.Identity.Publisher = $cert.Subject
    }
    $manifest.Save((Join-Path $staging 'AppxManifest.xml'))

    Add-Type -AssemblyName System.Drawing
    $assets = Join-Path $staging 'Assets'
    New-Item -ItemType Directory -Path $assets | Out-Null
    foreach ($asset in @(@{Name='StoreLogo'; Size=50}, @{Name='Square150'; Size=150}, @{Name='Square44'; Size=44})) {
        $size = $asset.Size
        $bitmap = [System.Drawing.Bitmap]::new($size, $size)
        $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
        $accent = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(67, 224, 112))
        try {
            $graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
            $graphics.Clear([System.Drawing.Color]::FromArgb(26, 33, 50))
            $graphics.FillPolygon([System.Drawing.Brushes]::White, [System.Drawing.PointF[]]@(
                [System.Drawing.PointF]::new($size * 0.34, $size * 0.24),
                [System.Drawing.PointF]::new($size * 0.34, $size * 0.70),
                [System.Drawing.PointF]::new($size * 0.72, $size * 0.47)))
            $graphics.FillEllipse($accent, [float]($size * 0.67), [float]($size * 0.68),
                [float]($size * 0.18), [float]($size * 0.18))
            $bitmap.Save((Join-Path $assets ($asset.Name + '.png')), [System.Drawing.Imaging.ImageFormat]::Png)
        }
        finally {
            $accent.Dispose()
            $graphics.Dispose()
            $bitmap.Dispose()
        }
    }

    New-Item -ItemType Directory -Path $output -Force | Out-Null
    $package = Join-Path $output "Afterclip-win-$Architecture.msix"
    & (Join-Path $SdkBin 'makeappx.exe') pack /d $staging /p $package /o
    if ($LASTEXITCODE -ne 0) { throw 'MSIX packaging failed.' }
    if ($CertificateThumbprint) {
        & (Join-Path $SdkBin 'signtool.exe') sign /fd SHA256 /sha1 $CertificateThumbprint $package
        if ($LASTEXITCODE -ne 0) { throw 'MSIX signing failed.' }
    }
    else {
        Write-Warning 'The unsigned MSIX is for validation. Sign it before installing or publishing.'
    }
    Write-Output $package
}
finally {
    if (Test-Path -LiteralPath $staging) {
        $resolved = (Resolve-Path -LiteralPath $staging).Path
        if ($resolved -eq $staging) { Remove-Item -LiteralPath $resolved -Recurse }
    }
}
