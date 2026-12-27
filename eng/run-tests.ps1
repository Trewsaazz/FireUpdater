<#
.SYNOPSIS
    Builds FireUpdater and runs its tests. Extra arguments go to the test program.

.EXAMPLE
    ./eng/run-tests.ps1
    ./eng/run-tests.ps1 -Configuration Release
    ./eng/run-tests.ps1 --filter-class *ServerTests
#>
param([string]$Configuration = 'Debug', [Parameter(ValueFromRemainingArguments)] [string[]]$TestArguments = @())
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'download.ps1')
$env:DOTNET_CLI_TELEMETRY_OPTOUT = $env:TESTINGPLATFORM_TELEMETRY_OPTOUT = '1'
$root = Split-Path -Parent $PSScriptRoot

# The server tests start a real Firebird 2.0 and 2.1. FireUpdater does not ship those, so only tests need these kits.
$servers = [ordered]@{
    '2.0.7-Release/Firebird-2.0.7.13318-0.zip'       = 'D799E930B1D658BBEB048933EC4E55F5AE808B3B094A50E5D636DD5216C8940A'
    '2.1.7-Release/Firebird-2.1.7.18553-0_Win32.zip' = '1E9AE43B343F6BE7A63BA9E1C2F7B57881BBDBAA185AD629AE17EF5BD60EE7A6'
}
foreach ($server in $servers.GetEnumerator()) {
    $kit = Join-Path $root "third_party/download/$(Split-Path -Leaf $server.Key)"
    if (-not (Test-Path $kit)) { Save-Download "https://downloads.sourceforge.net/project/firebird/firebird-win32/$($server.Key)" $kit }
    if ((Get-FileHash $kit -Algorithm SHA256).Hash -ne $server.Value) { throw "SHA-256 mismatch for $kit. Delete it and run this again." }
}

dotnet build (Join-Path $root 'FireUpdater.slnx') -c $Configuration
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
# Each test has its own folder and its own engines, so they can all run side by side.
& (Join-Path $root "tests/FireUpdater.Tests/bin/$Configuration/net10.0/win-x64/FireUpdater.Tests.exe") --parallel all @TestArguments
exit $LASTEXITCODE
