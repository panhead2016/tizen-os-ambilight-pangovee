# Govee BLE output — build notes

First build pass: a third TV-service output that drives a Govee TV backlight
directly over Bluetooth LE from the TV, alongside the existing ESP32 (UDP) and
HyperHDR outputs. The Govee camera is not used; the colours come from the same
`EdgeFrame`s the other outputs consume.

Target hardware: **Govee RGBIC TV Backlight 3S, model H6098** (Dalton's light,
SKU confirmed 2026-12-27), on a Samsung S90F. Screen capture on that TV is
already confirmed working with the stock app ("Screen capture · Working" in
the setup wizard, 2026-12-27), so this fork only adds the output side.

Protocol reference: `teh-hippo/ha-govee-led-ble`, cloned at
`/tmp/ha-govee-led-ble`, revision `955ea5862226a488132e6df7c01a1282c1d14bac`.
Every protocol constant below cites a file/line in that repo. Anything the
reference does not settle is marked **UNVERIFIED** — nothing was invented.

---

## H6098 verdict (read this first)

**ha-govee-led-ble does not list H6098 at all.** There is no `models/h6098/`
package, and a repo-wide search for "H6098" returns nothing — not in the code,
the README, or the docs. The README's TV-backlight list (README.md:50) is:
H6042, H6046, H6053, H605C, H6097, H6099, H6102, H6179, H6181, H6182, H6199,
H66A0, H8604. Models auto-register from `models/<sku>/` packages
(`models/registry.py:13-28`), and BLE names are parsed for SKUs in patterns
like `Govee_H6099_xxxx` (`models/registry.py:30-59`), so an H6098 unit is
expected to advertise with `H6098` in its name (e.g. prefix `Govee_H6098`) —
that expectation is inference from the naming scheme, not a listing.

**Closest listed models: H6099 and H6097**, both sold as "TV Backlight 3 Lite"
(`models/h6099/__init__.py:1`, `models/h6097/__init__.py:1`). Evidence they are
the right family to borrow the *protocol* from:

- Both build on the same shared standard-command blocks
  (`protocol/blocks/standard_commands.ksy`) and the same transport
  (`protocol/transport.py`).
- Their accepted-opcode / multi-sub-command surfaces in their `.ksy` schemas
  are effectively identical (H6099: `models/h6099/h6099.ksy:21-32` for opcodes,
  `:132-153` for the accepted multi sub-commands — video, diy, music, scene,
  static).
- Both declare **14 sections** (`models/h6099/__init__.py:21`,
  `models/h6097/__init__.py:21-26`).

**What is NOT inherited:** H6098's own section count, nominal light count
(H6099 says 50, H6097 says 24 — they already disagree with each other), and its
accepted-opcode set are **UNVERIFIED**. The implementation therefore treats the
H6099/H6097 *frame format* as the working protocol but keeps every per-model
parameter (segment count, advertised-name prefix) in config, defaulting to
the family values. Do not silently treat H6099 parameters as H6098's.

---

## Verified protocol facts (ha-govee-led-ble, rev 955ea58)

### GATT UUIDs — `protocol/transport.py:11-14`

| Role | UUID |
| --- | --- |
| Service | `00010203-0405-0607-0809-0a0b0c0d1910` |
| Write characteristic | `00010203-0405-0607-0809-0a0b0c0d2b11` |
| Read characteristic | `00010203-0405-0607-0809-0a0b0c0d2b10` |
| Encryption characteristic | `00010203-0405-0607-0809-0a0b0c0d2b12` |

The link layer resolves the service plus the READ and WRITE characteristics
(`runtime/link.py:134-140`). H6099's package does not use the encryption
characteristic, and no encryption handshake appears in its command surface.

### Framing — `protocol/transport.py:16-17`, `protocol/blocks/framing.ksy:5-12`

- Every frame is exactly **20 bytes**.
- The last byte is the **XOR of bytes 0–18**.
- Prefixes: `0x33` command, `0xAA` query, `0xAC` bulk, `0xEE` report,
  `0xA1/0xA3/0xA4` uploads.

### Commands — `protocol/blocks/standard_commands.ksy`, writer `protocol/writers/standard_commands.py`

