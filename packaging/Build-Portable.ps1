[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string] $Version,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [string] $DotNet = 'dotnet'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root 'src/Afterclip.App/Afterclip.App.csproj'
$staging = Join-Path ([System.IO.Path]::GetTempPath()) ('afterclip-portable-' + [guid]::NewGuid())
$portable = Join-Path $staging 'portable'
$standalone = Join-Path $staging 'standalone'
$name = "Afterclip-v$Version-win-x64"
$common = @('publish', $project, '-c', 'Release', '-r', 'win-x64', '--self-contained',
    "-p:Version=$Version", '-p:DebugType=None', '-p:DebugSymbols=false')

try {
    & $DotNet @common -o $portable
    if ($LASTEXITCODE -ne 0) { throw 'Portable publish failed.' }
    & $DotNet @common -o $standalone -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
    if ($LASTEXITCODE -ne 0) { throw 'Standalone publish failed.' }

    $files = @(Get-ChildItem -LiteralPath $standalone -Force)
    if ($files.Count -ne 1 -or $files[0].Name -ne 'Afterclip.exe') {
        throw 'Expected a single Afterclip.exe in the standalone publish output.'
    }

    Copy-Item -LiteralPath (Join-Path $root 'README.md') -Destination $portable
    New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
    $zip = Join-Path $OutputDirectory "$name.zip"
    $exe = Join-Path $OutputDirectory "$name.exe"
    Compress-Archive -Path (Join-Path $portable '*') -DestinationPath $zip -Force
    Copy-Item -LiteralPath $files[0].FullName -Destination $exe -Force
    Get-Item -LiteralPath $zip, $exe
}
finally {
    if (Test-Path -LiteralPath $staging) {
        $resolved = (Resolve-Path -LiteralPath $staging).Path
        if ($resolved -eq $staging) { Remove-Item -LiteralPath $resolved -Recurse }
    }
}
