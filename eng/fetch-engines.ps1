<#
.SYNOPSIS
    Downloads the official Firebird kits, checks their SHA-256 and assembles the engines FireUpdater ships.

.DESCRIPTION
    Writes third_party/engines/<version>/ for 2.5, 3.0, 4.0 and 5.0: the embedded engine plus gbak, gfix and
    isql, and nothing else from the kit. The build runs this once; it does nothing when the engines are
    already there. To move to a new kit, change its Url and Sha256 together.

.EXAMPLE
    ./eng/fetch-engines.ps1
#>
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue' # Windows PowerShell's progress bar slows downloads a lot
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$root = Split-Path -Parent $PSScriptRoot
$engines = Join-Path $root 'third_party/engines'
$downloads = Join-Path $root 'third_party/download'
$github = 'https://github.com/FirebirdSQL/firebird/releases/download'

# What every 3.0+ kit contributes.
$modern = 'fbclient.dll', 'firebird.msg', 'gbak.exe', 'gfix.exe', 'isql.exe', 'ib_util.dll', 'icu*', 'zlib1.dll',
    'msvcp*.dll', 'msvcr*.dll', 'vcruntime*.dll', 'I*License.txt', 'intl/*', 'tzdata/*',
    'plugins.conf', 'plugins/engine*.dll', 'plugins/srp.dll', 'plugins/legacy_*.dll', 'plugins/chacha.dll',
    'plugins/udr_engine.*', 'plugins/udr/udf_compat.*', 'UDF/*.dll', 'misc/upgrade/v4.0/udf_replace.sql'

$kits = @(
    @{
        Version = '2.5'; Engine = $null
        Parts = @(
            @{
                Url = "$github/R2_5_9/Firebird-2.5.9.27139-0_x64_embed.zip"
                Sha256 = '082F2143CA801441A95E2E88D5A06E7E6083D13EF33FCFA8F216EBFA177C71FD'
                Files = 'fbembed.dll', 'firebird.msg', 'ib_util.dll', 'icu*', 'msvc*.dll',
                    'Microsoft.VC80.CRT.manifest', 'I*License.txt', 'intl/*', 'udf/*.dll'
            }
            @{
                Url = "$github/R2_5_9/Firebird-2.5.9.27139-0_x64.zip"
                Sha256 = '707E05BAE8994B06CEC60815A292078DB82D8E75616F4DD514B7E417A3EE2137'
                Files = 'bin/gbak.exe', 'bin/gfix.exe', 'bin/isql.exe'
            }
        )
    }
    @{
        Version = '3.0'; Engine = 'Engine12'
        Parts = @(@{
                Url = "$github/v3.0.14/Firebird-3.0.14.33856-0-x64.zip"
                Sha256 = 'A070BC5633F9FB5AD261D87D19276324679E8EC77AFB03A2BEC056BA7E2D2DAD'
                Files = $modern
            })
    }
    @{
        Version = '4.0'; Engine = 'Engine13'
        Parts = @(@{
                Url = "$github/v4.0.7/Firebird-4.0.7.3271-0-x64.zip"
                Sha256 = 'D1CCBFF156750EA712635DC49B3A1405FD1C9F23A952B018C885E7BA6AF59D06'
                Files = $modern
            })
    }
    @{
        Version = '5.0'; Engine = 'Engine13'
        Parts = @(@{
                Url = "$github/v5.0.4/Firebird-5.0.4.1812-0-windows-x64.zip"
                Sha256 = '01E844FCE4D5F53272A76205DBC3A1BA4B782AB8E8EADCD808CDBCCD9CE13B72'
                Files = $modern
            })
    }
)

New-Item -ItemType Directory -Force $downloads | Out-Null
foreach ($kit in $kits) {
    $target = Join-Path $engines $kit.Version
    # The stamp holds this script's hash, so changing a kit or a file list rebuilds the engines.
    $stamp = Join-Path $target '.complete'
    $wanted = (Get-FileHash $PSCommandPath -Algorithm SHA256).Hash
    if ((Test-Path $stamp) -and (Get-Content $stamp) -eq $wanted) { continue }

    if (Test-Path $target) { Remove-Item $target -Recurse -Force }
    New-Item -ItemType Directory $target | Out-Null

    foreach ($part in $kit.Parts) {
        $archive = Join-Path $downloads ([IO.Path]::GetFileName($part.Url))
        if (-not (Test-Path $archive) -or (Get-FileHash $archive -Algorithm SHA256).Hash -ne $part.Sha256) {
            Write-Host "Downloading $($part.Url)"
            Invoke-WebRequest -Uri $part.Url -OutFile $archive -UseBasicParsing
        }
        $hash = (Get-FileHash $archive -Algorithm SHA256).Hash
        if ($hash -ne $part.Sha256) { throw "SHA-256 mismatch for $($part.Url): expected $($part.Sha256), got $hash" }

        $unpacked = Join-Path $downloads "unpacked-$($kit.Version)"
        if (Test-Path $unpacked) { Remove-Item $unpacked -Recurse -Force }
        Expand-Archive $archive -DestinationPath $unpacked
        foreach ($pattern in $part.Files) {
            foreach ($file in Get-ChildItem (Join-Path $unpacked $pattern) -File -ErrorAction SilentlyContinue) {
                $relative = $file.FullName.Substring((Resolve-Path $unpacked).Path.Length + 1)
                if ($relative.StartsWith('bin\')) { $relative = $relative.Substring(4) }
                $destination = Join-Path $target $relative
                New-Item -ItemType Directory -Force (Split-Path $destination) | Out-Null
                Copy-Item $file.FullName $destination
            }
        }
        Remove-Item $unpacked -Recurse -Force
    }

    if ($kit.Engine) {
        # Local files always use this engine, never a Firebird server that happens to run on the machine.
        # Remote stays for databases on a server. Legacy_Auth lets the client log in to servers older than 3.0.
        @"
Providers = Remote, $($kit.Engine)
ServerMode = Super
AuthClient = Srp256, Srp, Legacy_Auth
WireCrypt = Enabled
DefaultDbCachePages = 8192
"@ | Set-Content (Join-Path $target 'firebird.conf') -Encoding ascii
        if ($kit.Version -eq '5.0') { 'MaxParallelWorkers = 64' | Add-Content (Join-Path $target 'firebird.conf') -Encoding ascii }
    }
    else {
        # gbak, gfix and isql load fbclient.dll; giving them the embedded library makes them serverless.
        Copy-Item (Join-Path $target 'fbembed.dll') (Join-Path $target 'fbclient.dll')
        'DefaultDbCachePages = 8192' | Set-Content (Join-Path $target 'firebird.conf') -Encoding ascii
    }
    $wanted | Set-Content $stamp -Encoding ascii
    Write-Host "Firebird $($kit.Version) is ready in third_party/engines/$($kit.Version)"
}
