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

### Update (2026-12-27, later): Actions enabled — build succeeded, package in hand

- Dalton enabled Actions on the fork. Trigger commit
  `89b69f16ef455873913febda4d1ba85842732d91` (GOVEE_NOTES.md docs commit)
  was pushed to `main`.
- **Build run:** https://github.com/panhead2016/tizen-os-ambilight-pangovee/actions/runs/52231031857
  (workflow `build.yml`, run id 52231031857) — status **completed**,
  conclusion **success**. A `changesets.yml` run for the same SHA also
  ran; it did not block the build.
- **Artifact taken:** `tv-package` (artifact id 18023952127, zip
  284,460 bytes) — the default capture-backend `auto` package from
  `tv-package.yml`. The run produced no forced-backend variants
  (`tv-package-videoPlane` / `-parallel` / `-screen`); the only other
  artifact was `esp32-firmware`, not used.
- **Package:** `ambilight-tv-v1.6.1.wgt`, **285,474 bytes**, SHA-256
  verified against the artifact's own `SHA256SUMS-tv.txt`
  (`918616fecc50601fe3ccf966b657be3e46bb6d4376c07626509a0febdbea1c2b`).
  Saved to
  `~/workspace/goals/govee-t3-camera-free-ambilight-for-samsung-s90f/files/ambilight-tv-v1.6.1.wgt`.
- Note: Actions *reads* (runs/artifacts/logs) work fine with the
  connector token; only the Actions *permissions* settings endpoint was
  403. The earlier "CI never started" state was solely the fork's
  Actions-disabled default, now resolved.

## Connection-drop research (2026-12-27)

On-TV symptom (v1.6.1): scan finds `Govee_H6098_2A79`, GATT connect succeeds,
service + write characteristic resolve, power/brightness/colour writes return
success — then the lamp drops the link after a few seconds, every time
(connect → writes OK → "Bluetooth connection lost" → reconnect loop).
Researched against ha-govee-led-ble rev `955ea586`, cloned at
`~/workspace/ha-govee-led-ble-ref`. All citations below are to that clone
(paths relative to `custom_components/ha_govee_led_ble/`).

### What the reference does after connect (that we don't)

`Link._connect` / `Link._prepare` (`runtime/link.py:130-205`), in order:

1. Resolve the service plus **both** characteristics; the READ characteristic
   (…2b10) is mandatory — connect fails without it (`link.py:131-136`).
2. If the ENCRYPTION characteristic (…2b12) exists in the service, **read
   it** and feed the value to `EncryptionSession.select()`
   (`link.py:138-142`; `runtime/encryption.py:71-86`) to choose the session
   format (plaintext / v1 / v2) before anything is written.
3. **Subscribe to notifications on the READ characteristic**
   (`client.start_notify(reader, …)`, `link.py:182-185`) — before any user
   command. Every lamp reply (handshake replies, query answers, command
   confirmations) arrives on this characteristic.
4. If the marker selected an encrypted scheme, run the **handshake**: write
   request packets to the WRITE characteristic and await each step's reply
   via notifications (`link.py:186-198`). No control frame is sent before
   the session is "ready".

Our `GoveeBleOutput.Connect()` does none of steps 1–4 beyond resolving the
WRITE characteristic: no read-char resolution, no marker read, no notify
subscription, no queries — `ReadUuid`/`EncryptionUuid` are defined in
`GoveeProtocol.cs` but referenced nowhere else in the service (grep-verified
2026-12-27). First frames out are Power + Brightness, then colour frames.

### (a) Subscribe / post-connect reads

