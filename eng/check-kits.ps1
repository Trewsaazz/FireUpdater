<#
.SYNOPSIS
    Tells whether Firebird has released something newer than the kits in fetch-engines.ps1. Ends with 1 when it has.

.EXAMPLE
    ./eng/check-kits.ps1
#>
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$script = Get-Content (Join-Path $PSScriptRoot 'fetch-engines.ps1') -Raw
$releases = Invoke-RestMethod 'https://api.github.com/repos/FirebirdSQL/firebird/releases?per_page=100' -UseBasicParsing |
    ForEach-Object { $_ } | Where-Object { -not $_.prerelease -and -not $_.draft -and $_.tag_name -match '^v\d+\.\d+\.\d+$' }
$isOld = $false
foreach ($line in '3.0', '4.0', '5.0') {
    if ($script -notmatch "/v($([regex]::Escape($line))\.\d+)/") { throw "fetch-engines.ps1 has no kit of Firebird $line." }
    $ours = [version]$Matches[1]
    $newest = $releases | ForEach-Object { [version]$_.tag_name.Substring(1) } | Where-Object { "$($_.Major).$($_.Minor)" -eq $line } | Sort-Object | Select-Object -Last 1
    if (-not $newest) { throw "GitHub lists no release of Firebird $line." }
    if ($newest -gt $ours) { $isOld = $true; Write-Host "Firebird $newest is out, and FireUpdater has $ours. Change its Url and Sha256 in eng/fetch-engines.ps1." }
    else { Write-Host "Firebird $ours is the newest $line." }
}
$known = $releases | ForEach-Object { [version]$_.tag_name.Substring(1) } | Where-Object { $_ -ge [version]'5.1' }
foreach ($version in $known) { $isOld = $true; Write-Host "Firebird $version is a version that FireUpdater does not know." }
exit [int]$isOld
