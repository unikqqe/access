# Builds the portable app into .\dist and puts a shortcut on the desktop.
# Usage:  .\publish.ps1            (add -NoShortcut to skip the desktop shortcut)
#         .\publish.ps1 -Zip       (build the release zip in .\artifacts; leaves .\dist alone)
param([switch]$NoShortcut, [switch]$Zip)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$project = Join-Path $root 'src\Access\Access.csproj'
$dist = Join-Path $root 'dist'
if ($Zip) { $dist = Join-Path $root 'artifacts\Access' }

if (-not $Zip -and (Get-Process Access -ErrorAction SilentlyContinue)) { throw 'Quit Access before publishing (right-click its notification-area icon, then Quit).' }
if (Test-Path $dist) { Remove-Item $dist -Recurse -Force }

dotnet publish $project -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o $dist
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }

Copy-Item (Join-Path $root 'README.md') $dist
if (-not (Test-Path (Join-Path $dist 'engine\sing-box.exe'))) { throw 'engine\sing-box.exe missing from dist' }

if ($Zip) {
    Copy-Item (Join-Path $root 'THIRD-PARTY-NOTICES.md') $dist
    Copy-Item (Join-Path $root 'LICENSE') $dist
    Copy-Item (Join-Path $root 'src\Access\Assets\Fonts\OFL.txt') (Join-Path $dist 'LICENSE.Geist-fonts.txt')
    $version = ([xml](Get-Content $project -Raw)).SelectSingleNode('//Version').InnerText
    $archive = Join-Path $root "artifacts\Access-$version-win-x64.zip"
    if (Test-Path $archive) { Remove-Item $archive }
    Compress-Archive -Path $dist -DestinationPath $archive
    Write-Host "Done: $archive"
    Write-Host "SHA-256: $((Get-FileHash $archive).Hash)"
    return
}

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
