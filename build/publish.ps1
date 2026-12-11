# Builds fujishare packages for every platform into dist/:
#   fujishare-VERSION-win-x64.zip, ...-linux-x64.tar.gz, ...-osx-arm64.tar.gz and so on.
# Each holds one self-contained executable (no .NET needed on the target), README.md (the user
# guide, build/README-package.md) and LICENSE.
#
#   powershell -ExecutionPolicy Bypass -File build\publish.ps1                 # all platforms
#   powershell -ExecutionPolicy Bypass -File build\publish.ps1 win-x64 linux-arm64
#
# Works in Windows PowerShell 5.1 and PowerShell 7 (also on Linux and macOS). Needs the .NET 10 SDK
# and tar (built into Windows 10 1803 and later).
param([string[]] $Runtimes = @('win-x64', 'win-arm64', 'linux-x64', 'linux-arm64', 'linux-arm', 'osx-x64', 'osx-arm64'))

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src/FujiShare/FujiShare.csproj'
$dist = Join-Path $root 'dist'
$version = (& dotnet msbuild $project -nologo -getProperty:Version).Trim()
if ($LASTEXITCODE -ne 0 -or -not $version) { throw 'Cannot read the version from the project.' }

New-Item -ItemType Directory -Force $dist | Out-Null
# On Windows use its own tar: another one earlier on PATH (Git's, from Git Bash) cannot handle C:\ paths.
$tar = 'tar'
if ($env:SystemRoot -and (Test-Path (Join-Path $env:SystemRoot 'System32\tar.exe'))) { $tar = Join-Path $env:SystemRoot 'System32\tar.exe' }
foreach ($rid in $Runtimes) {
    $name = "fujishare-$version-$rid"
    $out = Join-Path $dist $name
    if (Test-Path $out) { Remove-Item -Recurse -Force $out }
    Write-Host "== $name"

    # One self-contained file, unused code trimmed away; no debug symbols in the package.
    & dotnet publish $project -c Release -r $rid --self-contained true -o $out -nologo -v quiet `
        -p:PublishSingleFile=true -p:PublishTrimmed=true -p:DebugType=none -p:DebugSymbols=false
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $rid" }

    # The package gets the user guide as its README, not the developer README of the repository.
    Copy-Item (Join-Path $PSScriptRoot 'README-package.md') (Join-Path $out 'README.md')
    Copy-Item (Join-Path $root 'LICENSE') $out

    if ($rid -like 'win-*') {
        $archive = Join-Path $dist "$name.zip"
        if (Test-Path $archive) { Remove-Item -Force $archive }
        Compress-Archive -Path (Join-Path $out '*') -DestinationPath $archive
    }
    else {
        # tar.gz for Linux and macOS. Built on Windows, the executable loses its execute permission:
        # after unpacking run chmod +x fujishare (see README, Installation).
        $archive = Join-Path $dist "$name.tar.gz"
        if (Test-Path $archive) { Remove-Item -Force $archive }
        & $tar -czf $archive -C $out fujishare README.md LICENSE
        if ($LASTEXITCODE -ne 0) { throw "tar failed for $rid" }
    }
    Remove-Item -Recurse -Force $out
    $size = [math]::Round((Get-Item $archive).Length / 1MB, 1)
    Write-Host "   $archive ($size MB)"
}
