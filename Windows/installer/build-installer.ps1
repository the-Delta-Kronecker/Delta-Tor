<#
.SYNOPSIS
    Stage DeltaTor and build the Windows installer (setup.exe).

.DESCRIPTION
    Produces the release layout, which is what a user downloads and extracts:

        dist/release/deltator-vX.Y.Z-windows-x64/
            setup.exe
            deltator/                 <- the app, exactly as it ships
                DeltaTor.exe
                <the self-contained .NET runtime>
                data/             <- app assemblies, Tor bundle, assets, Wintun plane
        dist/release/deltator-vX.Y.Z-windows-x64.zip

    Steps:

      1. dotnet publish (self-contained: a user installs no .NET).
      2. The portable staging this repo has always done, unchanged: the runtime
         and the apphost stay at the root of deltator/, everything the app owns
         moves under deltator/data/ (Program.PrepareAppDirectory points the app
         there), and the fetched Tor bundle lands in deltator/data/vendor.
      3. ISCC compiles setup.exe beside that folder. setup.exe compiles none of
         it in - every [Files] entry is "external" - so it stays a few MB.

    Requires: .NET SDK 8, Inno Setup 6 (ISCC.exe), and the fetched binaries from
    Windows/fetch-binaries.ps1 (pass -SkipPublish to reuse an existing publish
    output, and -SkipFetch to skip the fetch check).

.PARAMETER Version
    Version stamped into the exe and the installer. Defaults to Windows/VERSION.

.PARAMETER SkipPublish
    Reuse the existing publish output instead of running dotnet publish.

.PARAMETER SkipFetch
    Do not fail when Windows/vendor or Windows/libs/se7entun is missing.

.PARAMETER SignToolCommand
    Passed to ISCC as the signtool command line (use $f for the file), signing
    setup.exe and its uninstaller. Empty ships an unsigned installer.

.PARAMETER SignPfx
    A .pfx to sign setup.exe with. Takes precedence over -SignToolCommand:
    the command line is assembled here, so the workflow never has to build one.

.PARAMETER SignPassword
    The .pfx password. Passed in memory to ISCC; never written to disk.

.PARAMETER Tag
    Version tag the release is named after, e.g. v2.1.0. Names the delivered
    folder and zip. Defaults to "v$Version".

.EXAMPLE
    ./Windows/installer/build-installer.ps1
    ./Windows/installer/build-installer.ps1 -SkipPublish -SignPfx signing.pfx
#>
[CmdletBinding()]
param(
    [string]$Version = "",
    [string]$PublishDir = "",
    [switch]$SkipPublish,
    [switch]$SkipFetch,
    [switch]$NoInstaller,
    [string]$SignToolCommand = "",
    [string]$SignPfx = "",
    [string]$SignPassword = "",
    [string]$Tag = ""
)

$ErrorActionPreference = 'Stop'
# $IsWindows is a PowerShell 7 automatic variable; Windows PowerShell 5.1 has no
# such variable, where reading it raises nothing but yields $null -- so the OS is
# decided from $env:OS, which both versions set. 5.1 is Windows by definition.
$IsWindowsOS = ($env:OS -eq 'Windows_NT') -or ($PSVersionTable.PSEdition -eq 'Desktop')
# Not in the param block: Windows PowerShell 5.1 evaluates $PSScriptRoot there as
# empty, which is exactly the bug that breaks Windows/fetch-binaries.ps1 locally.
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$appProj = Join-Path $repo 'Windows\src\DeltaTor.App\DeltaTor.App.csproj'
if (-not $PublishDir) {
    $PublishDir = Join-Path $repo 'Windows\src\DeltaTor.App\bin\Release\net8.0-windows10.0.19041.0\win-x64\publish'
}

if (-not $Version) {
    $Version = (Get-Content (Join-Path $repo 'Windows\VERSION') -Raw).Trim()
}
if ($Version -notmatch '^\d+\.\d+\.\d+') {
    throw "Version '$Version' is not MAJOR.MINOR.PATCH"
}
if (-not $Tag) { $Tag = "v$Version" }

