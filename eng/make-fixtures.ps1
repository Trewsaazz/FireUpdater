<#
.SYNOPSIS
    Builds the test databases in tests/fixtures with real Firebird 1.5, 2.0 and 2.1 engines.

.DESCRIPTION
    FireUpdater does not ship all of those engines, so the databases are checked in. Run this by hand after editing
    tests/fixtures/sql; it is not part of the build. Tests make their 2.5 and newer databases themselves.

.PARAMETER Only
    Names of 1.5 and 2.0 fixtures to build, such as accents. Everything when left out.
#>
param([string[]] $Only)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$root = Split-Path -Parent $PSScriptRoot
$fixtures = Join-Path $root 'tests/fixtures'
$downloads = Join-Path $root 'third_party/download'
$sourceforge = 'https://downloads.sourceforge.net/project/firebird/firebird-win32'
$work = Join-Path ([IO.Path]::GetTempPath()) "fireupdater-fixtures-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory $work, $downloads -Force | Out-Null

function Get-Kit($url, $sha256, $name) {
    $archive = Join-Path $downloads ([IO.Path]::GetFileName($url))
    if (-not (Test-Path $archive)) { Invoke-WebRequest -Uri $url -OutFile $archive -UseBasicParsing -UserAgent 'curl/8' }
    $hash = (Get-FileHash $archive -Algorithm SHA256).Hash
    if ($hash -ne $sha256) { throw "SHA-256 mismatch for ${url}: got $hash" }
    Expand-Archive $archive -DestinationPath (Join-Path $work $name)
    Join-Path $work $name
}

function New-Engine($version, $release, $build, $embedSha, $fullSha, $suffix = '') {
    $dir = Get-Kit "$sourceforge/$release/Firebird-$build`_embed$suffix.zip" $embedSha "$version-embed"
    $full = Get-Kit "$sourceforge/$release/Firebird-$build$suffix.zip" $fullSha "$version-full"
    Copy-Item (Join-Path $full 'bin/isql.exe') $dir
    Copy-Item (Join-Path $dir 'fbembed.dll') (Join-Path $dir 'fbclient.dll')
    @{ Dir = $dir; Full = $full }
}

function New-Fixture($engine, $sql, $output) {
    $text = [IO.File]::ReadAllText((Join-Path $fixtures "sql/$sql.sql"))
    $dialect = if ($text -match '(?m)^-- dialect: 1') { 1 } else { 3 }
    $names = if ($text -match '(?m)^-- names: none') { 'none' } else { 'win1252' }
    $database = Join-Path $work $output
    $script = Join-Path $work "$output.sql"
    $create = "set sql dialect $dialect;`nset names $names;`ncreate database '$database' user 'SYSDBA' password 'masterkey' page_size 2048 default character set win1252;`n"
    [IO.File]::WriteAllText($script, $create + $text, [Text.Encoding]::GetEncoding(1252))
    $bail = if ($engine -ne $fb15) { '-bail' } # 1.5 does not know it, but ends with an error too
    # Windows PowerShell turns a native program's stderr into errors, which 'Stop' would throw before the exit code is read.
    $log = & { $ErrorActionPreference = 'Continue'; & (Join-Path $engine.Dir 'isql.exe') -q @bail -i $script 2>&1 | ForEach-Object { "$_" } }
    if ($LASTEXITCODE -ne 0) { throw "$output failed:`n$($log -join "`n")" }
    Copy-Item $database (Join-Path $fixtures $output) -Force
    Write-Host "wrote tests/fixtures/$output"
}

try {
    if (-not $Only -or 'old' -in $Only) {
        $fb15 = New-Engine '1.5' '1.5.6-Release' '1.5.6.5026-0' '540F6EDE8EE625AFDB547BB6515ED7328A3FA87CB6769A4ECBFEC41C54032BE7' '4B718A918AF7C65FF08A69B38A720200397221B856B5C2517D509B08A62AD16F' '_win32'
        New-Fixture $fb15 'old' 'fb15-old.fdb'
    }
    $fb20 = New-Engine '2.0' '2.0.7-Release' '2.0.7.13318-0' '240B0E99A80ABC7AC84C659621398A757F42639B078A28A0E16D50DF9AB7A2A8' 'D799E930B1D658BBEB048933EC4E55F5AE808B3B094A50E5D636DD5216C8940A'
    foreach ($name in 'clean', 'charset', 'accents', 'longnames', 'udf', 'reserved', 'nulls', 'dialect1' | Where-Object { -not $Only -or $_ -in $Only }) { New-Fixture $fb20 $name "fb20-$name.fdb" }

    if ($Only) { return }
    $fb21 = New-Engine '2.1' '2.1.7-Release' '2.1.7.18553-0_Win32' '136CDD570EFD3D735D34392729397D1249D82D5F8D650BA543EFB937E58510A2' '1E9AE43B343F6BE7A63BA9E1C2F7B57881BBDBAA185AD629AE17EF5BD60EE7A6'
    New-Fixture $fb21 'clean' 'fb21-clean.fdb'
    # Firebird's own sample database: the only fixture with array columns, which isql cannot fill.
    Copy-Item (Join-Path $fb21.Full 'examples/empbuild/EMPLOYEE.FDB') (Join-Path $fixtures 'fb21-employee.fdb') -Force
}
finally {
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