- **Power** (`standard_commands.ksy:9-13`): `[0x33, 0x01, isOn, 0×16, xor]`.
- **Brightness** (`standard_commands.ksy:38-42`): `[0x33, 0x04, percent 0–100, 0×16, xor]`.
- **Static colour** (`standard_commands.ksy:67-82, 100-172`; writer
  `standard_commands.py:47-89`):
  `[0x33, 0x05, 0x15, 0x01, R, G, B, kelvin u16be, previewR, previewG, previewB, segment mask 7 bytes little-endian, xor]`.
  The segment mask is LSB-first with 1-based segments: segment *n* is bit
  *n−1* (`protocol/converters.py:139-148`). Seven mask bytes ⇒ at most 56
  segments addressable per frame.
- The reference runtime's plain/segment colour path calls the writer with
  kelvin 0 and preview (0,0,0) (`runtime/intents/controls.py:63-64, 110-115`).
  The implementation copies that exactly.
- **Whole-device colour:** the dedicated whole-colour sub-command
  `[0x33, 0x05, 0x0d, …]` (`protocol/blocks/whole_colour.ksy:7-13`) is **not**
  in H6099's accepted multi-sub list (video, diy, music, scene, static —
  `models/h6099/h6099.ksy:132-153`). So for the Backlight 3 family,
  whole-device colour = the static route with an all-segments mask. That is
  what the implementation does.
- **Per-segment colour is supported by the protocol family**: H6099's sections
  are written via `send_sections = standard_commands.static_colour`
  (`models/static_colour.py:135`) — one static-colour frame per segment (or
  segment group) with the mask selecting it. The v1 implementation sends one
  frame per EdgeFrame (whole-strip average); per-segment frames are a
  follow-up once H6098's segment layout is confirmed on hardware.
- **GATT writes are without response** (`runtime/link.py:33`,
  `_WRITE_RESPONSE = False`).

### Queries

Prefix `0xAA` + a domain byte (`protocol/blocks/standard_queries.ksy:9-18,
62-107`); power domain `0x01`, `physical_ic_count` domain `0x40`. H6099's
identity query is `physical_ic_count` (`models/h6099/__init__.py:11`). The
implementation does not query in v1 (fire-and-forget writes only).

### Keepalive

**None found.** A search for keepalive / keep-alive / heartbeat over
`runtime/` and `protocol/` returns nothing. Whether the lamp drops an idle
BLE connection on its own is **UNVERIFIED** (`runtime/link.py:38-40` remarks
that in Home Assistant's hold mode "lamps end a quiet link" — suggestive, not
a protocol fact). The output sends a colour frame per captured frame
(~7 fps), so the link is never idle while capture runs.

### H6099 reference parameters (for contrast, NOT H6098 facts)

`models/h6099/__init__.py:1, 11, 17, 21`: "TV Backlight 3 Lite"; identity
query `physical_ic_count`; protocols ("1/1", "2/1"); nominal **50 lights**;
**14 sections**. Accepted opcodes (`models/h6099/h6099.ksy:21-32`): 0x01
power, 0x04 brightness, 0x05 multi, 0x30, 0x31, 0x41, 0x60, 0xa3 gradual,
0xa9, 0xae relative_brightness.

---

## Tizen Bluetooth API (verified against Samsung's TizenFX docs)

Checked live against the official TizenFX API documentation on 2026-12-28.
The service targets Tizen API 6 and the CI compile check (below) is the final
arbiter — and it passes.

- `BluetoothAdapter` (static): `IsBluetoothEnabled`, `StartLeScan()`,
  `StopLeScan()`, event `ScanResultChanged`
  (`AdapterLeScanResultChangedEventArgs` with `DeviceData`, `Result`).
- `BluetoothLeDevice`: `RemoteAddress`; `GetDeviceName(BluetoothLePacketType)`
  with enum members `BluetoothLeAdvertisingPacket` /
  `BluetoothLeScanResponsePacket`. `GattConnect(bool)` is obsolete since
  API 6 — the modern route is `BluetoothGattClient.CreateClient(address)`.
