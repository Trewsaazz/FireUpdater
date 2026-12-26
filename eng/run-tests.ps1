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
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$env:DOTNET_CLI_TELEMETRY_OPTOUT = $env:TESTINGPLATFORM_TELEMETRY_OPTOUT = '1'
$root = Split-Path -Parent $PSScriptRoot

# The server tests start a real Firebird 2.0. FireUpdater does not ship that version, so only tests need this kit.
$kit = Join-Path $root 'third_party/download/Firebird-2.0.7.13318-0.zip'
if (-not (Test-Path $kit)) {
    New-Item -ItemType Directory -Force (Split-Path $kit) | Out-Null
    Invoke-WebRequest 'https://downloads.sourceforge.net/project/firebird/firebird-win32/2.0.7-Release/Firebird-2.0.7.13318-0.zip' -OutFile $kit -UseBasicParsing -UserAgent 'curl/8'
}
if ((Get-FileHash $kit -Algorithm SHA256).Hash -ne 'D799E930B1D658BBEB048933EC4E55F5AE808B3B094A50E5D636DD5216C8940A') { throw "SHA-256 mismatch for $kit. Delete it and run this again." }

dotnet build (Join-Path $root 'FireUpdater.slnx') -c $Configuration
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
# Each test has its own folder and its own engines, so they can all run side by side.
& (Join-Path $root "tests/FireUpdater.Tests/bin/$Configuration/net10.0/win-x64/FireUpdater.Tests.exe") --parallel all @TestArguments
exit $LASTEXITCODE
