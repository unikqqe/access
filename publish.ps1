# Builds the portable app into .\dist and puts a shortcut on the desktop.
# Usage:  .\publish.ps1            (add -NoShortcut to skip the desktop shortcut)
param([switch]$NoShortcut)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$dist = Join-Path $root 'dist'

if (Get-Process Access -ErrorAction SilentlyContinue) { throw 'Close Access before publishing.' }
if (Test-Path $dist) { Remove-Item $dist -Recurse -Force }

dotnet publish (Join-Path $root 'src\Access\Access.csproj') -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o $dist
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }

Copy-Item (Join-Path $root 'README.md') $dist
if (-not (Test-Path (Join-Path $dist 'engine\sing-box.exe'))) { throw 'engine\sing-box.exe missing from dist' }

if (-not $NoShortcut) {
    $lnk = Join-Path ([Environment]::GetFolderPath('Desktop')) 'Access.lnk'
    $sh = New-Object -ComObject WScript.Shell
    $s = $sh.CreateShortcut($lnk)
    $s.TargetPath = Join-Path $dist 'Access.exe'
    $s.WorkingDirectory = $dist
    $s.Description = 'Route the whole PC through Windscribe'
    $s.Save()
    Write-Host "Shortcut: $lnk"
}
Write-Host "Done: $dist"