# The [Setup] SignTool directive names a tool that ISCC must also be told about
# (/S<name>=<command>). $q is Inno's own quote character: it survives both the
# ISCC command line and the space-separated SignTool grammar, which is what lets
# a path containing spaces ("Program Files (x86)") work here.
if ($SignPfx) {
    if (-not (Test-Path $SignPfx)) { throw "signing certificate not found: $SignPfx" }
    $signtool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" -ErrorAction SilentlyContinue |
        Sort-Object FullName -Descending | Select-Object -First 1
    if (-not $signtool) { throw "no signtool.exe found under the Windows SDK; cannot sign" }
    $SignPfx = (Resolve-Path $SignPfx).Path
    $SignToolCommand =
        "$($signtool.FullName) sign /f $SignPfx /p $SignPassword /fd SHA256" +
        " /tr http://timestamp.digicert.com /td SHA256 `$f"
    Write-Host "==> signing setup.exe with $($signtool.FullName)"
}

# --- prerequisites -----------------------------------------------------------
if (-not $SkipFetch) {
    foreach ($p in @(
        (Join-Path $repo 'Windows\vendor'),
        (Join-Path $repo 'Windows\libs\se7entun\Se7enTun.dll'))) {
        if (-not (Test-Path $p)) {
            throw "missing $p - run ./Windows/fetch-binaries.ps1 first (or pass -SkipFetch)"
        }
    }
}

# Inno Setup is a Windows program; there is no Linux build of it, so setup.exe
# can only be produced on Windows. Everything else in this script -- publish,
# the payload layout, the layout gates, the portable zip -- is platform-neutral
# and runs on the Linux runners too, which is how the portable build ships from
# Codeberg. Absent ISCC on Linux is not an error: the caller sets -NoInstaller.
$iscc = @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) {
    if ($NoInstaller) {
        Write-Host "==> no ISCC, and -NoInstaller was given: skipping setup.exe (portable zip only)"
    } elseif (-not $IsWindowsOS) {
        throw "ISCC.exe does not exist on Linux. Pass -NoInstaller to build the portable zip only, or run this on Windows to get setup.exe."
    } else {
        throw "ISCC.exe not found. Install Inno Setup 6 (winget install JRSoftware.InnoSetup), or pass -NoInstaller."
    }
}
if ($iscc) { Write-Host "==> ISCC: $iscc" }

# --- 1. publish --------------------------------------------------------------
if ($SkipPublish) {
    Write-Host "==> reusing the existing publish output"
} else {
    Write-Host "==> publishing $Version"
    & dotnet publish $appProj -c Release -r win-x64 --self-contained true --nologo "-p:Version=$Version"
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }
}
if (-not (Test-Path (Join-Path $PublishDir 'DeltaTor.exe'))) {
    throw "no DeltaTor.exe in the publish output at $PublishDir"
}

# --- 2. stage the payload ----------------------------------------------------
$release = Join-Path $repo 'dist\release'
$root = Join-Path $release "deltator-$Tag-windows-x64"
$stage = Join-Path $root 'deltator'
$data = Join-Path $stage 'data'
Write-Host "==> staging $stage"
if (Test-Path $release) { Remove-Item -Recurse -Force $release }
New-Item -ItemType Directory -Force -Path $data | Out-Null

Get-ChildItem -Force $PublishDir | ForEach-Object { Copy-Item -Recurse $_.FullName $stage }

# Our own managed assemblies and every data file move under data/, where
# Program.PrepareAppDirectory points the app. The runtime MUST stay at the root:
# the host resolves it before any app code runs.
$moveToData = @(
    'DeltaTor.Core.dll', 'DeltaTor.Native.dll', 'Se7enTun.dll',
    'DeltaTor.Core.pdb', 'DeltaTor.Native.pdb', 'Se7enTun.pdb',
    'DeltaTor.ico', 'torrc-default', 'wintun.dll', 'ovpn-helper.exe',
    'bridges', 'geoip', 'flags', 'Resources')
foreach ($name in $moveToData) {
    $src = Join-Path $stage $name
    if (Test-Path $src) { Move-Item -Force $src (Join-Path $data $name) }
}

$vendor = Join-Path $repo 'Windows\vendor'
if (Test-Path $vendor) {
    Copy-Item -Recurse $vendor (Join-Path $data 'vendor')
} elseif (-not $SkipFetch) {
    throw "missing $vendor - run ./Windows/fetch-binaries.ps1 first"
}

