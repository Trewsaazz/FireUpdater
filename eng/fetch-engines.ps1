<#
.SYNOPSIS
    Downloads the official Firebird kits, checks their SHA-256 and assembles the engines FireUpdater ships.

.DESCRIPTION
    Writes third_party/engines/<version>/ for 2.5, 3.0, 4.0 and 5.0: the embedded engine plus gbak, gfix and
    isql, and nothing else from the kit. Of 1.5 and 2.0, which are 32-bit, only what gbak needs. The build runs this once; it does nothing when the engines are
    already there. To move to a new kit, change its Url and Sha256 together.

.EXAMPLE
    ./eng/fetch-engines.ps1
#>
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'download.ps1')

$root = Split-Path -Parent $PSScriptRoot
$engines = Join-Path $root 'third_party/engines'
$downloads = Join-Path $root 'third_party/download'
$github = 'https://github.com/FirebirdSQL/firebird/releases/download'
$sourceforge = 'https://downloads.sourceforge.net/project/firebird/firebird-win32'

# What every 3.0+ kit contributes.
$modern = 'fbclient.dll', 'firebird.msg', 'gbak.exe', 'gfix.exe', 'isql.exe', 'ib_util.dll', 'icu*', 'zlib1.dll',
    'msvcp*.dll', 'msvcr*.dll', 'vcruntime*.dll', 'I*License.txt', 'intl/*', 'tzdata/*',
    'plugins.conf', 'plugins/engine*.dll', 'plugins/srp.dll', 'plugins/legacy_*.dll', 'plugins/chacha.dll',
    'plugins/udr_engine.*', 'plugins/udr/udf_compat.*', 'UDF/*.dll', 'misc/upgrade/v4.0/udf_replace.sql'

$kits = @(
    @{
        Version = '1.5'; Engine = $null
        Parts = @(
            @{
                Url = "$sourceforge/1.5.6-Release/Firebird-1.5.6.5026-0_embed_win32.zip"
                Sha256 = '540F6EDE8EE625AFDB547BB6515ED7328A3FA87CB6769A4ECBFEC41C54032BE7'
                Files = 'fbembed.dll', 'firebird.msg', 'ib_util.dll', 'I*License.txt', 'intl/*'
            }
            @{
                Url = "$sourceforge/1.5.6-Release/Firebird-1.5.6.5026-0_win32.zip"
                Sha256 = '4B718A918AF7C65FF08A69B38A720200397221B856B5C2517D509B08A62AD16F'
                Files = , 'bin/gbak.exe'
            }
        )
    }
    @{
        Version = '2.0'; Engine = $null
        Parts = @(
            @{
                Url = "$sourceforge/2.0.7-Release/Firebird-2.0.7.13318-0_embed.zip"
                Sha256 = '240B0E99A80ABC7AC84C659621398A757F42639B078A28A0E16D50DF9AB7A2A8'
                Files = 'fbembed.dll', 'firebird.msg', 'ib_util.dll', 'icu*', 'msvc*.dll', 'I*License.txt', 'intl/*'
            }
            @{
                Url = "$sourceforge/2.0.7-Release/Firebird-2.0.7.13318-0.zip"
                Sha256 = 'D799E930B1D658BBEB048933EC4E55F5AE808B3B094A50E5D636DD5216C8940A'
                Files = , 'bin/gbak.exe'
            }
        )
    }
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
                Url = "$github/v5.0.5/Firebird-5.0.5.2084-0-windows-x64.zip"
                Sha256 = '1CCC6C17906089843982B2073F847B77F76C344523A4ADC2100BF80EDC9C8492'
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
            Save-Download $part.Url $archive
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
        # Remote stays for databases on a server. Legacy_Auth lets the client log in to servers older than 3.0, and some
        # servers insist on one of the others.
        @"
Providers = Remote, $($kit.Engine)
ServerMode = Super
AuthClient = Srp256, Srp, Srp512, Srp384, Srp224, Legacy_Auth
WireCrypt = Enabled
DefaultDbCachePages = 8192
"@ | Set-Content (Join-Path $target 'firebird.conf') -Encoding ascii
        # For building indexes. It does not change how gbak writes rows: see Session.Convert.
        if ($kit.Version -eq '5.0') { "ParallelWorkers = 8`r`nMaxParallelWorkers = 64" | Add-Content (Join-Path $target 'firebird.conf') -Encoding ascii }
    }
    else {
        # The tools load fbclient.dll; giving them the embedded library makes them serverless.
        Copy-Item (Join-Path $target 'fbembed.dll') (Join-Path $target 'fbclient.dll')
        'DefaultDbCachePages = 8192' | Set-Content (Join-Path $target 'firebird.conf') -Encoding ascii
    }
    $wanted | Set-Content $stamp -Encoding ascii
    Write-Host "Firebird $($kit.Version) is ready in third_party/engines/$($kit.Version)"
}

# Goes into the program, which looks whether everything is there before it uses an engine.
$list = foreach ($kit in $kits) {
    foreach ($file in Get-ChildItem (Join-Path $engines $kit.Version) -Recurse -File | Where-Object { $_.Extension -notin '.txt', '.log' -and $_.Name -ne '.complete' }) {
        "$($file.FullName.Substring($engines.Length + 1))|$($file.Length)"
    }
}
$listFile = Join-Path $engines 'files.txt'
if (-not (Test-Path $listFile) -or (Compare-Object @(Get-Content $listFile) $list)) { $list | Set-Content $listFile -Encoding ascii }
