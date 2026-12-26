<#
.SYNOPSIS
    Makes the release: one folder and one zip in artifacts/ that need nothing installed.

.EXAMPLE
    ./eng/package.ps1
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src/FireUpdater/FireUpdater.csproj'
$version = ([xml](Get-Content $project)).Project.PropertyGroup.Version
$name = "FireUpdater-$version-win-x64"
$folder = Join-Path $root "artifacts/$name"
$zip = "$folder.zip"
if (Test-Path $folder) { Remove-Item $folder -Recurse -Force }
if (Test-Path $zip) { Remove-Item $zip -Force }

# One program file; the Firebird engines stay beside it as files, because Windows loads them from disk.
dotnet publish $project -c Release --self-contained -p:PublishSingleFile=true -p:DebugType=none -p:SatelliteResourceLanguages=en -o $folder
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Copy-Item (Join-Path $root 'LICENSE') $folder
Copy-Item (Join-Path $root 'eng/third-party-notices.txt') $folder
Copy-Item (Join-Path $root 'docs/user-guide.md') $folder
# Windows' own tar. Compress-Archive in Windows PowerShell writes paths other systems cannot read.
& "$env:SystemRoot\System32\tar.exe" -a -c -f $zip -C (Split-Path $folder) $name
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Write-Host "$zip ($([math]::Round((Get-Item $zip).Length / 1MB)) MB)"
Write-Host "SHA-256 $((Get-FileHash $zip -Algorithm SHA256).Hash)"
