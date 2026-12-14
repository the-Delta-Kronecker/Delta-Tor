# DeltaTor

<p align="center">
  <a href="https://codeberg.org/Delta-Kronecker/Delta-Tor/releases/download/v2.3.9/deltator-android-v2.3.9.apk">
    <img src="https://github.com/user-attachments/assets/7b09e047-93d6-42c4-a0e8-78a328199b2c" width="460" />
  </a>
</p>

<p align="center">
  <a href="https://codeberg.org/Delta-Kronecker/Delta-Tor/releases/download/v2.3.9/deltator-windows-x64-v2.3.9.zip">
    <img src="https://github.com/user-attachments/assets/320e3823-3525-40f0-9bea-6075790738bc" width="460" />  
  </a>
</p>

DeltaTor is a free Tor client for Android and Windows built on one idea: **connecting should
just work, and it should be fast — even on networks that try to block Tor.** Instead of
gambling on a single bridge, it races several connection methods at the same time, it
remembers which bridges actually worked for you, and it runs a speed-tuned Tor core with
multi-path streams.

No account, no registration, no setup: install, tap the ring, you are on Tor.

## What you get

### A connect that actually happens

- **Parallel racing** — up to four full Tor clients start at once, each on its own ports
  with its own bridges: direct (`vanilla`), `obfs4`, `webtunnel`, and a fourth over *the
  bridges that already worked for you*. The first one to reach a working circuit wins, the
  rest are stopped, and the VPN is brought up on the winner. You watch the race live,
  per runner, in the notification.
- **Memory bridges** — every bridge that survived a real connection is stored per
  transport, together with per-bridge success counts, and raced again on the next connect.
  The app gets faster at connecting *on your network*, not in general. A fresh install is
  seeded with a shared list of known-good bridges, so even the very first connect benefits.
- **Big-list modes when the network is hostile** — **Fresh** fires all six 72-hour
  collector bridge lists at once; **Combined** (the default) races every cached list
  together. Bridge order is reshuffled on every attempt, so a bad bridge never poisons two
  connects in a row.
- **Failure never dead-ends** — if a connect fails, the app retries once automatically
  with a conservative fallback configuration; a stalled racer is dropped by a timeout, and
  the next recovery reuses what the last one learned. After a network drop the tunnel is
  recovered in place instead of reconnecting from zero.

### A faster Tor core