- Subscribe: yes, always, on …2b10, before commands (above).
- Read: yes — the …2b12 marker read, when the characteristic is present.
- Queries: not inside `_connect`, but the first session on every new
  connection reads identity before operating (`runtime/commands.py:538-560`,
  `commands.py:544-547`; docs/architecture.md §3: "Read firmware, hardware
  and any extra identity values on connection, after any encryption
  handshake"). For H6099 the identity query is `physical_ic_count`
  (`models/h6099/__init__.py:11`).

### (b) Periodic traffic / how it copes with lamp-ended links

- No dedicated keepalive frame exists. Liveness is workload. `Link`
  docstring (`link.py:38-40`): *"In release mode (the default) an idle link
  disconnects; in hold mode we leave it up (the coordinator's poll keeps it
  busy, because lamps end a quiet link)."*
- Default (release) mode: connections are per-command/poll bursts; the link
  is released after `idle_release` = **3.0 s** idle (`models/status.py:78`;
  `link.py:96-110`). The coordinator polls every 30 s in this mode
  (`coordinator.py:36`), reconnecting each time.
- Hold mode: coordinator poll every `pacing.hold_poll` = **2.0 s**
  (`coordinator.py:40-44`; `models/status.py:79`). Each poll runs the due
  queries (`runtime/commands.py:748-758`): a power query on every poll,
  state queries every `state_poll` = 15 s, segment pages every
  `segment_poll` = 60 s (`models/status.py:80-81`). These are `0xAA`
  queries whose replies arrive as notifications — two-way traffic.
- Coping with drops: sessions are disposable — a fresh client per
  connection (`link.py:1`), identity re-read and requested state re-applied
  on every reconnect (`commands.py:544-560`; architecture.md §3.3: "A write
  whose confirmation reads end the link stays requested until a new
  connection reads it"). A lost held link triggers a refresh/reconnect
  (`coordinator.py:262-265`). More than ten consecutive unanswered queries
  end the link (architecture.md §3.3).
- Framing fact: the reference **never** holds this lamp family open without
  the poll cadence behind it; a permanent, write-only connection is outside
  its tested envelope.

### (c) The encryption characteristic (…2b12)

- It is a session-format **marker**, read at connect (above).
  `parse_marker` (`protocol/encryption.py:52-65`): empty or unrecognised
  payload → version 0 (plaintext); a recognised marker declares version 1
  or 2 and, in the with-protocol-ID format, also sets the "encrypted" flag.
- v1 scheme: AES-ECB for complete blocks + RC4 for the remainder, no
  authentication (`protocol/encryption_v1.py:28-96`; docs/architecture.md
  "Bluetooth encryption limits"). v2 scheme: AES-ECB key derivation from
  SKU + MAC, AES-GCM payloads (`protocol/encryption_v2.py:60-68`).
- If v1/v2 is selected, the handshake (writes + awaited notification
  replies) must complete before any control frame, and every later frame
  is cipher-encoded (`runtime/encryption.py:88-128`). "A failed handshake
  never falls back to plaintext" (docs/architecture.md, "Connections and
  writes"). The lamp also advertises an encryption flag; if a lamp starts
  advertising "encrypted" mid-session, the open session is closed
  (`runtime/encryption.py:60-69`; `link.py:92-94`).
- Which lamps: decided per-lamp at runtime from the characteristic's
  presence/payload, not from model-package code. Regression evidence shows
  v1/v2-required lamps are specific models (H61F5 #392, H1A42 #391, H1A43
  #835 — `docs/regression-cases.md`); H6097/H6099 appear there only for
  video/music/discovery, never encryption. Caution (case #651;
  `tests/runtime/test_encryption.py:214`): on some plaintext lamps …2b12
  carries OTA data, not a marker — `parse_marker` treats non-marker
  payloads as plaintext, so reading it is safe.
- **UNVERIFIED for H6098:** whether its GATT table exposes …2b12 at all,
  and if so what the payload parses to. Nobody has read it on the real
  unit. This is the cheapest decisive fact available (see recommendation).

### (d) Write type and response expectations

- GATT level: write-without-response, `_WRITE_RESPONSE = False`
  (`runtime/link.py:33`, used at `link.py:225, 248`) — same as ours.
- Protocol level: the transmit path is transactional. `Exchange.send`
  (`runtime/exchange.py:266-293`): "Write frames in order, each waiting up
  to `wait` seconds for its own reply, registered before the write" —
  `wait` is `pacing.reply` = 6.0 s (`models/status.py:76`). Replies are
  notifications on …2b10. "A write returning does not confirm the lamp
  applied it" (docs/architecture.md). A write Bluetooth refuses on a live
  link is resent up to 3× at 0.1 s; a timed-out write is never resent
  (`link.py:34, 240-261`). Inter-frame pacing for ordinary commands is 0 —
  raw write rate is not a differentiator; the reply-waiting is.

### Ranked candidate causes for our connect → drop loop

1. **No notification subscription on …2b10.** The reference subscribes
   immediately after connect, before any command; the CCCD write is the
   one post-connect act the lamp firmware can directly observe, and the
   whole reply protocol depends on it. Best fit for "accepted, then
   dropped within seconds": a central that never completes the session
   ritual the reference performs on every connection. Also a prerequisite
   for candidates 2 and 3's remedies.
2. **Encryption marker never read; possible unperformed handshake.** If
   the H6098's …2b12 declares v1/v2, the lamp expects the handshake before
   control frames and an encrypted wire format after it; our plaintext
   writes would be GATT-accepted but protocol-ignored, and the
   unhandshaken session dropped. Fits the symptom equally well, but gated
   on the UNVERIFIED marker fact (family evidence leans plaintext).
3. **No two-way traffic (no queries, no replies consumed).** Hold mode
   exists precisely "because lamps end a quiet link" (`link.py:38-40`),
   kept busy with query/reply exchanges every 2 s. Our link is write-only
   at ~7 fps — busy on the wire, but from the lamp's protocol view no
   exchange ever completes. Fits a seconds-scale session timeout measured
   in exchanges rather than writes.
4. **No identity/state read before operating** (reference reads identity
   on every connection first). Part of the same ritual gap; weaker alone.
5. **Unpaced back-to-back writes at connect** (Power, Brightness, colour
   with no waits). The reference serialises frames behind reply waits, but
   its inter-command pacing is otherwise 0 — unlikely as sole cause.
6. **Connection-parameter / stack differences (Tizen vs BlueZ).** No
   supporting evidence: the reference connects with OS defaults via
   bleak-retry-connector (`runtime/ble_connection.py:117-131`). Not
   actionable from the reference code.

### Recommended first code change (specified, NOT implemented)

In `GoveeBleOutput.Connect()` (`tv/service/GoveeBleOutput.cs`, the block
after `GetService`), mirror `Link._prepare`/`_connect` order:

1. Resolve the READ characteristic too:
   `service.GetCharacteristic(GoveeProtocol.ReadUuid)`; fail the connect
   if absent (as `link.py:132-133` does).
2. If `service.GetCharacteristic(GoveeProtocol.EncryptionUuid)` is
   non-null, read its value before any write, log the raw bytes, and parse
   per `protocol/encryption.py:52-65` (empty/unrecognised → plaintext).
   Tizen route to verify against TizenFX docs + the CI compile check (the
   earlier verified-API list in these notes does not cover reads):
   `BluetoothGattClient.ReadValueAsync(BluetoothGattCharacteristic)` with
   the value delivered via the characteristic's `ValueChanged` event.
3. Enable notifications on the READ characteristic before sending
   Power/Brightness: write its CCCD (descriptor
   `00002902-0000-1000-8000-00805f9b34fb`, obtained via
   `BluetoothGattCharacteristic.GetDescriptor(...)`) with value
   `{0x01, 0x00}` via `BluetoothGattClient.WriteValueAsync(descriptor)`,
   and attach a `ValueChanged` handler that at minimum logs/drains
   notification frames. (Same docs-verification caveat as step 2.)
4. Only then send Power/Brightness/colour, as today.
5. If the parsed marker is v1 or v2: stop — do not fall back to plaintext
   writes. The next change is porting the handshake
   (`protocol/encryption_v1.py` / `protocol/encryption_v2.py` schemes,
   driven as in `link.py:186-198` + `runtime/encryption.py:88-113`).

This change is also the discriminating experiment: the marker value kills
or confirms candidate 2, and subscribe-first tests candidate 1. Follow-up
if drops persist with a plaintext marker and subscription in place:
reproduce the hold-mode cadence — a periodic query on the held connection
(e.g. the power query) whose reply is awaited on the subscribed
characteristic (candidate 3).

## v1.6.2 ritual fix (2026-12-27)

Implements the fix sketched at the end of "Connection-drop research":
`GoveeBleOutput.Connect()` now performs the reference's post-connect
ritual before the first control frame. The worker/mailbox/backoff design
is unchanged; only `Connect()` and the status surface moved.

What changed, in reference terms (`runtime/link.py` rev `955ea586`):

1. **READ characteristic is mandatory** — `Connect()` resolves
   `GoveeProtocol.ReadUuid` (…2b10) right after the write characteristic
   and fails the connect if it is absent, mirroring `_prepare`
   (`link.py:131-136`), which raises without a reader.
2. **Encryption marker read before any write** — when the service has
   the …2b12 characteristic, its value is read
   (`BluetoothGattClient.ReadValueAsync`, value taken from the
   characteristic's `Value` property — both verified against the
   Tizen.NET.API6 reference assembly, correcting the research sketch's
   guess that the value arrives via `ValueChanged`; that event is the
   notification channel) and classified by `GoveeMarkerParser.ParseMarker`
   in `GoveeProtocol.cs`, a port of `parse_marker`
   (`protocol/encryption.py`) against `protocol/blocks/encryption.ksy`:
   byte 0 is the format (1 = version_only: `[1][version][tail…]`;
   2 = with_protocol_id: `[2][version][fast_connect][protocol_type u16be]
   [protocol_code][tail…]`); any other format byte leaves the body
   unparsed and declares plaintext, as do an empty value and version 0.
   A recognised format too short for its fields is Invalid (the reference
   raises INVALID_MARKER). The port reproduces all ten vectors in the
   reference's `tests/protocol/test_encryption.py` (checked with a
   throwaway harness before this build). The raw bytes, parsed session
   and raw version are logged as a `GoveeMarker` event. A failed or
   timed-out read is logged and the connect continues without the marker
   — the value is only ever classified, never trusted (reference case
   #651: a lamp whose 2b12 carries unrelated OTA data).
3. **Notification subscription before Power/Brightness** —
   `ValueChanged` handler attached to the read characteristic, then
   `{0x01, 0x00}` written to its CCCD
   (`GoveeProtocol.CccdUuid` = 00002902-0000-1000-8000-00805f9b34fb,
   via `GetDescriptor` + `BluetoothGattClient.WriteValueAsync(descriptor)`,
   both assembly-verified), mirroring `client.start_notify(reader, …)`
   (`link.py:182-185`). A missing CCCD or a refused write fails the
   connect loudly rather than silently skipping the step under test.
   The handler drains notifications and counts them; the count is in
   the status as `govee.notifications` (schema + generated types
   updated to match).
4. **Then as before** — Power(true), Brightness, colour frames. The
   `GoveeConnected` log line now ends with the marker classification:
   `marker=plaintext-v0` / `marker=v1` / `marker=v2` / `marker=none`
   (no 2b12 characteristic) / `marker=read-failed` / `marker=invalid`.

Deliberately NOT done, per the research section's step 5: this build
sends plaintext control frames whatever the marker says. If the log
shows `marker=v1` or `marker=v2`, the follow-up is porting that
scheme's handshake (`protocol/encryption_v1.py` /
`protocol/encryption_v2.py`, driven as in `link.py:186-198`) — never a
silent plaintext fallback. The code says so at the marker read.

Verification before pushing: check build
(`dotnet build .github/tv-service-check/ServiceCheck.csproj -c Release
-warnaserror:CS0168,CS0219,CS0162`) — 0 warnings, 0 errors; test suite
(`dotnet run --project .github/tv-service-check/Tests/ServiceTests.csproj
-c Release`) — ALL TESTS PASSED; marker-vector harness — 10/10.

What the next on-TV log should show if the ritual is the fix:

- one `GoveeMarker` line per connect attempt, e.g.
  `raw=… session=plaintext-v0 version=0` (or the lamp's real answer);
- `GoveeConnected: Govee_H6098_2A79 (…) segments=14 brightness=100
  marker=plaintext-v0`;
- **no `GoveeDisconnected` after it** — the link stays up and colour
  frames flow; the status panel's `govee.notifications` count may climb
  as the lamp answers.

If instead the log shows `marker=v1`/`marker=v2`, the drop is explained
and the handshake port is next. If the marker is plaintext and the link
still drops with the subscription in place, the follow-up is the
hold-mode cadence from the research section (periodic awaited query on
the held connection).

Packaging outcome (v1.6.2): pushed as eight commits ending at
`8751a507` (package.json "release: v1.6.2"); `GoveeBleOutput.cs`
verify-file exact match (19,345 bytes). Build run
https://github.com/panhead2016/tizen-os-ambilight-pangovee/actions/runs/52234841447
— conclusion **success**. Default `tv-package` artifact yielded
`ambilight-tv-v1.6.2.wgt` (286,650 bytes; SHA-256 matched the artifact's
own SHA256SUMS-tv.txt), saved to the goal's `files/` folder.

## v1.7.0 encrypted session (2026-12-28)

**The discovery.** The H6098 does not take plaintext frames at all. It
requires the encrypted session the Govee Home app negotiates —
`aes_rc4_psk` in the **govee-ble-local** library (Brady-Woods), which
carries an app-traced profile for the H6098 itself. The lamp selects
the encrypted channel from its **BLE advertisement** (`encrypted=True`,
`pact_type=2`, `pact_code=1`; manufacturer data `0x8843` =
`EC00 0201 01`), **not** from the `…2b12` characteristic — on this lamp
`…2b12` does not exist (the v1.6.2 log's `marker=none`; the Mac GATT
dump agrees). In the library `…2b12` is only the "BGC info"
(encryptVersion) characteristic, and the advertisement overrules it.
The `…2b12` hunt in v1.6.1/v1.6.2 was a red herring: our plaintext
frames were silently ignored, and the lamp drops any central that has
not completed the handshake after ~9 s (the firmware also drops a link
with no write for ~10–11 s). Proven on real hardware from a Mac with
govee-ble-local before any of this was ported: discovery → connect
(`encryption=aes_rc4_psk`) → on → red → 45 s hold → blue, no drops.
The complete wire log of that session is saved with the goal's
evidence (`govee-frames.log`); the lamp profile confirms **14
segments**.

**The session** (library `crypto.py`, a port of the app's
`com.govee.encryp.ble.Safe`; ha-govee-led-ble's
`protocol/encryption_v1.py` is the same scheme with the same key):

- Frame transform, per 20-byte frame: **AES-ECB (no padding) over
  bytes 0–15, then RC4 over the remaining bytes**, with the RC4 key
  schedule restarted for every frame. Consequence visible in the
  frames log: the encrypted heartbeat's wire bytes are constant
  within a session, and the two sessions in the log have different
  tail keystreams.
- Pre-shared key: the 16 ASCII bytes `MakingLifeSmarte` (public; it
  ships in both open-source implementations).
- Handshake (opcode `0xE7`), whole frames PSK-encrypted: step 1
  (`e7 01`, random fill — the device ignores the fill) → the device
  replies `e7 01` carrying the **device-chosen 16-byte session key**
  at plaintext bytes 2..17; step 2 (`e7 02`) → the device acks
  `e7 02`. Library timeouts: step-1 reply **6.0 s** (fatal), step-2
  ack **1.0 s** (non-fatal). The lamp retransmits its handshake
  replies ~1 s later; for **2.0 s** after the handshake the library
  drops raw frames that match the handshake wire bytes (they would
  decrypt to noise under the session key).
- After the handshake, **every** frame is session-key encrypted:
  commands, the per-command ack notifications, and the **heartbeat**
  — plaintext `aa 00…00 aa` (query, domain 0; the H6098 profile's
  heartbeat code), sent every **2.0 s** fixed-rate and echoed
  identically by the lamp.
- **No mid-session renewal.** The second handshake in the frames log
  (~47 s in) is a *fresh connection* after the library's own idle
  disconnect (8 s / 30 s idle delays in the library), not a renewal:
  a new session key is negotiated per connection. The port mirrors
  this — handshake on every (re)connect, never mid-session. The lamp
  needs no connect-time battery reads and no unlock frames (profile
  `account_lock: False`, `connect_writes: ()`).

**The port** (`tv/service`):

- `GoveeCrypto.cs` (new, no Tizen dependencies): the transform
  (AES via `System.Security.Cryptography`; RC4 hand-rolled — .NET has
  none), `FrameCipher` (cached key schedule, per-frame restart),
  handshake frame build/parse.
- `GoveeBleOutput.cs`: gated by config. With encryption on, connect
  resolves service + write + read characteristics (the marker read is
  skipped), subscribes to `…2b10`, runs the handshake, then sends
  Power/Brightness encrypted; colour frames, retries and the 2 s
  heartbeat go through the session cipher; notifications are
  echo-filtered during the 2 s window, then decrypted and drained,
  and **all** notifications (handshake replies included) count in the
  existing `notifications` status count. The heartbeat is paced
  inside the existing worker loop and fires even when no colour frame
  is pending; a failed heartbeat write drops the connection like any
  failed write. `GoveeConnected` now ends `session=aes_rc4_psk`.
- Config gate: `govee.encryption` in `res/ambilight.json`
  (`"aes_rc4_psk"` ships baked in). Absent/empty → `none`, and the
  plaintext path is byte-for-byte the v1.6.2 behaviour; an unknown
  value disables the output with a config warning rather than falling
  back to plaintext silently.

**The UI** (the Govee output is finally visible on the TV):

- Status: `govee.session` (`none` | `aes_rc4_psk`) added to the
  status schema, the generated types (protocol gen) and
  `GoveeBleOutput.WriteStatus`.
- Outputs screen: a third, report-only **Govee backlight** card
  alongside LED controllers / HyperHDR — connection state, device
  name, session type and frames sent, from a shared `goveeRow`
  helper in `tv/app/src/status.ts`. It has no switch or fields: the
  output is configured in the package file. Layout: the cards grid is
  now three columns and the ESP32 card's two buttons stack (they no
  longer fit side by side at the narrower card width).
- Diagnostics: its Outputs area has its *own* rendering (it does not
  reuse the Outputs screen), so the Govee block was added there too —
  status line plus session / device / frames-sent / notifications /
  last-error facts.
- The desktop-preview mock carries a Govee section (fake identifiers)
  so the card renders off-TV; its old-service mode omits it, like a
  pre-1.6.0 service.

**What the tests prove, and what they cannot.** The test suite
(`.github/tv-service-check/Tests/GoveeCryptoTests.cs`) pins the port
against vectors **generated from the Python reference implementation
on this machine** (never invented): the FIPS-197 AES block, the
classic RC4 `Key`/`Plaintext` vector, frame encrypt/decrypt under the
PSK and a fixed session key across lengths (16/17/20/40 bytes),
deterministic handshake wire bytes for both steps, session-key
parsing of a reference-built step-1 reply (plus negative cases), the
frames log's structural signature (per-session constant heartbeat
tail keystream), the heartbeat's exact bytes, and the config gate
(aes / none / absent / unknown). Check build 0 warnings / 0 errors;
full suite ALL TESTS PASSED; protocol check + type-check clean; the
TV app type-checks and builds. What only the TV test can prove:
whether Tizen's BLE stack carries this session end to end on the real
TV — handshake timing, notification delivery, write pacing — and the
lamp obeying the TV. Watch for `GoveeConnected … session=aes_rc4_psk`
with no following `GoveeDisconnected`, and the strip following the
screen.

Packaging outcome (v1.7.0): pushed as nineteen commits ending at
`3952a700` (package.json "release: v1.7.0"); `GoveeBleOutput.cs`
(28,641 bytes) and `GoveeCrypto.cs` (10,187 bytes) verify-file exact
matches. Build run
https://github.com/panhead2016/tizen-os-ambilight-pangovee/actions/runs/52238601202
— conclusion **success**. Default `tv-package` artifact yielded
`ambilight-tv-v1.7.0.wgt` (290,837 bytes; SHA-256
`2fc4ee06af8ceeb8b14d23579f52a1da349a3d24c08e3e2150bffc1325510522`,
matched the artifact's own SHA256SUMS-tv.txt), saved to the goal's
`files/` folder. Next step is Dalton's: install it, rerun the log
receiver, and look for `GoveeConnected … session=aes_rc4_psk` holding
with the strip following the screen; the Outputs screen's new Govee
card and the Diagnostics outputs area should show the same state.
