# Build the Go OpenVPN helper for the Windows app into Windows/libs/ovpn/.
# The helper is a pure-Go executable (no cgo), so this works on any host with
# the Go toolchain installed, including the Linux CI.
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$core = Join-Path $repo 'ovpn-core'
$outDir = Join-Path $PSScriptRoot 'libs\ovpn'
$out = Join-Path $outDir 'ovpn-helper.exe'

if (-not (Get-Command go -ErrorAction SilentlyContinue)) {
    throw 'go was not found on PATH (needed to build ovpn-helper.exe)'
}

New-Item -ItemType Directory -Force -Path $outDir | Out-Null
Push-Location $core
try {
    $env:CGO_ENABLED = '0'
    $env:GOOS = 'windows'
    $env:GOARCH = 'amd64'
    & go build -trimpath -ldflags '-s -w' -o $out ./cmd/ovpn-helper
    if ($LASTEXITCODE -ne 0) { throw "go build failed with exit code $LASTEXITCODE" }
} finally {
    Pop-Location
}

if (-not (Test-Path $out)) { throw "missing $out after build" }
Write-Host "[build-ovpn] built $out ($((Get-Item $out).Length) bytes)"