The bundled Tor is the [AhmadGolbooee/tor](https://github.com/AhmadGolbooee/tor) fork,
built for speed rather than parity with stock defaults:

- **Conflux multi-path streams** — traffic flows over linked multi-leg circuits; the fork
  exposes knobs stock Tor has no equivalent for (set count, legs per set, RTT-ranked set
  selection), so streams ride the fastest combinations instead of a single path.
- **Bootstrap tuning** — padding off, microdescriptors, zero initial consensus-download
  delays, early directory fetch, more parallel bootstrap tries, and a fixed circuit-build
  timeout instead of Tor's slow self-learning. The directory consensus — normally the
  slowest part of a cold connect — is fetched the moment Tor starts.
- **Circuit economics** — more entry guards and pending circuits, longer circuit reuse,
  and stream timeouts tuned so a slow circuit is abandoned instead of stalling a page.

The stock-like conservative template stays on hand: the automatic failure retry falls back
to it (with Conflux off), and every value is editable in the in-app torrc template editor.

### Eleven ways to connect

`auto` (the race — recommended) · `vanilla` · `obfs4` · `webtunnel` · `snowflake` ·
`dnstt` (DNS-tunneling transport) · `meek_lite` (domain-fronted transport) · `fresh` ·
`combined` · `direct` (no bridge at all) · `custom` (paste your own bridge lines).

**AUTO RACERS** decides which transports take part in `auto` — drop `webtunnel` on a
network without IPv6, for example. At least one stays ticked; the memory runner joins by
itself once it has proven bridges, and **RUN MEMORY** can turn the memory twin off for a
single-transport connect. If a race ends with nothing working and Snowflake was not among
the racers, the app offers to enable it in one tap — Snowflake is often the one transport
that still gets through on heavily filtered networks.

### Everything else

- **Exit country, live** — pick any countries; the app steers even *existing* circuits
  over the control port, so you can change country without reconnecting, and it verifies
  the real exit IP afterwards and shows the country and address.
- **Proxy chain over VPN Gate** — add a second hop: Tor → SSTP → a public VPN Gate server
  → internet, with a country-sorted server list, live latency tests of every server, and
  automatic fallback to the next best server — never to a dead connection.
- **Split tunneling** — per installed app: through the tunnel, or bypass.
- **Proxy-only mode** — no VPN interface: Tor runs and any SOCKS5-capable app points at
  the endpoint shown on screen.
- **Bridges under your control** — lists refresh daily from
  [center2055/OnionHop-Bridges-Collector](https://github.com/center2055/OnionHop-Bridges-Collector)
  with a bundled offline copy, per-mode bridge stats, and a zip export of the working
  list to move a known-good setup to another device.
- **Update notice, no self-install** — checks GitHub for a new release and opens the
  release page in your browser when there is one. DeltaTor never downloads or installs
  APKs itself: the browser does the download and Android's installer does the install,
  each with its own visible permission prompt.
- **Stays out of your way** — live up/down speed and totals in the notification (even
  with the app swiped away, with disconnect actions right in the notification), a
  per-transport log viewer with filters on Android (Windows writes the same categories
  to daily files under `logs/`), and a startup language picker (English,
  Russian or Persian) that the first-run, Tun-mode and proxy-chain notices follow.
- **A Windows twin that installs like anything else** — the same app, same race engine, same
  memory and settings, with system-proxy and full-tunnel modes and a tray icon: `setup.exe`
  beside the app, a desktop shortcut, an entry in *Installed apps*, and the portable folder
  right there if you would rather install nothing.
- **No accounts, no analytics, no telemetry, no automatic crash reporting** on the main builds.
  If a connection fails, the app offers to hand you a log archive to send to the maintainer, and
  only you can send it.

## Install

Grab the asset you need from the
[releases page](https://codeberg.org/Delta-Kronecker/Delta-Tor/releases).

| Asset | Use it on | Size |
|---|---|---|
| `deltator-vX.Y.Z-arm64-v8a.apk` | almost every phone and tablet made in the last decade | ~22 MB |
| `deltator-vX.Y.Z-armeabi-v7a.apk` | 32-bit ARM devices | ~22 MB |
| `deltator-vX.Y.Z-universal.apk` | anything else, carries every ABI | ~38 MB |
| `deltator-vX.Y.Z-windows-x64.zip` | Windows 10/11 on 64-bit Intel/AMD — installer + portable payload | ~90 MB |

Requirements: Android 7.0 (API 24) or newer, or 64-bit Windows 10/11. The Windows zip
needs no .NET install — the runtime is bundled inside it. `x86` Android payloads
only contain the tunnel component, so the app is meant for real ARM devices, not emulators.

### Installing on Windows

Extract the zip and run **`setup.exe`** from the extracted folder:

```
deltator-vX.Y.Z-windows-x64/
  setup.exe
  deltator/          <- the app, including the Tor bundle and the .NET runtime
```

`setup.exe` asks for an install folder (default `%LOCALAPPDATA%\Programs\DeltaTor`, yours to
change), offers a desktop shortcut, and ends by launching the app. Uninstalling is the usual
*Settings → Apps → Installed apps → DeltaTor*.

#### Where the files go

An installed copy keeps two folders apart, so uninstalling can offer to keep your settings and
an upgrade can replace the program wholesale.

**The program** — `%LOCALAPPDATA%\Programs\DeltaTor` (or wherever you pointed the installer):

```
DeltaTor.exe                  the launcher
hostfxr.dll, coreclr.dll,     the self-contained .NET runtime: it must stay at
System.*.dll, ...             the root, the host loads it before any app code runs
data\
  DeltaTor.Core.dll,          the app's own assemblies
  DeltaTor.Native.dll,
  Se7enTun.dll, wintun.dll
  Resources\tun2socks\        the Wintun data plane (tun2socks.exe)
  vendor\tor-expert-bundle-*  Tor: tor.exe, lyrebird.exe, geoip
  bridges\, geoip\, flags\    bundled fallbacks and country flags
  DeltaTor.ico                the icon the shortcuts and the tray use
  torrc-default               the shipped torrc template
```

**Your data** — `%LOCALAPPDATA%\DeltaTor`, alongside the program rather than inside it:

```
install.ini            the record: which folder the app was installed into
prefs.json             your settings (language, mode, transports, exit countries)
bridge-memory.json     the bridges that worked on your network, with counts
bridges\               the downloaded bridge list cache (refreshed daily)
tor\                   Tor's own state per runner (consensus, guards)
proxy_chain.json       the VPN Gate server pool
torrc.template         your edited torrc, if you changed it
tor_last.torrc         the torrc written for the last connect
logs\                  recorded connection logs, only while recording is on
cache\exports\         log-archive zips you generated
install-state.json, crash-pending.txt, tunlog.txt
```

`install.ini` is what links the two: the app reads it, recognises the folder it is running
from, and keeps state in `%LOCALAPPDATA%\DeltaTor` rather than next to the exe. Deleting that
file by hand makes the app behave like the portable copy below. Uninstalling always removes
`install.ini`, and asks before deleting the rest.

On its first run DeltaTor offers to pin itself to the taskbar, and Windows shows its own
confirmation dialog when you accept. That is the only route Windows still allows: since
Windows 10 1607 the shell refuses pin requests from any process but itself, and Microsoft's
guidance is explicit that the **app** — never its installer — must make the call. Measured on
Windows 11 (build 26300): the shell's `TaskbarPin` verb reports success while pinning nothing
and merely launching the app, and a `.lnk` dropped into the User Pinned folder is ignored. The
installer's part is the AppUserModelID it stamps on the shortcut, which is the identity the app
adopts at startup — without that match Windows denies the request silently. Decline once and
the offer does not come back.

The installer is per-user and does **not** ask for administrator rights (the app asks for
elevation itself when it needs them, for the full-tunnel adapter). `setup.exe` needs its
`deltator` folder beside it: it copies the app rather than containing it, which is why it is a
few megabytes. On first launch an already-installed older copy is upgraded in place.

**Rather not install anything?** The `deltator` folder next to `setup.exe` *is* the portable
app: run `deltator\DeltaTor.exe` directly (or copy that folder anywhere). It writes nothing
outside itself — no `%LOCALAPPDATA%\DeltaTor` at all, so settings, caches and logs all land in
its own `data\` folder beside the exe. Move or back up that whole folder and the app travels
with it, settings included. Upgrading in place is supported: state an older build left next to
the exe is copied into `data/` on first launch. Full-tunnel mode asks Windows for
administrator rights when it starts (the route table and the TUN adapter need them); the other
modes run without elevation.

An install that used either older layout — state next to the exe, or the pre-portable
`%APPDATA%\DeltaTor` / `%LOCALAPPDATA%\DeltaTor` one — keeps its settings: that state is
copied into the current location on first launch.

## Using the app (Android)

- **The ring** is the whole interface: tap to connect, tap again to reconnect. Everything
  else lives behind the hamburger drawer.
- **Notification** shows live down/up speed and running totals, plus disconnect actions —
  including a chain-aware disconnect when a proxy chain is running.
- **Stop vs disconnect**: *Stop VPN* tears the tunnel down but keeps Tor warm, so the next
  connect skips the slow parts; *Disconnect* ends the session and the next connect is a
  fresh race.
- **ADVANCED** holds the connection mode dropdown, the AUTO RACERS list, custom bridge
  input, exit countries, per-mode bridge stats with the zip export, the torrc template
  editor, and the connection log with per-transport filters.
- **Drawer** holds the location picker, the connection mode (VPN / proxy-only), split
  tunneling and the rest.

## Windows

The Windows client is the same app — same race engine, same memory runner, same settings —
ported to .NET 8 / WinForms, shipped as an installer with the portable folder inside it:

- **Full tunnel** (default) — the whole machine routes through Tor over a TUN adapter, with
  bypass routes for Tor's own traffic so the tunnel never loops into itself. Asks for elevation.
- **System proxy** — Tor runs and the system points at it; the lighter option that carries only
  apps using the Windows system proxy, and needs no elevation.
- **Proxy chain over VPN Gate** — the same second hop as on Android: Tor → SSTP → a public
  VPN Gate server, with the country-sorted server sheet, live per-server latency tests and
  automatic fallback. Runs on its own Wintun adapter; asks for elevation.
- **DNS through Tor** — in every mode that captures or redirects traffic (system proxy, full
  tunnel, proxy chain) each adapter's resolver is pointed at Tor's own `DNSPort` through a
  loopback relay on port 53, so no query ever goes to the ISP or a public resolver. It is
  always on, with no setting; "No VPN and System Proxy" is the deliberate exception, since its
  whole point is to leave the machine untouched.
- **Tray icon** with live state, actions and update notices; minimize-to-tray.
- **Known limitation:** Snowflake does not work through the Windows full tunnel (its
  STUN/DTLS peers cannot be bypassed reliably); use system-proxy mode for Snowflake.

## Technical notes

Everything below is implementation detail; none of it is needed to use the app.

### How the race works

On connect, up to four Tor clients start in parallel, each on its own port and data
directory with its own `torrc`:

| Runner | Pluggable transport | Bridges |
|---|---|---|
| `vanilla` | none | direct bridges |
| `obfs4` | lyrebird | obfs4 bridges |
| `webtunnel` | lyrebird | webtunnel bridges |
| `memory` | inherited per bridge | the bridges that worked last time |

The first runner to bootstrap to 100% wins, the others are stopped, and the VPN is brought
up on the winner. `fresh` and `combined` are the same machinery with bigger lists: fresh
is all six 72-hour collector lists at once, combined is every cached list except fresh.

### The memory runner

`memory` has no list of its own. Whenever a runner proves a bridge (win or loss — every
bridge a runner provened, including in races it lost, is kept), it is stored per transport
with a success count, in a bounded pool (300 per transport; runners draw 150 lines,
memory takes the newest fifty unshuffled, and re-proven bridges move to the front). The
next connect starts a runner over exactly those bridges. A brand-new install has an empty
pool; its first connect fills one through the first-run network check (see below).
`RUN MEMORY` turns the memory twin off for single-transport connects.

### The first-run network check

A brand-new install has an empty memory pool, so its first connect grinds through whatever
the collector published that day and pays the same timeout again for every bridge that fails
along the way. So the first connect is preceded, once per install, by a network check: it
races the normal plan four times in a row and stops each round as soon as a bridge has
actually proven itself — the bridge-descriptor line in Tor's log, not the bootstrap
percentage, since stopping on the percentage alone can leave the pool as empty as it started.
Whatever a round proved is banked by the race's own exit path, so the connect the user is
then waiting for starts with those bridges in front of the list.

It runs on an install whose first-run notice has not been shown yet and never on an update,
and the decision is frozen at launch before any UI can set that flag. The rounds are counted
on disk, so an app closed mid-check resumes on the next launch rather than starting over.
The screen says `CHECKING NETWORK` with `ROUND n OF 4` while it runs, so it never reads as a
connect that keeps failing and restarting.

### The Tor fork

The core is built from [AhmadGolbooee/tor](https://github.com/AhmadGolbooee/tor).
Beyond stock Tor it carries the Conflux management surface — `ConfluxEnabled`,
`ConfluxClientUX`, `ConfluxNumSets`, `ConfluxNumLinkedSets`, `ConfluxNumLegs`,
`ConfluxSetSelection`, `ConfluxSetRttPct` as real torrc options — which the shipped
template uses to keep 32 prebuilt sets of 2 legs each and to pick sets by best RTT. The
speed template also zeroes the bootstrap download delays, fetches directory info early,
raises guards and pending circuits, disables padding and switches to microdescriptors. A
conservative error-fallback template (Conflux off, longer timeouts) is applied
automatically when a connect fails, and every value is editable in the app's torrc
template editor.

### Bridge sources

Lists come from the collector repo and resolve in this order: the cached list on the
device, then the copy bundled inside the APK, then the network. `webtunnel` is assembled
from `webtunnel.txt` and `webtunnel_ipv6.txt`, merged by fingerprint and alternating so
both sources survive the per-runner line cap; a republished bridge with a newer `ver=`
replaces its older twin in place, because a stale webtunnel protocol version fails the
handshake. Bridge counts shown in the app are distinct bridges, not file lines.

### Why exit-country pinning actually works

Three settings, all required together: `StrictNodes 0` (with `1`, Tor refuses every circuit
not exiting through the selected nodes and bootstrap stalls at 50%; with `0` the list is a
strong preference that always allows a circuit to complete); a generated geoip database
(the bundled core ships none — it is built on demand from the APK's own range table, for
the selected countries only, as both `geoip` and `geoip6`); and a circuit-build timeout
that is long enough for country-pinned circuits to finish (the stock-style 20 s timeout
abandoned them). Once bootstrapped, exit countries are re-applied live over the control
port, steering existing circuits without a reconnect.

### The proxy chain engine

Every server probe is a full SSTP negotiation — TCP to Tor's SOCKS bridge, TLS, the SSTP
HTTP request, LCP, auth, IPCP — never a bare TCP connect, because a port that answers but
refuses the hub is not a working server. The chain's live delay is measured with a real
HTTP request bound to the chain's own VPN network. The host list updates itself once a
day in the background, direct first and from behind Tor if the direct route is censored;
opening the sheet with an empty list triggers a fetch, with a retry line if both routes
fail.

### What is inside the apps

On Android, `libtor` is the fork core fetched at build time per ABI from the
[AhmadGolbooee/tor](https://github.com/AhmadGolbooee/tor) releases and verified against
the digest the release publishes (`Android/fetch-tor.sh`). The fork packages a *shared
library* named `libtor.so` (no entry point) alongside the runnable `tor` program; the app
execs the file `nativeLibraryDir/libtor.so` directly, so the script installs the runnable
`tor` under that name and fails the build if the installed file is not executable. The same
release's default `torrc` becomes the app's template, with the options the shipped core does
not implement dropped at connect time — the fork's own torrc ships `HardwareAcceleration`,
which the core rejects as fatal, so the app asks the core for its real option list
(`--list-torrc-options`, `TorCoreOptions`) and prunes the template to it. `libobfs4proxy`
(lyrebird) ships as a committed binary, and `hev-socks5-tunnel` (tun2socks) is compiled into
the APK with the NDK — no external Tor install, no companion app. On Windows, both platforms
run the same fork core: the `tor-windows-x86_64` build from the same releases overlays the
pinned official Tor Expert Bundle (which still provides lyrebird and the bundle layout),
verified against the digest the release publishes; `wintun.dll` comes from wintun.net. All of
it is fetched and SHA-256 verified at build time, never committed, and `hev-socks5-tunnel.dll`
is built in CI from the same vendored sources with MinGW. The app's own traffic is excluded
from its tunnel on both platforms (`addDisallowedApplication` on Android, per-destination
`/32` bypass routes on Windows).

### Building

Everything is built by Gradle and the NDK from `Android/`; the toolchain is pinned in the
build files (`compileSdk 36`, `ndk 29.0.14206865`, JDK 17).

```bash
bash Android/fetch-tor.sh                      # fetch the runnable tor core + default torrc per ABI (verified)
./Android/gradlew -p Android assembleDebug     # per-ABI debug APKs
./Android/gradlew -p Android assembleRelease   # signed per-ABI release APKs + universal
```

Native code lives in `Android/app/src/main/cpp`: `hev-socks5-tunnel` is vendored and built
with `ndk-build`; `Application.mk` sets `APP_ABI := arm64-v8a armeabi-v7a x86 x86_64`.

Release signing reads the keystore from `ANDROID_KEYSTORE_FILE` plus the
`ANDROID_KEYSTORE_PASSWORD`, `ANDROID_KEY_PASSWORD`, `ANDROID_KEY_ALIAS` and
`ANDROID_KEYSTORE_STORE_TYPE` environment variables. For a local build, drop an ignored
`keystore.properties` at the Gradle root (`Android/keystore.properties`). Never commit a
keystore.

The Windows app builds with the .NET SDK 8 after the binaries and the native tunnel DLL
exist:

```powershell
./Windows/fetch-binaries.ps1              # official bundle + fork core + wintun, verified
bash Windows/native/build-hev.sh          # from an MSYS2 shell: builds hev-socks5-tunnel.dll
dotnet build Windows/DeltaTor.sln -c Release
```

The release layout — `setup.exe` beside the `deltator/` payload, plus the portable zip of that
same tree — comes from one script, so CI and a local build cannot disagree about it:

```powershell
./Windows/installer/build-installer.ps1   # needs Inno Setup 6 (winget install JRSoftware.InnoSetup)
```

It publishes the app, stages the payload, checks the layout (the runtime at the root, the app
and its data under `data/`, the Tor bundle present) and calls ISCC. `-SkipPublish` reuses an
existing publish output, `-SignPfx <file>` signs `setup.exe` and its uninstaller.

### Signing the Windows build

Windows shows an "Unknown Publisher" prompt for any binary it cannot attribute. Clearing that
needs an **Authenticode** signature from a certificate authority Windows trusts; a self-signed
certificate does not help (Windows treats it as unknown, and can block installation outright).

The repository currently ships a **release with no signature**, and the workflow is built for
that on purpose: without the certificate secrets it compiles, packages, publishes, and writes a
`SHA256SUMS.txt` beside the downloads so users can verify what they got. The moment the secrets
exist it signs, and fails closed if the signature is missing or does not match the pinned
certificate.

```powershell
# What CI does when a certificate is configured:
./Windows/installer/build-installer.ps1 -SkipPublish -SignPfx signing.pfx -SignPassword $env:WINDOWS_CERT_PASSWORD
```

Secrets to set for signing: `WINDOWS_CERT_BASE64` (the .pfx, base64) and
`WINDOWS_CERT_PASSWORD`. The signer certificate's SHA-256 is pinned in
`Windows/release-signing-cert.sha256`, and the first signing run prints the digest to fill in.
Never commit the pfx.

**The free option for an open-source project:** [SignPath
Foundation](https://signpath.org/) issues a real (OV-level) certificate to qualifying OSS
projects at no cost — Microsoft's [code signing
options](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/code-signing-options)
lists it as the route for open source. The certificate is issued in the foundation's name, so
they are the publisher Windows reports, and the private key stays on their HSM rather than in a
secret here. Applications are made at [signpath.org/apply](https://signpath.org/apply) with the
repository and download page; the project needs an OSI-approved licence (this one is MIT),
active maintenance, and an existing release — all of which apply. The alternative, Azure
Artifact Signing, is around $10/month and available only to organisations in the USA, Canada,
the EU and the UK.

### CI

The workflows live in `.forgejo/workflows/` and run on [Codeberg](https://codeberg.org)'s
Forgejo Actions. **Nothing runs on push** — every workflow is manual
(*Actions → the workflow → Run workflow*), so a build is always something a person asked for.

| Workflow | Does |
|---|---|
| `android-build.yml` | debug APK + native symbols as run artifacts |
| `windows-build.yml` | Windows portable app + zip + symbols as run artifacts (Linux runner, cross-compiled) |
| `release.yml` | build a tag's signed APKs, verify the signer against the pinned certificate, optionally publish a Codeberg release |
| `windows-release.yml` | build a tag's portable Windows app on Linux; optional `setup.exe` job on a Windows runner; optionally publish a Codeberg release |

Two things differ from a GitHub runner, and both are in the workflows' comments:

- **Codeberg hosts only Linux runners** (`codeberg-tiny/small/medium`, amd64, capped at
  10 minutes / 8 GB, and no Android SDK in the image). The Android workflows therefore install
  the command-line tools, platform, build-tools and NDK themselves, and a Gradle + NDK build
  sits close to the 10-minute ceiling.
- **Windows builds on Linux too**, via `EnableWindowsTargeting`: .NET cross-compiles the
  `win-x64` app from Linux, and the workflows run on the `pwsh-*` image (the act image plus
  PowerShell, which the act image itself does not carry). That produces the portable app and
  its zip. The only piece that genuinely needs Windows is `setup.exe`, because **Inno Setup has
  no Linux build** — so it is an optional second job behind `with_installer`, needing a
  self-hosted Windows runner (`self-hosted,windows`, with the .NET 8 SDK and Inno Setup 6).
  Without it a release still ships the portable build, which is the whole app.

**The workflows create and move the tag.** Dispatch a release workflow with a version in the
`tag` input (`v2.3.10`): the tag is created at the commit the run builds, or, if it already
exists somewhere else, **moved** to that commit — so re-dispatching a version rebuilds the
current code. Publishing is gated behind a `publish` input that defaults to off, so a run can
create the tag, build and verify without anything becoming public.

One caveat: this repository's tag protection rule for `v*` must allowlist the account the
workflow runs as. Forgejo checks only that allowlist (no token or permission bypasses it), and
the workflow fails with a message naming the setting if the account is missing.

### Privacy

- No account, no analytics, no telemetry, no crash reporting on the main builds.
- The only outbound requests are the bridge list download, the VPN Gate host list, the
  update check, and a single one-time request per installation used to count installs.
- All traffic goes through Tor once the tunnel is up; the app's own requests (bridges,
  updates, host list) go direct, never through the tunnel.

## License

DeltaTor is licensed under the **MIT License** — see [`LICENSE`](LICENSE).

Third-party components keep their own licenses: Tor and lyrebird are BSD 3-Clause,
`hev-socks5-tunnel` is MIT, and the exact terms of every vendored component are in its own
`LICENSE` file.