# The layout is load-bearing: a silent fall back to the old shape only fails on a
# user's machine, so gate it here exactly like the CI workflows do.
$required = @(
    'DeltaTor.exe', 'DeltaTor.dll', 'DeltaTor.deps.json', 'DeltaTor.runtimeconfig.json',
    'hostfxr.dll', 'hostpolicy.dll', 'coreclr.dll', 'System.Private.CoreLib.dll',
    'System.Windows.Forms.dll')
$requiredData = @(
    'DeltaTor.Core.dll', 'DeltaTor.Native.dll', 'Se7enTun.dll', 'wintun.dll',
    'ovpn-helper.exe',
    'Resources\tun2socks\tun2socks.exe', 'Resources\tun2socks\wintun.dll',
    'flags\de.png', 'torrc-default')
foreach ($f in $required) {
    if (-not (Test-Path (Join-Path $stage $f))) { throw "missing from the payload: $f" }
    Write-Host "  ok $f"
}
foreach ($f in $requiredData) {
    if (-not (Test-Path (Join-Path $data $f))) { throw "missing from the payload: data\$f" }
    Write-Host "  ok data\$f"
}
if ((Get-Item (Join-Path $data 'torrc-default')).Length -eq 0) {
    throw "data\torrc-default is empty"
}
# Tor is what the app is for: a payload without it would install and then fail.
if (-not (Test-Path (Join-Path $data 'vendor'))) {
    throw "data\vendor is missing: the Tor bundle was not staged"
}
$stray = @($moveToData | Where-Object { Test-Path (Join-Path $stage $_) })
if ($stray.Count -gt 0) {
    throw "app files left at the payload root: $($stray -join ', ')"
}

# --- 3. the installer --------------------------------------------------------
if ($iscc) {
    Write-Host "==> compiling setup.exe"
    # /O puts setup.exe in the release folder beside the payload. Without it ISCC
    # writes to Windows/installer/Output/, which is not where the layout needs it
    # and is not a path anything downstream looks at.
    $isccArgs = @("/DAppVersion=$Version", "/O$root")
    if ($SignToolCommand) {
        # /D drives the [Setup] SignTool directive; /S defines the tool it names.
        $isccArgs += "/DSignWith=signtool"
        $isccArgs += "/Ssigntool=$SignToolCommand"
    }
    $isccArgs += (Join-Path $PSScriptRoot 'DeltaTor.iss')
    & $iscc @isccArgs
    if ($LASTEXITCODE -ne 0) { throw "ISCC failed ($LASTEXITCODE)" }

    $setup = Join-Path $root 'setup.exe'
    if (-not (Test-Path $setup)) { throw "ISCC reported success but produced no $setup" }
}

# --- 4. the zip a user downloads --------------------------------------------
# Contains the folder above, so extracting cannot scatter the app over whatever
# directory the user happened to be in.
Write-Host "==> writing the release zip"
$zip = Join-Path $release "deltator-$Tag-windows-x64.zip"
Compress-Archive -Path $root -DestinationPath $zip -Force

Write-Host ""
Write-Host "release layout:"
Get-ChildItem $release | ForEach-Object {
    if ($_.PSIsContainer) {
        $n = (Get-ChildItem $_.FullName -Recurse -File | Measure-Object).Count
        Write-Host ("  {0}\  ({1} files)" -f $_.Name, $n)
    } else {
        Write-Host ("  {0}  ({1:N1} MB)" -f $_.Name, ($_.Length / 1MB))
    }
}
$payloadMb = [math]::Round(((Get-ChildItem $stage -Recurse -File |
    Measure-Object Length -Sum).Sum) / 1MB, 1)
Write-Host ""
Write-Host ("zip:       {0:N1} MB (payload: {1} MB)" -f
    ((Get-Item $zip).Length / 1MB), $payloadMb)
if ($setup) {
    Write-Host ("setup.exe: {0:N2} MB" -f ((Get-Item $setup).Length / 1MB))
} else {
    Write-Host "setup.exe: not built (-NoInstaller); the portable zip is complete"
}