<#
.SYNOPSIS
    Installs graphify (the knowledge-graph tool for Claude Code) and registers its Claude Code skill.

.EXAMPLE
    ./eng/setup-graphify.ps1

    Installs the package pinned in eng/graphify/requirements.txt as an isolated uv tool (Python 3.12, fetched by
    uv if missing), then runs graphify install to register the /graphify skill for Claude Code.

.EXAMPLE
    ./eng/setup-graphify.ps1 -Hook

    Also installs graphify's git hooks in this repository, so the graph rebuilds after commits and branch checkouts.

    Needs uv first: winget install astral-sh.uv. Then, inside this repository, run graphify claude install and
    open Claude Code and type /graphify .
#>
param(
    [switch] $Hook
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

if (-not (Get-Command uv -ErrorAction SilentlyContinue)) {
    Write-Host 'uv is not installed. Run: winget install astral-sh.uv'
    Write-Host 'Then open a new terminal and run this script again.'
    exit 1
}

$requirements = Join-Path $PSScriptRoot 'graphify/requirements.txt'
$spec = (Get-Content $requirements |
    Where-Object { $_.Trim() -and -not $_.TrimStart().StartsWith('#') } |
    Select-Object -First 1).Trim()

uv tool install --python 3.12 --upgrade $spec
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
uv tool update-shell

$graphify = Join-Path (uv tool dir --bin).Trim() 'graphify.exe'
if (-not (Test-Path $graphify)) {
    Write-Host "graphify.exe was not found at $graphify"
    exit 1
}

& $graphify install
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

if ($Hook) {
    Push-Location $root
    try { & $graphify hook install } finally { Pop-Location }
}

Write-Host ''
Write-Host 'graphify is installed. Open a new terminal so PATH picks it up, then in the repository run:'
Write-Host '    graphify claude install'
Write-Host 'and in Claude Code type /graphify .'