- `BluetoothGattClient`: `CreateClient(string)`, `ConnectAsync(bool)`,
  `DisconnectAsync()`, `GetService(string)` (null if absent), `GetServices()`,
  `WriteValueAsync(BluetoothGattCharacteristic)` → `Task<bool>` (set the
  characteristic's `Value` first), event `ConnectionStateChanged`
  (`IsConnected`, `RemoteAddress`, `Result`).
- `BluetoothGattService.GetCharacteristic(string)`.
  `BluetoothGattCharacteristic.Value` / `Uuid` live on the
  `BluetoothGattAttribute` base; `WriteType` is of enum
  `BluetoothGattWriteType` with members `NoResponse` / `WriteWithResponse`.
- **Privilege:** `http://tizen.org/privilege/bluetooth` is the public
  privilege for the `Tizen.Network.Bluetooth` APIs (Tizen documentation).
  Added to `tv/service/tizen-manifest.xml`; no guessing was needed.

---

## Implementation

### New files

- **`tv/service/GoveeProtocol.cs`** — pure frame builders, no Tizen
  dependencies: the four UUIDs, `Power(bool)`, `Brightness(int)`,
  `StaticColour(r, g, b, ulong segmentMask)`, `AllSegmentsMask(int)`, and the
  XOR checksum. Header comments cite the reference files/lines and warn that
  H6098 is unlisted upstream.
- **`tv/service/GoveeBleOutput.cs`** — the output, mirroring
  `HyperHdrOutput`'s shape:
  - ctor `(GoveeSettings, Action<string,string> log)`; `Start()`;
    `Offer(EdgeFrame)` is a one-slot mailbox that never blocks the capture
    thread; a worker thread owns scan → connect → write.
  - Connect: direct by configured BLE address, or scan (10 s) for an
    advertised name starting with the configured prefix. After connect it
    resolves the Govee service + write characteristic, sets
    `WriteType = NoResponse`, and sends Power(on) + the brightness cap once
    per connection.
  - Reconnect: 1 s → 2 s → 4 s → 5 s (cap) backoff, first failure logged then
    about every 12th — same pattern as HyperHDR. `ReconnectNow()` is called
    from the launcher "start" AppControl, like HyperHDR's.
  - `BuildColourFrames(EdgeFrame)` is the per-segment seam: today it returns
    one entry — the average of all edge samples with
    `AllSegmentsMask(segmentCount)`. Returning one entry per segment group
    there is the only change needed for per-segment colour.
  - `WriteStatus(Utf8JsonWriter)`: enabled / target / deviceName /
    deviceAddress / connected / framesSent / writeErrors / lastError.

### Wiring (existing files changed)

- **`tv/service/OutputConfig.cs`** — new `GoveeSettings` (Enabled=false,
  NamePrefix=`Govee_H6098`, Address="", Brightness=100, SegmentCount=14, each
  range-checked) with `SameAs` / `Copy`, lenient-parsed from the `govee`
  section of `res/ambilight.json` (invalid ⇒ disabled + warning; enabled with
  both address and name prefix empty ⇒ disabled + warning). The strict
  set-outputs/saved-file path does **not** carry govee — like the HyperHDR
  image size, it is preserved from the settings in effect
  (`ParseCommand(json, hyperHdr, govee, out cfg)`; `LoadEffective` passes the
  package's govee settings) and is never written to the saved file, so
  set-outputs can never clobber it.
- **`tv/service/res/ambilight.json`** — disabled-by-default `govee` section
  mirroring the hyperhdr section's style, with comments stating the target
  model and that segmentCount 14 is unverified for H6098.
- **`tv/service/Service_App.cs`** — `volatile GoveeBleOutput _govee`, swapped
  in `ApplyOutputs` via `SameAs` (old output disposed on a background task,
  since Dispose can wait out a scan/connect), `_govee?.Offer(frame)` in
  `OnFrame`, `_govee?.ReconnectNow()` on "start", disposed in `OnTerminate`,
  and included in the `Config` log line.
- **`tv/service/ServiceStatus.cs`** — a `WriteService` overload taking a
  govee writer, written as a top-level `govee` section after `hyperhdr`
  (`{"enabled": false}` when off, via the existing `WriteOutput`). The old
  overloads delegate with no govee writer.
- **`protocol/schemas/service/status.schema.json`** — additive `govee`
  property + `GoveeOutputStatus` definitions (not in `required`, so older
  fixtures stay valid); `packages/protocol/src/generated/types.ts`
  regenerated with `node protocol/scripts/gen.mjs`.
- **`tv/service/tizen-manifest.xml`** — added
  `http://tizen.org/privilege/bluetooth`.
- **Tests** — `.github/tv-service-check/Tests/ServiceTests.csproj` now also
  compiles `GoveeProtocol.cs` (OutputConfig references its segment cap), and
  the two status key-order assertions in `Tests/Program.cs` include `govee`.

ESP32 and HyperHDR behaviour is unchanged.

### Build status (ran 2026-12-28, dotnet SDK 8.0.428 at `~/dotnet/dotnet`)

- `dotnet build .github/tv-service-check/ServiceCheck.csproj -c Release
  -warnaserror:CS0168,CS0219,CS0162` — **succeeded, 0 warnings, 0 errors.**
  This compiles *all* of `tv/service/*.cs` (glob in the csproj) against the
  real **Tizen.NET.API6** reference assemblies (the service's tizen60
  surface), so the Bluetooth API usage above is compile-verified for API 6.
- `dotnet run --project .github/tv-service-check/Tests/ServiceTests.csproj
  -c Release` — **ALL TESTS PASSED** (including the 29 contract samples the
  suite writes for schema validation in CI).
- `node protocol/scripts/gen.mjs` — ran; only `types.ts` changed.
  `protocol/scripts/check.mjs` could **not** be run here (its npm
  dependencies, e.g. ajv, are not installed on this machine); CI runs it.
- The real TV package build (`tv/scripts/make_package.sh`) was **not** run:
  it needs the Tizen SDK / Tizen-Core CLI (`tz pack`) and npm installs for
  the launcher. Nothing here claims otherwise.

---

## Packaging target and delivery route

### What the stock app's distribution actually is

- The repo's `packages/` directory is **npm code only** (`packages/protocol`,
  `packages/ui`) — it is not app distribution.
- Distribution is a **hybrid `.wgt`**: one package, ID `fCAYP0k0uD`, holding
  the web launcher (`tv/ui`) plus the .NET service (`tv/service`)
  (`docs/INSTALL.md` §4). CI (`.github/workflows/tv-package.yml`,
  `tv/scripts/make_package.sh`) builds the service `.tpk`
  (`dotnet build Service.csproj -c Release`, tizen60), zips the launcher as
  `web.wgt`, and joins them with the Tizen-Core CLI:
  `tz pack -t wgt -k <service.tpk> -b web.wgt -o hybrid.wgt`, signed with the
  **Tizen SDK default certificate**. Releases attach
  **`ambilight-tv-v<version>.wgt`** (version from root `package.json`,
  currently 1.6.0) plus `SHA256SUMS-tv.txt`.
- A TV only accepts a certificate bound to its own DUID, so the default-cert
  signature is a placeholder: **the installer re-signs the package for the
  specific TV** at install time (Samsung-account certificate created on first
  install). Never install a launcher-only `.wgt` — same package ID, it would
  replace the hybrid package and remove the service (`docs/INSTALL.md` §4.3).

### The routes an installer offers (Apps2Samsung / TV-Store)

Dalton installed the stock app from **TV-Store, the Apps2Samsung store app
that runs on the TV itself**. Research on 2026-12-28 into the Apps2Samsung
GitHub org (Apps2Samsung, TV-Store, tizen-community-packages,
repository-template repos and docs) found four distinct routes:

1. **Official catalog.** Apps get in by a pull request adding one JSON file,
   `packages/<owner>__<repo>.json`, to `Apps2Samsung/tizen-community-packages`
   (the fork repo already carries its entry template at
   `packaging/apps2samsung/exzos28__tizen-os-ambilight.json`:
   `source: "release"`, asset match `^ambilight-tv-v.*[.]wgt$`, output name
   `TizenOsAmbilight.wgt`). The catalog build validates the file against
   `packages.schema.json`, compiles all entries into signed manifests
   (`repos-build.json` / `repos-sync.json`), virus-scans packages, and pins
   SHA-256 checksums; TV-Store downloads, verifies the hash against the
   signed catalog, re-signs with the user's certificate, and installs.
   Review rules matter for a fork: duplicates of an existing manifest are
   rejected, and "a fork must add something real" (the Govee output is
   exactly that). A fork keeping the upstream package ID is allowed.
2. **Phone-sent custom package ("Custom WGT / TPK").** The Apps2Samsung
   phone/desktop app installs *any* local `.wgt`/`.tpk` with no catalog
   involvement: pick the TV, choose **Custom WGT / TPK**, select the file;
   the app re-signs it with the TV's certificate and installs it over the
   developer connection. On Android this is the Apps2Samsung app itself
   (release notes for v2.7.0: "Install your own .wgt — a 'Custom WGT file'
   option installs a local package straight from the phone"); the iPhone
   build is distributed via SideStore. Requires Developer Mode with the
   TV's Host PC IP set to the phone's IP.
3. **TV-Store browser upload.** With TV-Store armed on the TV, open
   `http://<tv-ip>:8077/upload` from a phone/PC browser on the same network,
   send a `.wgt` or `.tpk`, and press **Install on this TV** on the TV screen
   (TV-Store `docs/browser.md`). Limits/structure from that doc: one file
   waiting at a time, **max 400 MB**, must be a Tizen package (a zip with
   `config.xml` or `tizen-manifest.xml` at its root); the TV must be armed
   first; nothing installs until OK is pressed on the remote; the file is
   signed with the user's certificate and installed like a catalog app but
   **without the catalog's hash check**. An upload whose package ID matches
   an installed app **replaces** it — uploads get no derived package ID.
4. **Independent (own) repository.** A publisher can run a signed repository
   from the `Apps2Samsung/repository-template` (GitHub Pages serving
   `repository.json.signed`, RSA ≥ 3072-bit key, manifests expire after
   7 days and are re-signed daily). Users add it in Apps2Samsung
   (Settings → Installing → Your sources; for a single app, a plain GitHub
   repo/release link can be added the same way, Apps2Samsung-only), approve
   the key fingerprint, then "Send sources to TV" hands it to TV-Store,
   which asks on screen before keeping it (TV-Store `docs/sources.md`).
   There is **no way to type a repository address on the TV itself**.

### Route the fork targets: phone-sent custom package (route 2/3)

**The fork's deliverable is one hybrid `ambilight-tv-v<version>.wgt` built
exactly like the stock release, delivered as a custom package from Dalton's
phone — not a catalog listing.** Why:

- It is the flow Dalton already has working: he sends packages from his
  phone to the TV's installer. Route 3 needs nothing new on the phone at
  all (any browser; his phone is an iPhone, and route 2's iPhone app needs
  a SideStore install first), and TV-Store is already installed and armed
  on his TV from the stock install.
- No public listing, review, or PR is needed for a personal fork; the
  catalog route (1) is the right choice only if this is ever published for
  other people. Route 4 buys automatic updates at the cost of running a
  signed repository — unjustified for one TV and one tester.
- The custom-package routes accept the package unsigned/default-signed and
  re-sign it for the TV, which matches what CI already produces. Our hybrid
  `.wgt` satisfies route 3's structure rule (zip with `config.xml` at the
  root — CI verifies `config.xml`, `index.html`, `Service.dll`,
  `ambilight.json` inside the `.wgt`) and is a few MB, far under 400 MB.
- Same package ID `fCAYP0k0uD` + same app name ⇒ the upload **replaces** the
  stock install (route 3 semantics). That is what a fork test wants — one
  Ambilight on the TV, now with the Govee output — and the stock app can be
  reinstalled from the catalog afterwards to revert. (Contrast route 1/4:
  TV-Store's package-id handling can install a differently-named fork
  *beside* the original under a derived ID — TV-Store
  `docs/package-ids.md` — which for a hybrid package whose service launches
  by ID is a complication we don't need.)

**UNVERIFIED for this route:** whether a same-version (1.6.0) upload
reinstalls over the stock 1.6.0 without complaint, and whether TV-Store's
update logic treats it as an update. Cheap safeguard, listed below: bump
the fork's version above the installed stock version before building the
test package. Also UNVERIFIED: any size limit on route 2 (the phone app's
Custom WGT/TPK) — no limit is documented in the sources found; route 3's
400 MB limit is documented and is the route we target.

---

## UNVERIFIED items

1. **H6098 itself** — not in ha-govee-led-ble (see verdict). Its section
   count, light count, accepted opcodes, and whether it accepts the
   H6099/H6097 static-colour frames unchanged are all unverified. The 14 in
   config is the family value, nothing more.
2. **Dalton's unit's advertised BLE name** — expected `Govee_H6098…` from the
   registry's naming patterns; the actual name is only known by scanning
   near the real lamp. If it differs, `govee.namePrefix` (or `govee.address`)
   in `res/ambilight.json` is the fix.
3. **Idle-connection behaviour / keepalive** — no keepalive exists in the
   reference; whether the lamp drops a quiet link is unverified (moot at
   ~7 fps of colour frames, relevant if capture pauses).
4. **Lamp mode** — whether the 3S must be taken out of its camera/video mode
   (or a specific mode selected) before BLE colour commands take effect is
   unverified; nothing in the reference speaks to the camera pipeline.
5. **WriteType NoResponse on the real lamp** — the reference writes without
   response and the code copies it; acceptance on H6098 hardware is
   unverified until the first on-TV test.
6. **Same-version reinstall via TV-Store upload** — see Packaging.
7. **Route 2 size limit** — undocumented in the sources found.
8. **`protocol:check`** — not run locally (npm deps absent); CI runs it.
   The schema change is additive and the generated types were regenerated,
   but the full contract check is CI's word, not this machine's.
9. **Reddit claim** that "someone got it working with the Govee T3 via
   Bluetooth" — the thread was never located (Reddit search is walled);
   treated as plausible motivation, never as evidence.

## What remains before a testable package

1. **Bump the fork's version** above the stock 1.6.0 (root `package.json`
   drives the `.wgt` name and the manifests' version) so the TV-Store
   upload is unambiguously a replacement/update of the installed stock app.
2. **Enable the output for the test build:** set `govee.enabled: true` in
   `tv/service/res/ambilight.json` (name prefix `Govee_H6098` as shipped;
   add `address` instead if a scan near the lamp reveals it and pinning is
   preferred).
3. **Build the hybrid `.wgt`** with the repo's own tooling
   (`tv/scripts/make_package.sh` / the `tv-package` workflow): service
   `.tpk` via the Tizen SDK, launcher `web.wgt`, `tz pack` hybrid, default
   certificate — the installer re-signs. This needs the Tizen SDK /
   Tizen-Core CLI, which this VM does not have; CI on the fork is the
   natural place.
4. **Deliver from the phone:** open `http://<tv-ip>:8077/upload`, send the
   `.wgt`, press **Install on this TV**. (Fallback: Apps2Samsung phone app →
   Custom WGT / TPK, with Developer Mode's Host PC IP set to the phone.)
5. No Mac-side sdb / Tizen Studio step is part of this route, and no
   catalog PR is needed.

## First on-TV test

1. Install the fork `.wgt` via the TV-Store upload (above), replacing the
   stock app. Open the Ambilight launcher and check the status panel:
   capture should still say Working, and the new `govee` section should
   show the target, then `connected: true` with a device name/address once
   the scan finds the lamp, and `framesSent` climbing.
2. Put a strongly coloured, changing picture on screen (e.g. a colour-cycling
   video). Success = the backlight follows the screen's average colour with
   its camera unused/unplugged from the loop. Watch `writeErrors` /
   `lastError` in the status panel if it doesn't.
3. If `connected` never becomes true: check the advertised name the lamp
   actually uses (a BLE scanner app on the phone) against
   `govee.namePrefix`, and whether the lamp needs to be switched out of
   camera mode first (UNVERIFIED items 2 and 4).
4. If it connects but colours don't change: the H6098 may not accept the
   family static-colour frame as-is (UNVERIFIED item 1) — the next step is
   capturing what the reference implementation sends to a real Backlight 3
   family device and diffing, not guessing new bytes.

## Packaging run (2026-12-27)

- **Repo:** https://github.com/panhead2016/tizen-os-ambilight-pangovee
  (public fork of exzos28/tizen-os-ambilight, created by Dalton after the
  connector token was denied fork creation — see the build-pass notes).
- **Push: complete.** All 15 changed files committed to `main` via the
  GitHub connector (one commit per file). Final commit:
  `858708e175f43f4c9348fb9a634e348549f8a46c` ("Add GOVEE_NOTES.md").
  Byte-exact verification passed for `tv/service/GoveeBleOutput.cs`,
  `tv/service/res/ambilight.json`, and `package.json`.
- **CI run: BLOCKED — never started.** No Actions runs exist for any of
  the 15 commits (checked twice via
  `GET /repos/panhead2016/tizen-os-ambilight-pangovee/actions/runs`,
  including a delayed re-check). The connector token has no Actions
  permission at all: reading the repo's Actions permissions returns
  `403 "Resource not accessible by personal access token"`, so the run
  state can neither be read nor changed through the API.
- **Most likely cause (UNVERIFIED — cannot be confirmed via this token):**
  GitHub disables Actions on forks until the owner enables them in the
  repo's Actions tab ("I understand my workflows, go ahead and enable
  them"). Zero runs across 15 push commits is consistent with that.
- **To unblock (Dalton, in the GitHub UI):** open the fork's Actions tab
  and enable workflows. Enabling does not retroactively run past pushes —
  one new commit (or a manual workflow run, if offered) is needed to
  trigger `build.yml`, which calls the tv-package workflow. After that,
  this section can be completed with the run URL/conclusion and the
  `.wgt` artifact filename/size.
- **Deviation:** the `.wgt` was not produced or downloaded; everything
  downstream of the CI run is still pending the step above.
