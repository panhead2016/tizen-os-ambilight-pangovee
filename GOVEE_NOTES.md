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

## v1.7.1 watchdog (2026-12-28)

v1.7.0 on the TV: the encrypted session genuinely worked — `GoveeConnected …
session=aes_rc4_psk`, 766 frames sent / 0 failed, 823 notifications over
~2 minutes — and then the Govee side went completely silent: no
`GoveeDisconnected`, no error, no reconnect, `lastError` never set, while the
rest of the service logged normally for 8+ minutes. The app showed "Not
connected" (the GATT state had flipped) with no error anywhere. Dalton did
not pull the TV's power and won't; each install restarts the service.

### The mechanism (code read of v1.7.0, file/line evidence)

1. **The killer — an unbounded wait in `WritePacket`** (`GoveeBleOutput.cs`,
   v1.7.0 line ~562): `client.WriteValueAsync(write).GetAwaiter().GetResult()`
   with no timeout. When the link dropped (~00:28:3x) the Tizen stack never
   completed the in-flight write task — no result, no fault — so the worker
   blocked in `GetResult()` forever and never returned to the loop head.
   Every recovery path lives on the far side of that call, in the worker:
   `Drop()` / `ScheduleReconnect()` are the only places that set `_lastError`
   and log `GoveeDisconnected`, and the worker is also the only reader of
   `_dropReason`. Hence: frames frozen at 766 with **0 failed** (the blocked
   write neither returned nor faulted), no error recorded, no reconnect —
   the exact observed signature.
2. **The only witness kept silent**: the `ConnectionStateChanged` handler
   (framework thread) DID fire — that's why the UI state flipped to "Not
   connected" — but the v1.7.0 handler only set `_dropReason` + `_wake` for
   the (dead) worker: no log line, no `_lastError`. Nothing in the log
   timeline marks the moment the link died.
3. **Second unbounded wait, same pattern**: the CCCD subscribe write in
   `Connect()` (v1.7.0 line ~271), also a bare `GetAwaiter().GetResult()`.
4. **Silent decrypt failures**: the notification handler's session drain was
   `try { cipher.Decrypt(raw); } catch { }` — failures swallowed with no
   trace (an armor gap, not the killer).
5. Ruled out by the same read: `GoveeCrypto.FrameCipher` is stateless per
   call (the RC4 schedule is cloned per apply) — no lock/deadlock there;
   `ConnectAsync` (10 s), `ReadValueAsync` (10 s), `DisconnectAsync` (1 s)
   and `TakeNotification` were already bounded. Dalton's force-close/reopen
   of the app changed nothing because the UI app and the service are
   separate programs.

### The fixes (all in GoveeBleOutput.cs + new GoveeWatchdog.cs)

- **No unbounded waits in the Govee path.** `GoveeTaskWait.Result(task,
  timeoutMs, token, what)` (in `GoveeWatchdog.cs`, pure .NET so the test
  suite covers it): `Task.Wait(timeout)` → `TimeoutException` naming the
  operation; once Wait returns true, `GetResult()` is non-blocking; a
  faulted task's `AggregateException` is unwrapped to the real exception.
  `WritePacket` and the CCCD write now use it with **WriteTimeoutMs =
  3000** (healthy NoResponse writes complete in milliseconds; 3 s is far
  under both the watchdog threshold and the lamp's ~10 s quiet-link drop).
  A timed-out write throws → the worker's existing catch → `Drop` /
  `ScheduleReconnect`. The abandoned task belongs to a client being torn
  down anyway.
- **Watchdog** (`GoveeWatchdog` decision class + a `WatchdogLoop` thread in
  the output, 1 s cadence): tracks progress — `WritePacket` success records
  "write", a sent heartbeat records "heartbeat", any lamp notification
  records "ack", the CCCD subscribe records "subscribe", client creation
  Activates. **Stall threshold 10 s** = five missed 2 s heartbeats; the lamp
  firmware itself drops a link with no write for ~10–11 s, so 10 s of no
  progress means the session is already dead or the worker is stuck
  somewhere no single timeout covers — sooner would fire on transient stack
  slowness, later would only delay the reconnect. On a trip (latched once
  per episode; the latch resets on the next progress) it sets `_lastError`,
  logs a loud **`GoveeWatchdog`** event (stall ms + last progress kind +
  frame/notification counts) and calls the same `Drop()` the worker uses
  (now serialized under a teardown lock, since worker and watchdog can both
  arrive), routing through the existing backoff reconnect. `CloseClient()`
  Deactivates the watchdog; a failed `Connect()` deactivates it too.
- **No silent state changes**: `OnConnectionStateChanged` now logs every
  transition as **`GoveeLink`** (state + address + result + a stale-client
  marker) and, for the current client disconnecting, records
  `_lastError = "Bluetooth connection lost"` itself — even if the worker is
  the thing that died.
- **Exception armor**: `OnReadValueChanged` is fully wrapped; a decrypt
  failure logs **`GoveeNotifyError`** with the notification length and
  leading-bytes hex; any other handler failure logs the same event. The
  scan-result handler is armored the same way (logged at most once per scan
  — results arrive in a flood).
- **Periodic status log**: **`GoveeStatus`** every ~30 s while connected
  (frames, notifications, last-ack age ms, session), so a future stall
  shows up as the line stopping, with the last-ack age already large in the
  final one.
- Tests: `GoveeWatchdogTests.cs` (11 checks: inactive never trips, no trip
  at exactly the threshold, trip reports stall + kind, latch once per
  episode, progress restarts the clock and re-arms, deactivated never
  trips; taskwait returns completed results, times out on a never-completing
  task naming the operation, unwraps a faulted task's real exception).
  Local validation before pushing: API6 check build green (0 warnings /
  0 errors, warnaserror) and the full suite green ("ALL TESTS PASSED").

### UI quality pass (Dalton: the v1.7.0 Govee presentation was "very ugly")

Before (v1.7.0): `.out-cards` was a **3-column grid**; the Govee card was a
bolt-on squeezed into the third column — header with no state element, a
plain dot row (`.out-conn`), and a 3-fact mini-grid (Device / Session /
Frames sent) crammed into ~500 px. The squeeze also forced `.out-buttons`
(the ESP32 card's action buttons) into a single stacked column.
`status.ts`'s `goveeRow` buried a recorded error in the detail of a plain
"Not connected" (and a failure before any address was known fell through to
"Searching"), and **Home never rendered a Govee row at all**.

After (v1.7.1):
- **Layout**: `.out-cards` is now 2 columns × `minmax(0,1fr) auto` — ESP32
  and HyperHDR share the top row; the Govee card is **full-width below**
  (`.out-card-wide`, `grid-column: 1 / -1`). `.out-buttons` is back to
  2-across.
- **Outputs card**: first-class, same treatment as the stock controller
  items — the header's right slot (where the other cards carry their
  switch) now carries a **`StatusPill`** with the row's verdict; the dot
  row is gone; the facts are the same five Diagnostics reports, in a roomy
  5-column grid (`.out-facts-wide`): Device / Address / Session
  ("aes_rc4_psk · encrypted", the Diagnostics wording) / Frames sent
  ("766 · 0 failed") / Notifications. The `lastError` block under the facts
  already existed in v1.7.0 — what was missing was the service ever
  recording an error; now the handler and the watchdog both do.
- **Wording** (`goveeRow`, shared by all three surfaces): a recorded
  `lastError` now outranks the address check → value **"Error"**, detail
  `name · lastError` (the HyperHDR row's order); then deviceAddress →
  "Not connected"; else "Searching"; connected → "Connected".
- **Home**: the header summary now includes the Govee pill (via `goveeRow`)
  whenever the output is enabled — previously Home showed no Govee state.
- **Diagnostics**: the Govee block already mirrored the other output blocks
  (StatusLine + Facts incl. Last error); it inherits the corrected row.
  Still report-only everywhere; the desktop-preview mock is unchanged (same
  status fields, no new ones). App `tsc --noEmit && vite build` green.

### What the retest should show

Install v1.7.1 (restarts the service), log receiver running, play a
**bright** video (the v1.7.0 window's capture source was the app's own dark
screens, so its "froze on white" is weak colour evidence — the colour path
was deliberately NOT redesigned on it). Expect: `GoveeConnected …
session=aes_rc4_psk`, `GoveeStatus` lines every ~30 s, the strip following
the picture for minutes, the Outputs card + Home pill showing Connected.
If the link ever drops or stalls again, the log must now show `GoveeLink`
(the transition), `GoveeWatchdog` (if it was a stall) and
`GoveeDisconnected` (the reconnect), and the card must show the recorded
error — silence is the one outcome this build is designed to make
impossible.

Shipped: build run
https://github.com/panhead2016/tizen-os-ambilight-pangovee/actions/runs/52242766541
(final commit e5d3389) — **success**. Default `tv-package` artifact:
`ambilight-tv-v1.7.1.wgt`, 292,681 bytes, SHA-256
`2d47e4e12792fa35b2897609796a7deae2618f2430f5dcf2d6c9e8e046942ec5`
(matched the artifact's own SHA256SUMS-tv.txt), saved to the goal's
`files/` folder. Changed service files verified byte-exact on read-back
after pushing.

## v1.8.0 zones (2026-12-28)

v1.7.1 on the TV worked — the encrypted session held, self-healed, and
the strip followed the picture — but as ONE whole-strip averaged colour:
Dalton's test video (pink right / teal left) produced a single uniform
purple wash, and his verdict was the spec for this build: "It's not doing
individual colors, it's doing the whole bar."

### Workstream 1 — per-segment zones (`tv/service/GoveeZones.cs`, new)

The protocol never lacked the mechanism: the static-colour frame's 7-byte
mask addresses any subset of segments (ha-govee-led-ble
`standard_commands.ksy`; H6099 writes its sections exactly this way). The
v1 driver's `BuildColourFrames` averaged everything into one frame; that
averaging is what this build removes.

**The mapping.** Both sides are walks around the same rectangle:

- Capture: `EdgeFrame.Rgb` is clockwise from the top-left corner, front
  view — top H samples left→right, right V top→bottom, bottom H
  right→left, left V bottom→top. A sample's index IS its clockwise
  position. On this TV: H=4, V=3, 14 samples; the log's `SideColors`
  agrees (right[0] is the topmost right sample, left[0] the bottommost
  left one).
- Strip: the H6098's app profile (govee-ble-local '203', from the app's
  `ColorMode14Rect4ReverseSelect`) carries
  `segment_brightness_groups` {0-2} / {3-6} / {7-9} / {10-13} — runs of
  3, 4, 3, 4. Against the capture geometry those are exactly side
  lengths in walk order (vertical 3, horizontal 4, vertical 3,
  horizontal 4), so segments run consecutively around the perimeter
  starting at one end of a vertical side.

**Default:** segment 0 at the **bottom-left corner (front view)**,
running **clockwise**: segments 0-2 up the left side (bottom→top), 3-6
across the top (left→right), 7-9 down the right side (top→bottom),
10-13 across the bottom (right→left) — segment→sample table
`[11,12,13, 0,1,2,3, 4,5,6, 7,8,9,10]`. The reasoning: the group lengths
force a start at a vertical side's end; the 3S strip's powered end (the
control-box lead) sits at a bottom corner, which rules out a top start;
left-vs-right bottom corner is the one coin the evidence doesn't settle
(the profile class name's "Reverse" hints the app numbers this rectangle
in a reversed sense, but nothing in the library data says which physical
corner that puts segment 0 on). That coin is exactly what `zoneFlip`
exists for.

**Knobs** (govee section of `res/ambilight.json`, parsed like the other
govee settings, part of `SameAs`/`Copy`):

- `zoneStart` (0-13, default 11): the capture-walk position of segment
  0. A mapping rotated by one side is a ±3/±4 change here.
- `zoneFlip` (bool, default false): mirror the walk — segment 0 starts
  at the mirrored position and the walk runs counter-clockwise
  (default-start table becomes `[6,5,4, 3,2,1,0, 13,12,11, 10,9,8,7]`).
  This is the one-value fix if the strip starts at the bottom-right.

Zones engage only when there is evidence for the layout: segmentCount
14 AND a 14-sample frame. Anything else (another segment count in
config, a capture backend with a different point count) keeps the
whole-strip average, so other SKUs and the plaintext path are
byte-for-byte what they were.

**Grouping, delta, refresh** (`GoveeZonePlanner`, pure and unit-tested):

- Per-segment targets come from the map; segments whose target differs
  from the colour last committed for them by more than **16 per channel**
  (≈6% of full scale — above the capture block-means' frame-to-frame
  jitter, below what a backlight glow makes visible) are dirty.
- Dirty segments group by target colour within the same tolerance of
  the group's first member (the representative); one masked frame per
  group. Commit records the colour actually sent (the representative),
  so a grouped segment's lamp error stays within the tolerance instead
  of drifting.
- A **full refresh every 5 s** replans the whole strip regardless of
  deltas: the writes are without response, so a dropped frame leaves no
  trace, and the lamp can be poked from the Govee app behind our back —
  the refresh bounds the staleness either can cause.
- The planner resets on every (re)connect: the first frame of a session
  repaints every segment.

**Cadence and frame budget.** v1.7.1's baseline was ~7.5 writes/s (one
colour write per capture frame at ~7 fps + the 2 s heartbeat), and the
stack stalled a write roughly once a minute at that rate. Zones must not
turn 14 segments into 14 writes × 7 fps. Three brakes, together:

1. Zone updates are paced to **200 ms (5 Hz)** — the worker peeks at the
   mailbox and waits for the tick; the capture re-offers ~7×/s and the
   mailbox keeps only the newest, so the tick IS the latest-only
   coalescing, strengthened. Worst added latency vs. the old path is
   one tick (~60 ms over the capture period).
2. Delta + grouping (above): a still scene sends nothing at all; a
   typical moving scene is 1-4 groups per tick, i.e. 5-20 writes/s in
   bursts that fall back toward zero as the picture settles — at or
   below the old sustained rate on average.
3. Write pacing (workstream 2) caps the instantaneous rate at
   25 writes/s, so even a pathological tick (14 singleton groups) is
   spread over ~560 ms instead of hammering the stack in one burst.

`framesSent` now counts frames the lamp was actually written (a zone
tick that changes nothing writes nothing and is not counted); the
backoff-reset behaviour is unchanged.

### Workstream 2 — write-stall hardening

v1.7.1 log evidence (2026-12-28): session connected 00:55:36, then
"GATT write did not complete within 3000 ms" at 00:56:27 (~51 s in) and
00:56:44 (~15 s after the reconnect) — the watchdog healed each in
~2 s, but the strip froze during every re-handshake. Code read of the
write path before changing it:

- Write type: already `NoResponse` (set in `Connect()`, matching the
  reference) — that candidate was already spent in v1.
- Queueing: strictly serial — the worker waits for each write to
  complete before issuing the next, and the mailbox holds one frame.
  There is no queue to drain; the stall is the stack not completing a
  single in-flight write.
- Pacing: none. Writes went out back-to-back at whatever rate the loop
  produced — at connect (power, brightness, first colour) and at every
  capture frame, with the 2 s heartbeat interleaved.

The change: **a minimum 40 ms between GATT writes, measured from the
previous write's completion, enforced in `WritePacket`** — the one path
every packet takes (colour, heartbeat, handshake, power). 40 ms is at
or above one BLE connection interval on TV stacks, so the stack always
gets a full connection event to settle a write before the next arrives;
it caps the rate at 25 writes/s, comfortably above the zone budget
above. The 3 s bounded wait and the watchdog stay as the safety net.
This is a mitigation chosen from the evidence available, not a proven
cure: the retest measures the stall rate (watch the gap between
`GoveeConnected` lines and any "did not complete" drops), it does not
assume it.

### Status / UI

`govee.zones` added to the status (schema + regenerated types + the
service's `WriteStatus`): the segment count when zones are in use, 0
for the whole-strip average. The Outputs card gains a **Zones** fact
("14 segments" / "Whole strip"; the facts grid goes to six columns) and
Diagnostics gains the same row. A pre-1.8.0 service simply omits the
field and the card reads "Whole strip".

### Tests

`GoveeZonesTests.cs` (36 checks): the default and flipped walk tables
and their side assignments against the profile's groups; rotation;
the no-map fallbacks; per-segment colour extraction; planner first
paint / delta boundary at exactly the tolerance / grouping against the
representative / grouping stability / partial commit / full-refresh
cadence; the planner's masks pinned against the reference static-colour
frame layout (segments {0,1,2} = mask byte 0x07 at byte 12, checksum
0x25 for the test colour); the config knobs' defaults, parsing,
`SameAs`/`Copy` and the out-of-range disable. Local validation before
pushing: API6 check build 0 warnings / 0 errors (warnaserror), full
suite ALL TESTS PASSED, protocol check + type-check clean, TV app
`tsc --noEmit && vite build` clean.

### What the retest should show

Install v1.8.0 (restarts the service), log receiver running, and:

1. **Orientation check first** — a split test picture: **left half of
   the screen red, right half blue**. Correct default: the TV's left
   segments glow red, the right segments blue, top-left red / top-right
   blue, bottom-left red / bottom-right blue. If left and right are
   swapped, the strip starts at the other bottom corner: `zoneFlip:
   true` in a follow-up build. If the colours are on the wrong SIDES
   (e.g. the left side shows the top's colour), the start corner is
   rotated: a `zoneStart` change. Either fix is one value, by design.
2. **Zones working**: the Outputs card shows **Zones: 14 segments**;
   the strip shows different colours per side on ordinary content
   instead of one wash; `GoveeStatus` lines keep coming every ~30 s.
3. **Stall rate**: count the "GATT write did not complete" drops over
   a few minutes of bright, changing video and compare with v1.7.1's
   ~2 in the first minute. Fewer is the mitigation working; the same
   rate means pacing wasn't the lever and the next step is a lower
   zone rate — the log decides, loudly either way.

Shipped: pushed as 17 commits ending at `00a87c78` (package.json
"release: v1.8.0"); `GoveeZones.cs`, `GoveeBleOutput.cs` and
`OutputConfig.cs` verified byte-exact on read-back. Build run
https://github.com/panhead2016/tizen-os-ambilight-pangovee/actions/runs/52245560120
— conclusion **success**. Default `tv-package` artifact:
`ambilight-tv-v1.8.0.wgt`, 294,482 bytes, SHA-256
`e588f12efd8bb1e1432f0d821aaa029a332c8ae119de0fbba083d05039c97c9c`
(matched the artifact's own SHA256SUMS-tv.txt), saved to the goal's
`files/` folder. Next step is Dalton's: install it, run the split
red/blue orientation check in the retest section above, and watch the
stall rate in the log.

## v1.8.1 write timeout + honest status (2026-12-28)

Two changes: one in the service's write path (a measured experiment), one
in how the app presents the Govee state. Zones, pacing, the watchdog, the
heartbeat and the encrypted session are exactly v1.8.0's.

### The write-timeout experiment (service)

v1.8.0 on the TV: zones work and the session holds, but the stall
persisted at ~1 drop/minute (log 2026-12-28: connected 01:17:28;
"GATT write did not complete within 3000 ms" at 01:18:25, 01:19:39,
01:20:36; each healed by reconnect in 2–5 s). The 40 ms pacing did not
change the rate. The question the 3 s bound could never answer: were
those writes lost, or merely late? A bound can only declare death — it
cannot observe a completion that arrives after it.

- **`WriteTimeoutMs` 3000 → 6000** (`GoveeBleOutput.cs`). It is the one
  constant behind both bounded packet writes — `WritePacket` and the
  CCCD subscribe write in `Connect()` share it via `GoveeTaskWait` —
  and the change is scoped to exactly those two. The handshake's own
  waits keep their semantics and values (`HandshakeTimeoutMs` 6 s fatal
  for the session-key reply, `HandshakeConfirmTimeoutMs` 1 s non-fatal),
  as do the connect/scan/read waits.
- **Why 6 s:** twice the old bound, and still below both backstops —
  the watchdog's 10 s stall threshold and the lamp's ~10–11 s
  quiet-link patience — so a truly dead write still unwedges before
  either fires. If the stack completes the stalled population at
  3–6 s, the drops become invisible hiccups (a colour frame lands late;
  the zone planner's next tick corrects it).
- **Slow-write telemetry:** `WritePacket` now times every write; a
  completion slower than `SlowWriteLogMs` (1000 ms) logs
  **`GoveeSlowWrite`** with `latencyMs` and the packet kind — colour /
  heartbeat / power / brightness / handshake, classified from the
  plaintext frame before encryption (`PacketKind`) — and the CCCD
  subscribe write is timed the same way (`kind=subscribe`). Healthy
  no-response writes complete in milliseconds, so the log stays silent
  in health and speaks exactly when the stack struggles.
- No test references `WriteTimeoutMs` (it lives in the Tizen-dependent
  output, outside the test project's compile set; grep-verified). The
  bounded-wait mechanism itself stays covered by the `GoveeTaskWait`
  checks in `GoveeWatchdogTests.cs`, which pass a timeout as an
  argument and are unchanged.

**What the retest measures:** ~5 minutes of bright video. Count the
"did not complete" drops (now at the 6000 ms bound) against v1.8.0's
~1/minute, and read the `GoveeSlowWrite` latencies. Decisive either
way: slow writes logged at 3–6 s with no drops = the writes were late
and the experiment worked; no slow writes and drops at the new bound =
the writes truly never complete, the extra 3 s only lengthens each
freeze, and the next lever is the write rate, not patience.

### stateSince + the reconnect grace (service status, schema, app)

Dalton, on v1.8.0: "make the UI better in the app. Still gives errors on
the home screen and stuff." The Home error was mostly cosmetic
dishonesty, not new failures: every ~1-minute stall blip (drop →
2–5 s → reconnected) presented as a red **Error** on Home/Outputs for
its whole duration — and worse, the Outputs card's error paragraph
rendered whenever `lastError` was set, and the service never clears
`lastError` on a heal, so a single stall left a permanent red alert on
a working card.

- **Service:** the govee status gains **`stateSince`** — epoch ms of
  the last connection-state change. `MarkStateChanged()` runs at output
  start, at session established (the `GoveeConnected` point in
  `Connect()`), in `Drop()`, and in the connection-state handler when
  the current client's link drops — the link-death instant, marked even
  when the worker is the thing stuck. It is deliberately **not**
  refreshed by `ScheduleReconnect`: a retry while already disconnected
  is not a state change, and refreshing it would keep a genuine outage
  inside the grace window forever.
- **Schema/types:** `stateSince` added to `GoveeOutputEnabled`
  (properties + required, mirroring how `zones` was added in 1.8.0;
  the description notes services older than 1.8.1 lack it); the
  generated types were regenerated with the protocol gen.
- **App wording** (`goveeRow` in `tv/app/src/status.ts`, the one helper
  Home, Outputs and Diagnostics all share): a disconnected state with
  a recorded error — or a known address — younger than **30 s**
  (`GOVEE_RECONNECT_GRACE_MS`) now presents as **Reconnecting** (warn
  pill; detail is device + session, no error text). At 30 s or older
  it escalates to **Error** with the `lastError` text, exactly as
  before. A status without `stateSince` (older service) falls back to
  the pre-1.8.1 behaviour. The grace never pre-empts **Searching**:
  with nothing found yet and no error recorded, the row still says
  Searching.
- **Outputs card:** the red error paragraph now renders only when the
  row's verdict is Error, not whenever `lastError` is set — history no
  longer poses as state. Diagnostics keeps its factual "Last error"
  fact row (it is the detail surface; its StatusLine follows the same
  grace). The desktop-preview mock carries `stateSince` (the status'
  build time), so the preview's connected state renders as before.
  The v1.7.1 layout (full-width card, six-fact grid) is unchanged —
  this pass refines the wording and the error surfacing, not the
  layout.

Before → after for the canonical blip (stall at t, healed at t+4 s):
before — Home and Outputs pills red "Error", Outputs also showing the
red error paragraph, which then stayed forever; after — pill amber
"Reconnecting" for the blip's seconds, then green "Connected", and no
error paragraph at any point. For a real outage (lamp off):
Reconnecting for the first 30 s, then Error with the reason, on all
three surfaces.

### Validation (local, before pushing)

API6 check build 0 warnings / 0 errors (warnaserror); full test suite
ALL TESTS PASSED; protocol check clean ("generated files are up to
date; constants.json and 33 fixtures are valid"); TV app
`tsc --noEmit && vite build` clean. Version 1.8.1 via package.json +
sync-versions (`--check` clean).

Shipped: pushed as nine content commits ending at `ab135d56`
(package.json "release: v1.8.1"); `GoveeBleOutput.cs` (46,734 bytes)
and `tv/app/src/status.ts` verified byte-exact on read-back. Build run
https://github.com/panhead2016/tizen-os-ambilight-pangovee/actions/runs/52248193110
— conclusion **success**. Default `tv-package` artifact:
`ambilight-tv-v1.8.1.wgt`, 294,988 bytes, SHA-256
`18e41a810bd6f308e0791dfe3ffa6960e546627fd96d3283f76ff7c0f31e56af`
(matched the artifact's own SHA256SUMS-tv.txt), saved to the goal's
`files/` folder. Next step is Dalton's: install v1.8.1 (restarts the
service), log receiver running, ~5 minutes of bright video — then the
log answers both questions: the "did not complete" drop count at the
6 s bound (vs. v1.8.0's ~1/minute) with any `GoveeSlowWrite` latencies
beside it, and a Home screen that says Reconnecting through a blip
instead of Error.

## v1.8.2 write timeout reversal (2026-12-28)

The v1.8.1 experiment got its answer, and the hypothesis was wrong.

**The evidence.** v1.8.1 on the TV (log 2026-12-28): session connected
02:00:21; **zero `GoveeSlowWrite` events in the whole session** — no
write ever completed in the 1–6 s window the telemetry watches — and
at 02:02:30 a write failed to complete within the full 6000 ms and the
session dropped/reconnected. Combined with v1.8.0's stalls at the 3 s
bound, the conclusion is clean: **on this stack a write completes in
milliseconds or never. There is no late-completion population.** The
"merely late" theory the 6 s bound was built to test is falsified by
its own telemetry.

**Why 6 s was worse than 3 s.** The bound's only effect on a doomed
write is how long the worker sits blocked before the Drop. At 6 s the
worker froze for the full six seconds while no colour frames flowed —
Dalton's verdict was "terrible lag", visibly worse than v1.8.0's 3 s
freezes. Patience bought nothing and cost freeze time.

**The change** (`GoveeBleOutput.cs`, the whole service change):
`WriteTimeoutMs` 6000 → **1500**. The rationale, recorded at the
constant: healthy writes complete in milliseconds — across two
builds' worth of stalls the 1000 ms slow-write threshold has still
never logged a completion — so 1500 ms sits far above any observed
healthy completion and false positives are not a realistic risk;
and it halves v1.8.0's freeze (3 s → 1.5 s) and quarters v1.8.1's.
Scope is exactly the two bounded packet writes the constant has
always covered — `WritePacket` and the CCCD subscribe write in
`Connect()`; the handshake waits (6 s fatal / 1 s non-fatal) keep
their values, and the watchdog (10 s) and reconnect path are
unchanged. The `GoveeSlowWrite` telemetry stays exactly as it was
(1000 ms threshold); with a 1500 ms bound it now also catches any
1–1.5 s completion if one ever exists.

**The diagnostic that rides along.** The timeout Drop reason never
said WHICH packet died. Now it does: `WritePacket` already classifies
every packet for the slow-write telemetry (`PacketKind` — colour /
heartbeat / power / brightness, handshake passed explicitly), and
that kind is now in the timeout's operation name too, so a stall
logs as e.g. `GoveeDisconnected: … GATT write (heartbeat) did not
complete within 1500 ms …` — same line shape as before, kind
inserted parenthetically. The CCCD subscribe write is tagged the
same way: `enabling Govee notifications (subscribe) did not complete
within 1500 ms`. No behaviour changes — the next log read now tells
us whether the ~1/minute stall hunts heartbeats, colour frames, or
everything equally, and that distribution decides the next fix (a
heartbeat-specific stall points at cadence/stack interaction; a
uniform one points at the stack itself).

**What the retest should show.** The drop RATE likely does not
change — nothing in this build prevents the stall, and the evidence
says the stall is the stack never completing a write, which a
timeout value cannot cure. What changes is the COST per stall:
~1.5 s frozen + ~2 s reconnect instead of 3–6 s + reconnect. Dalton
judges it by feel (does the lag still annoy?) and the log judges it
by the new kind tags on each `GoveeDisconnected` line.

Validation (local, before pushing): API6 check build 0 warnings /
0 errors (warnaserror); full test suite ALL TESTS PASSED;
sync-versions `--check` clean. Shipped: pushed as five commits
ending at `604ad8c5` (package.json "release: v1.8.2" at `d813249c`,
then this section's notes commit); `GoveeBleOutput.cs` verified
byte-exact on read-back. Build run
https://github.com/panhead2016/tizen-os-ambilight-pangovee/actions/runs/52253431670
— conclusion **success**. Default `tv-package` artifact:
`ambilight-tv-v1.8.2.wgt`, 295,005 bytes, SHA-256
`7acc9c522afb07170e47957f74dbe73e1ee9ec29acd1503de3d33a33cd7cb440`
(matched the artifact's own SHA256SUMS-tv.txt), saved to the goal's
`files/` folder. Next step is Dalton's: install v1.8.2 (restarts the
service), log receiver running, bright video — then read the drop
count, the freeze length by feel, and the kind tag on each
`GoveeDisconnected` line.

## v1.9.0 smoothness (2026-12-28)

v1.8.2's zones were correct but rationed, and Dalton's verdict on a
sweeping-colour test video was "horrible lag". The log convicts the
rationing, not the link: while `SideColors` swung yellow/green →
red/purple, the `GoveeStatus` frame counter advanced only ~1.3–1.7
frames/s (17→56→120 across ~30 s windows). Two brakes in the zone path
produced that rate: the **200 ms zone tick** (5 Hz against the
capture's ~7 fps — and the counter only counts ticks that wrote) and
the **>16/channel delta tolerance**, which makes a smooth sweep move
each segment in coarse steps a few times a second. The strip trailed
and stepped because it was *told* to, a few counts at a time.

**Why the brakes come off: the stall is load-independent.** Three
builds, three write profiles, the same ~1 stall/minute:

- v1.7.1 — sustained ~7.5 writes/s, no pacing: stalls ~1/min.
- v1.8.0 — sparse delta-only writes (long stretches of near-zero
  load): stalls ~1/min (01:18:25, 01:19:39, 01:20:36).
- v1.8.2 — paced writes (40 ms floor) + the 1.5 s bound: stalled
  again, and the new kind tag caught it —
  `GATT write (colour) did not complete within 1500 ms` at 02:12:37.

Write rate, write spacing and write patience have all been varied;
the stall rate has not moved. Rationing writes therefore buys no
stability, so v1.9.0 spends them on smoothness instead. The 1500 ms
bounded wait and the 10 s watchdog stay exactly as they were — they
are the safety net, and the net is what a stall costs now (~1.5 s +
reconnect), not a reason to starve the picture.

### The changes (Govee zone path only)

1. **No zone tick.** The worker plans every offered capture frame
   (~7 Hz). The peek-and-wait block and `_nextZoneTicks` are gone;
   the loop takes the mailbox directly. Latest-only coalescing is
   unchanged in kind — the mailbox still holds exactly one frame, so
   if writes are draining a previous frame's groups, the frames
   offered meanwhile collapse into the newest one; nothing stale is
   ever queued.
2. **Delta tolerance 16 → 5** (`GoveeZonePlanner.ColourTolerance`).
   ~2% of full scale. The capture's block means jitter a few counts
   peak-to-peak on a still picture, so 5 stays above the noise floor
   (a still scene still settles to near-zero writes), while a sweep
   crosses 5 counts early and often — each segment resends as its
   target travels, streaming near-continuously instead of lurching
   every >16 counts. The comparison is still against the committed
   representative, so grouped segments cannot drift from what was
   actually sent. Grouping itself is unchanged (targets within the
   tolerance of a group's first member share one masked frame), so a
   full-screen colour change is still one write.
3. **Write pacing 40 ms → 25 ms** (the floor stays — see the budget).
   At 40 ms the cap was 25 writes/s, *below* a fast sweep's
   legitimate demand, so the pacing itself would have throttled the
   smoothness this build exists to create.
4. **Unchanged:** the 5 s full refresh, planner reset on (re)connect,
   the whole-strip fallback for non-14 segment counts, the 2 s
   heartbeat, the encrypted session, the watchdog, the honest-status
   UI, and the slow-write telemetry. No new status field: the
   retest reads the send rate straight off the existing `frames`
   counter's delta between `GoveeStatus` lines.

### The frame budget

- Plan rate: ≤ ~7 ticks/s (one per offered capture frame).
- Per tick: one masked frame per colour group. A still scene: 0.
  A fast sweep: the 14 targets spread along the sweep; at tolerance
  5, groups run ~2 segments deep, so ~3–6 groups/tick typical,
  14 singleton groups pathological.
- Write rate: typical sweep ≈ 7 × (3–6) ≈ **20–40 writes/s**;
  the 25 ms pacing caps the wire at **40 writes/s**, above the
  typical load, so pacing does not throttle real sweeps. A
  pathological 14-group tick spreads over ≥ 14 × 25 ms = 350 ms;
  while it drains, newer frames coalesce in the mailbox, so the
  effective plan rate self-throttles toward ~3/s on adversarial
  content rather than queueing stale colours. Heartbeat adds
  0.5 writes/s. Healthy writes complete in milliseconds (the 1 s
  slow-write threshold has still never logged a completion), so the
  pacing gap, not the write itself, sets the burst span: a typical
  4-group tick lands within ~100 ms of its capture frame.

### Tests

`GoveeZonesTests.cs` re-derived for tolerance 5: the boundary checks
were already symbolic in `ColourTolerance` (exactly the tolerance is
not resent; one count more is); the grouping vectors were re-derived
(segment 1 at diffs (4,3,0) from the representative groups with it;
a target 20 counts away starts its own group); three new **sweep**
checks pin the streaming semantics — stepping one segment's target
by tolerance+1 per plan resends exactly that segment, three steps
running, each judged against the last committed colour. Local
validation before pushing: API6 check build 0 warnings / 0 errors
(warnaserror); full test suite ALL TESTS PASSED; sync-versions
`--check` clean. The TV app is untouched in this build.

### What the retest should show

Install v1.9.0 (restarts the service), log receiver running, play the
sweeping-colour test video for a few minutes. Expect: the
`GoveeStatus` frame counter advancing by **several frames per
second** during the sweep (against v1.8.2's ~1.3–1.7/s), and the
strip tracking the sweep without visible stepping or trailing.
Still scenes should still settle (the counter crawling, not racing).
The stall may still occur ~1/min — nothing here claims otherwise;
its cost is unchanged (~1.5 s + reconnect, kind-tagged in the log).
If the strip now flickers on still scenes, the tolerance is under
the capture's real jitter and the number to revisit is 5, upward by
a count or two — the log's still-scene send rate will say so.

Shipped: pushed as seven commits ending at `53208ce6` (package.json
"release: v1.9.0" at `3de852ad`); `GoveeBleOutput.cs` (47,724 bytes),
`GoveeZones.cs` (11,483 bytes) and GOVEE_NOTES.md verified byte-exact
on read-back. Build run
https://github.com/panhead2016/tizen-os-ambilight-pangovee/actions/runs/52255230028
— conclusion **success**. Default `tv-package` artifact:
`ambilight-tv-v1.9.0.wgt`, 294,869 bytes, SHA-256
`b8256386c45a800197aa81894771cec6428acfb10da883cc2bb71099ee268c19`
(matched the artifact's own SHA256SUMS-tv.txt), saved to the goal's
`files/` folder. Next step is Dalton's: install v1.9.0 (restarts the
service), log receiver running, sweeping-colour test video — then
read the `GoveeStatus` frame-rate against v1.8.2's ~1.3–1.7/s and
judge the tracking by eye.

## v1.10.0 writer thread (2026-12-28)

v1.9.0 fixed the send RATE and Dalton still saw "horrible lag". The
log acquitted the link: status deltas ~3 frames/s (triple v1.8.2's),
acks ~12–24 ms fresh, zero stalls in the window. The remaining suspect
was the one the arithmetic had been pointing at since v1.7.1: **the
worker waited for every write**. Per-write completion on this stack
was never measured directly (the 1000 ms slow-write threshold has
still never logged a completion), but v1.7.1's serial single-write
path sustained ~7 writes/s ⇒ ~140 ms per write, waited out in full,
one at a time. A zone tick's 3–6 writes therefore took ~0.4–0.9 s to
drain, and with latest-only coalescing the strip perpetually
displayed colours up to a tick old during motion. Still scenes looked
perfect; sweeps trailed. The wait-per-write was the lag.

The protocol offers no escape through framing — govee-ble-local's
wire layer confirms one colour + segment mask per 0x15 frame, and the
official app streams the same way — so v1.10.0 fixes the threading
instead: **writes can never block the colour pipeline, because the
pipeline no longer writes.**

### The architecture

- **The worker plans, and only plans.** `Offer()` → EdgeFrame mailbox
  → the worker turns each taken frame into a `GoveeDesiredState`
  (per-segment targets on the 14-layout; the whole-strip average +
  a fresh generation otherwise) and publishes it to a one-slot state
  mailbox (`GoveeWriter.cs`). It never touches a GATT write in the
  steady state. Its other jobs are unchanged: session lifecycle,
  the drop/failure handling, the 30 s status line.
- **A dedicated writer thread owns every steady-state GATT write**
  (power, brightness, colour, heartbeat). It works from a
  `WriterSession` — a per-connection object holding the GATT
  endpoints, the session cipher, the in-flight tracker, the one-shot
  queue, and a **fresh `GoveeZonePlanner` per session**, so the
  planner-reset-on-(re)connect rule is the object's lifetime: the
  writer's committed state cannot leak into a new session because
  the object that held it is discarded. `Connect()` fills the
  one-shots (power, brightness) before publishing the session; the
  writer issues them ahead of any colour.
- **Re-plan per group.** Each writer pass: declare a wedge if one is
  due; take the newest desired state; serve a due heartbeat; serve
  one-shots; then plan ONE colour group from the newest state, issue
  it, and loop to plan the next group from whatever state is newest
  by then. No group on the wire is ever older than the plan that
  produced the previous group plus one write — against the old
  design's full tick drain (~0.4–0.9 s), the trailing bound is now
  about one write latency plus the pacing floor.
- **Commit at issue.** The planner commits a group when the writer
  issues it, not when the write completes. Any write whose fate is
  worse than issued (fault, false result, wedge) fails the whole
  session, and the planner is discarded with it — an optimistic
  commit can never persist into a state the lamp isn't in. The 5 s
  full refresh bounds the one remaining gap (a frame the stack
  accepts but the lamp drops).

### The in-flight budget: 4

`MaxWritesInFlight = 4`, tracked by `GoveeWriteTracker`
(`GoveeWriter.cs`, unit-tested). A typical zone tick plans 3–6
groups, so 4 lets a whole typical tick be in the stack's hands at
once. The budget's real job is bounding failure: at most 4 tasks are
ever outstanding, the writer issues nothing more until one
completes, and tasks therefore cannot accumulate. A write
outstanding for more than the existing 1500 ms bound is declared
**wedged** by the writer's reap (checked every pass and at least
every `WriterReapMs` = 100 ms) and signalled to the worker, whose
Drop/reconnect handles it exactly as it handled the blocking wait's
timeout — the same failure, detected by inspection instead of by
sitting in the wait. A wedged write costs at most one reconnect
cycle, never a blocked pipeline: while it sits there, the planner
keeps publishing and the remaining budget keeps the strip current
until the teardown lands.

### Heartbeat scheduling

The heartbeat keeps its fixed 2 s cadence, owned by the writer and
checked **before colour in every pass**, so it can never queue
behind a colour drain: in the worst case it waits for one in-flight
slot to free (~140 ms at the observed completion rate) — two orders
of magnitude inside the lamp's ~10–11 s quiet-link patience. If the
budget is exhausted by a wedge, the heartbeat waits with everything
else, but the wedge bound (1.5 s) tears the session down long before
the lamp's patience is spent, and the reconnect re-handshakes and
resumes the cadence.

### Session writes' discipline

Power/brightness/heartbeat/colour all go through the writer: budget,
pacing floor (25 ms, now measured between **issue** times — from
completion was the serial path's bookkeeping), latency stats, and
the failure signal. The connect-time writes stay synchronous on the
worker by necessity — the CCCD subscribe and the handshake are a
request/response ritual that must complete before a session exists
to write for — but they keep the same bounded wait (`GoveeTaskWait`
at the same 1500 ms) and now record their latencies into the same
stats, so the discipline (bounded, measured, kind-tagged) is uniform
even where the thread cannot be.

### The latency measurement (brief point 4)

`GoveeWriteStats` accumulates every completed write's latency; the
30 s `GoveeStatus` line drains it and now reads e.g.
`writes=812 writeAvgMs=… writeMaxMs=…`. The stats live in the **log
line, not the status JSON**: the JSON is cumulative state the app
renders, while an interval mean/max is a measurement with
reset-on-read semantics that would need a schema + types + app
change to carry a number no surface displays. The log line is the
interval surface the service already has — every retest conclusion
so far has been read from it.

### Risks, handled explicitly

- **Teardown/dispose with writes in flight.** `EndSession()` (called
  first in `CloseClient()`, and early in `Dispose()`) unpublishes
  the session before the client is disconnected. Every completion
  captures its session and checks it is still the live one before
  touching anything: a stale completion frees nothing, records
  nothing, signals nothing. It cannot even free a slot in the new
  session's tracker — the tracker it would touch is its own
  session's, discarded with it.
- **The characteristic-Value assumption.** `TryIssue` sets
  `WriteChar.Value` immediately before the `WriteValueAsync` call
  that consumes it; the Tizen API takes the characteristic, not a
  byte array, so the stack must read the value during the call —
  with up to 4 writes in flight, the design assumes each call
  snapshots the value it was handed. The serial path never
  overlapped writes, so this is the one assumption only the TV test
  can prove. Its failure signature is unmistakable (segments showing
  each other's colours), and the remedy is one constant:
  `MaxWritesInFlight = 1` removes the overlap and keeps the whole
  restructure (planner/writer split, re-plan per group, wedge reap)
  intact.
- **No unbounded accumulation.** Outstanding tasks ≤ budget (4);
  desired states ≤ 1 (mailbox); one-shots ≤ 2 per session; the
  notification queue was already capped. Nothing in the new path
  allocates per frame beyond the state object the worker publishes.
- **Thread-safety.** The state hand-off is an Interlocked swap of an
  immutable object; the tracker and stats are lock-guarded pure
  classes; the cipher is shared between the writer (encrypt) and the
  notification handler (decrypt) and is safe for it (per-call RC4
  schedule clone — see GoveeCryptoTests); the planner is touched
  only by the writer; the failure signal is first-wins via
  Interlocked.CompareExchange and wakes the worker, which remains
  the only thread that tears down (the watchdog's Drop is unchanged
  and still serialized under the teardown lock).
- **What is NOT proven here.** The threading itself — that the Tizen
  stack completes overlapped NoResponse writes correctly and that
  the trailing is gone — is hardware-proven only. The unit tests
  cover the pure bookkeeping the threading relies on
  (`GoveeWriterTests.cs`, 20 checks: mailbox newest-wins / take /
  clear; stats drain semantics + clamping; tracker budget refusal,
  completion freeing, wedge = oldest past the bound at the exact
  boundary, clear). Local validation before pushing: API6 check
  build 0 warnings / 0 errors (warnaserror), full suite ALL TESTS
  PASSED, protocol check clean. The TV app is untouched.

### What the retest should show

Install v1.10.0 (restarts the service), log receiver running,
sweeping-colour test video for a few minutes, then judge:

1. **Tracking**: the strip follows the sweep with no visible
   trailing or stepping — the plan on the wire is never more than
   ~one write latency behind the picture.
2. **The latency distribution, at last**: `GoveeStatus` lines carry
   `writes=… writeAvgMs=… writeMaxMs=…` per 30 s. Expect an average
   in the low hundreds of ms at most (the ~140 ms arithmetic) and a
   max under the 1000 ms slow-write threshold; if the average comes
   back in single digits instead, the serial path's cost was the
   waits themselves stacking, and the writer removes even more lag
   than the arithmetic promised.
3. **Stall behaviour unchanged**: a wedge still costs ~1.5 s +
   reconnect, kind-tagged (`GATT write (colour) did not complete
   within 1500 ms`); the watchdog and the honest-status grace are
   untouched.
4. **The Value-snapshot check**: on the split red/blue orientation
   picture, segments must show their OWN colours — any cross-talk
   between segments is the assumption failing, and the follow-up is
   `MaxWritesInFlight = 1`, not a redesign.

Shipped: pushed as nine content commits ending at `d0dc9e7f`
(package.json "release: v1.10.0" at `ddb709b8`), then this section's
notes commit; `GoveeBleOutput.cs` (64,319 bytes), `GoveeWriter.cs`
and `GoveeZones.cs` verified byte-exact on read-back. Build run
https://github.com/panhead2016/tizen-os-ambilight-pangovee/actions/runs/52257453984
— conclusion **success**. Default `tv-package` artifact:
`ambilight-tv-v1.10.0.wgt`, 297,509 bytes, SHA-256
`8e4bda8b343cf94831292d8e693315173a9b989b69897345b964e124e4add650`
(matched the artifact's own SHA256SUMS-tv.txt), saved to the goal's
`files/` folder. Next step is Dalton's: install v1.10.0 (restarts
the service), log receiver running, sweeping-colour test video —
then read the tracking by eye, the `GoveeStatus` latency figures
(`writes=` / `writeAvgMs=` / `writeMaxMs=`), the stall count, and
the split-picture segment cross-check from the retest list above.

## v1.10.1 serial writes (2026-12-28)

The v1.10.0 retest answered both open questions, and split them:
the writer thread works, and the in-flight budget of 4 does not.

**The latency distribution, measured at last.** The writer's
throughput exploded (one 30 s `GoveeStatus` window: 1,444 writes,
the frames counter up 1,416 in the same window), and the new
telemetry gave the first true per-write distribution:
**writeAvgMs=3**, writeMaxMs=192 in the busiest window, 24/48 ms in
later ones. Writes on this stack are FAST. The ~140 ms per-write
figure the whole v1.10.0 design was reasoned from — arithmetic off
v1.7.1's serial throughput — was wrong: the serial path's ~7
writes/s was the waits stacking (waits, pacing measured from
completion, mailbox turnaround), not the stack's completion time.
The lag diagnosis itself still stands (v1.9.0's strip did trail,
and the writer restructure did remove the wait-per-write), but the
constant the restructure spent on overlap bought insurance against
a cost that does not exist.

**The wedge storm.** With 4 writes in flight the session dropped
five times in its first ~70 s — `GATT write (colour) did not
complete within 1500 ms` at 02:36:40, 02:36:51, 02:36:55, 02:37:31
and 02:37:49 CST, each healed by a ~2 s reconnect — against the
serial v1.8.x builds' ~1 wedge/min, and the session stabilised on
its own after ~02:37:51. This is the failure the v1.10.0 notes
pre-named for the characteristic-Value assumption: overlapped
`WriteValueAsync` calls on the same characteristic interfere on
this stack, and some of their tasks never complete. (The other
predicted symptom — segments showing each other's colours — was
not separately reported; the wedges alone convict the overlap.)
Dalton's verdict on the test video was "still laggy", consistent
with five freeze/reconnect cycles inside the first minute.

**The remedy is the one constant the notes promised.**
`MaxWritesInFlight` 4 → 1 in `GoveeBleOutput.cs`; the constant's
comment and the `TryIssue` / heartbeat comments now carry the
measured rationale instead of the falsified arithmetic. Everything
else is v1.10.0 unchanged — writer thread, one-slot mailbox,
re-plan per group, heartbeat-before-colour, telemetry, watchdog,
1500 ms bound. At writeAvgMs=3 plus the 25 ms pacing floor, serial
issue still allows ~35 writes/s, an order of magnitude above the
zone planner's needs, so throughput stays high while no two
writes can ever be outstanding on the characteristic at once. The
tracker tests are untouched: they construct `GoveeWriteTracker`
with their own budgets (2, and 4 for the oldest-first wedge
ordering) to exercise the class, and never pinned the production
constant.

**What the retest should show.** Install v1.10.1 (restarts the
service), log receiver running, sweeping-colour test video:

1. **No early-session wedge storm**: the first minute — v1.10.0's
   killing field — should run without a drop; over a longer watch,
   wedges should be back to at most the serial builds' ~1/min
   stack baseline, or below.
2. **Tracking stays fluid**: the writer's re-plan-per-group and
   the ~35 writes/s serial ceiling keep the plan on the wire at
   most a few tens of ms behind the picture; `GoveeStatus` should
   still show writeAvgMs in single digits.
3. **The split picture** still confirms segments show their own
   colours (with serial writes the cross-talk question is moot,
   but the orientation check stands).

Local validation before pushing: API6 check build 0 warnings /
0 errors (warnaserror), full suite ALL TESTS PASSED, protocol
check clean, `sync-versions --check` clean. The TV app is
untouched.

Shipped: pushed as five commits — `GoveeBleOutput.cs` at
`5d35d536`, the version sync (`config.xml` `918d83b1`,
`tizen-manifest.xml` `1a2941ff`, package.json "release: v1.10.1"
at `d8106578`), then this section's notes commit at `85611740`;
`GoveeBleOutput.cs` (65,212 bytes) and this file verified
byte-exact on read-back. Build run
https://github.com/panhead2016/tizen-os-ambilight-pangovee/actions/runs/52259047568
— conclusion **success**. Default `tv-package` artifact:
`ambilight-tv-v1.10.1.wgt`, 297,513 bytes, SHA-256
`8992d08a90185f2ff23afa5695d6fe7c9bba50beed6e3cd7e735f55ed3fcb4f5`
(matched the artifact's own SHA256SUMS-tv.txt), saved to the
goal's `files/` folder. Next step is Dalton's: install v1.10.1
(restarts the service), log receiver running, sweeping-colour
test video — then read the first minute for a wedge storm that
should no longer exist, the `GoveeStatus` write figures, and the
tracking by eye.

## v1.11.0 abandon wedges (2026-12-28)

Every build of the encrypted era died the same death, and v1.11.0 is
the build that stops avenging it. The premise the whole wedge policy
rested on — one stuck write means a dead session — was measured to
death over one night and found false: the wedge is per-write
roulette on this Tizen stack, the lamp is innocent, and every
reconnect was self-inflicted. This build makes wedged writes free:
the writer abandons them in place and carries on; the session is
judged only by the lamp.

### The measurement (full-night log analysis, all builds, Dalton's TV)

Drops per build: **v1.7.1: 5, v1.8.0: 3, v1.8.1: 3, v1.8.2: 1,
v1.9.0: 2, v1.10.0: 6, v1.10.1: 4 (in 44 s)**. Every drop in the
encrypted era is the same event — one colour write not completing
within the bound — and the rate tracks the WRITE count, not the
scheduling:

- v1.10.0 stormed during its high-rate opening (sweep + full paint,
  ~30–47 writes/s), then ran 02:37:51→02:46:52 — **nine minutes,
  zero drops** — at ~1 write/s (static content: heartbeats + the 5 s
  refresh), then dropped again when the sweep restarted.
- Serial (v1.10.1) vs overlapped (v1.10.0), paced vs unpaced, 1.5 s
  vs 6 s bounds: the wedge rate per write does not move. The model
  that fits every build: **each write independently has ~0.1–0.3%
  chance of never completing (≈1 wedge per 300–900 writes)**.
- Writes that complete do so in ~3 ms (v1.10.0's telemetry:
  writeAvgMs=3). The lamp keeps acking around wedges — ack ages stay
  in the tens of ms during active sessions — and only drops the link
  when traffic STOPS entirely for ~10 s (the v1.7.0 lesson). Nothing
  about a wedge implicates the lamp or the link.

### The redesign (writer path; v1.10.x architecture retained)

1. **Abandon, don't drop.** The writer's reap
   (`GoveeWriteTracker.TryAbandon`) now REMOVES a write outstanding
   past the existing 1500 ms bound and hands back the rollback
   descriptor recorded at issue (kind, segment mask, strip
   generation, one-shot frame). The writer frees the slot, logs
   **`GoveeWriteAbandoned`** (kind + outstanding ms + the guard's
   counts), rolls the commit back — zones: `GoveeZonePlanner.
   Uncommit(mask)` returns the carried segments to unknown, so the
   next plan resends them; whole-strip: the paint's generation is
   unmarked, so the current state repaints — and CONTINUES the
   session. A wedged write costs one missed frame-group (~one plan
   cycle to repair), nothing more. The abandoned task is never
   awaited again; `TryIssue`'s existing continuation
   (`OnWriteCompleted`) now branches on the tracker's answer: an id
   with no entry is a late finish of an abandoned write — its fault
   is observed (no unobserved-exception noise) and the completion is
   swallowed whole: no stats (its "latency" would be fiction), no
   progress, no failure signal, no slot freed twice.
2. **The link is judged only by the lamp.** With the wedge gone from
   the failure path, session death requires traffic evidence: the
   watchdog trips when NO notification and NO write completion has
   arrived for its threshold — which is what its progress definition
   already was (Record is only ever called for a notification or a
   completed write); v1.11.0 changes its ROLE, not its inputs, and
   its Drop reason now says so (`no lamp traffic for {stallMs} ms
   (last progress: {kind})`, surfaced on the `GoveeDisconnected`
   line). The GATT `ConnectionStateChanged` disconnect path stays as
   an independent immediate signal, as today. **Threshold stays
   10 s**: the heartbeat cadence is 2 s (10 s = five missed beats),
   the lamp itself drops a quiet link at ~10–11 s, so 10 s of total
   silence means the lamp has given up or is about to; sooner would
   fire on transient stack slowness (writes have sat outstanding for
   seconds in healthy sessions), later would only delay the
   reconnect past the lamp's own patience.
3. **Cluster guard** (`GoveeAbandonGuard`, per-session, pure +
   unit-tested): **4 consecutive abandons** with no completion
   between them → Drop/reconnect immediately, with a distinct reason
   (`Govee write queue jam: …`). The discriminator is consecutiveness,
   not rate. In a queue-jam every write wedges, so abandons arrive
   back-to-back at the 1500 ms bound's cadence and the guard fires
   ~6 s after the first wedge — ahead of the traffic watchdog, which
   the jam would trip anyway at 10 s (and which a stray notification
   could hold off; nothing holds the guard off except a completion,
   and a completion is exactly what a jam never produces). Under the
   measured roulette the false-fire probability is ~(1/300)³ ≈
   4×10⁻⁸ per abandon. The brief's example threshold — >5 abandons
   in 30 s — was evaluated and rejected as the trigger: at a sweep's
   ~40 writes/s a 30 s window holds ~1200 writes, the roulette alone
   expects ~4 abandons in it at the pessimistic rate, and P(≥6) ≈
   21% per window — it would false-fire on exactly the content the
   abandon design exists to save. The trailing 30 s window count is
   still tracked and printed (in the abandon log line and the jam
   reason), as a rate record, not a trigger.
4. **Heartbeats** get the same abandon treatment: a wedged beat is
   abandoned, the next is due 2 s after the previous ISSUE
   (NextHeartbeatTicks is set at issue, not at completion), so beats
   keep being attempted at ~2 s spacing while every one wedges. The
   arithmetic the brief asked to verify: with only heartbeats
   flowing, beats issue at t, t+2, t+4 and are abandoned at t+1.5,
   t+3.5, t+5.5 — three consecutive abandoned heartbeats inside
   ~6 s, while the traffic watchdog (last progress before t) trips
   at t+10 s: the wedges never trip anything themselves; silence
   does. In a real jam the cluster guard fires first anyway (~6 s,
   point 3), because colour writes interleave with the beats and
   every abandon counts toward the same run.
5. **One-shots** (power, brightness) are the one write whose loss is
   not self-correcting — a lost power frame leaves the lamp off for
   the whole session — so an abandoned one-shot is re-queued and
   retried ahead of colour (single retry slot on the session;
   sufficient because MaxWritesInFlight = 1 means at most one
   one-shot can be awaiting retry, and it is re-issued before any
   other one-shot can begin). The cluster guard bounds the retry
   loop: a stack that wedges every one-shot trips the guard in ~6 s
   and the reconnect re-runs the whole ritual.
6. **Unchanged:** zones/tolerance 5/pacing 25 ms, the 5 s refresh,
   the encrypted session, the honest-status UI, the status JSON
   (no schema change — the abandon count rides the `GoveeStatus` log
   line, per interval, like the latency stats), and the connect-time
   synchronous ritual: the CCCD subscribe and the handshake keep
   their bounded waits and fatal-on-timeout semantics. A session
   that cannot be ESTABLISHED is a different failure from a write
   that wedges mid-stream, and it is still treated as one.

`GoveeStatus` gains **`abandons=N`** per 30 s interval (drained from
`GoveeWriteStats` alongside the latency figures): the retest's key
number, read against `writes=` — their ratio is the live wedge rate.

### The bounded cost of abandoned tasks

An abandoned write leaves one `Task<bool>` — plus its continuation
registration — in the stack's hands, un-awaited by us. Worst case by
the measured rates: a sustained 40 writes/s for an hour is 144,000
writes; at the pessimistic 1-per-300 wedge rate that is ~480
abandoned tasks/hour (at 1-per-900, ~160/hour; real content sits far
below the cap — a static scene writes ~0.5/s, a handful of abandons
per hour). Each is a small object graph (task + closure + the
captured session), a few hundred bytes — well under 1 MB/hour at the
worst bound, and the accumulation is not a new class of leak:
v1.7.0–v1.10.1 created the same objects on every teardown (each Drop
abandoned the in-flight task to a disposed client); this build lets
them accrue at the wedge rate instead of the reconnect rate. No cap
was added: the only honest cap on abandons per session is a drop
threshold, which is precisely the cluster guard's job for the
pathological case. If the stack later completes or faults an
abandoned task, its continuation runs, finds no tracker entry, and
the object becomes collectable; a reconnect discards the session the
closure captures.

### Tests

`GoveeWriterTests.cs` extended in the suite's style: the reap
(abandon at past-the-bound only — never at exactly the bound; the
oldest first, one per call; the slot freed; the descriptor's
kind/mask/generation/retry-frame carried through; a completed write
can never be abandoned; a late completion finds no entry), the
stats' abandon drain, and the guard (consecutive accumulation, a
completion ending the run, the 4th consecutive abandon firing, the
window ageing out). `GoveeZonesTests.cs`: `Uncommit` — exactly the
carried segments replan, a recommitted group is stable, uncommitting
everything repaints everything. `GoveeWatchdogTests.cs`: the traffic
inputs — a write completion alone and a lamp notification alone each
keep the session judged alive; silence from both is the only trip.
Local validation before pushing: API6 check build 0 warnings /
0 errors (warnaserror); full test suite ALL TESTS PASSED;
sync-versions `--check` clean. The threading itself — the reap
racing real completions on the real stack — is hardware-proven only,
as with every writer build.

### What the retest should show

Install v1.11.0 (restarts the service), log receiver running,
sweeping-colour test video for several minutes, then a longer
ordinary watch:

1. **No freeze on a wedge.** `GoveeWriteAbandoned` lines may appear
   — at the measured rate, roughly one per 300–900 writes (a fast
   sweep: one per ~10–45 s of full-motion content) — but each costs
   only its frame-group: the affected segments resend on the next
   plan, ~140 ms later. The strip never freezes, never re-handshakes.
2. **No `GoveeDisconnected` for a wedge.** Disconnects should now
   mean something: the traffic watchdog (`no lamp traffic for …`),
   a queue jam (the guard's reason), or the link event — each rare
   and each real.
3. **The live wedge rate**: `GoveeStatus` `abandons=` against
   `writes=` per 30 s — expect a ratio at or below ~1/300 during
   sweeps and ~0 in static scenes.
4. **The long watch is the real gate** (Dalton's "perfect" bar): a
   movie-length session with the strip tracking throughout and a log
   whose only blemishes are isolated `GoveeWriteAbandoned` lines.

Shipped: pushed as ten commits ending at `3f28089a` (package.json
"release: v1.11.0" at `a527c752`); `GoveeBleOutput.cs` (74,419
bytes), `GoveeWriter.cs`, `GoveeZones.cs`, `GoveeWriterTests.cs` and
this file verified byte-exact on read-back. Build run
https://github.com/panhead2016/tizen-os-ambilight-pangovee/actions/runs/52261417311
— conclusion **success**. Default `tv-package` artifact:
`ambilight-tv-v1.11.0.wgt`, 298,438 bytes, SHA-256
`97841942fe9575ce3b565ae16b03ae4db28ad22df2f021a448e86f92d503d731`
(matched the artifact's own SHA256SUMS-tv.txt), saved to the goal's
`files/` folder. Next step is Dalton's: install v1.11.0 (restarts
the service), log receiver running, sweeping-colour test video —
then read the log for `GoveeWriteAbandoned` lines WITHOUT
`GoveeDisconnected` lines, the `abandons=`/`writes=` ratio on the
`GoveeStatus` lines, and the strip never freezing; the gate after
that is the movie-length watch.

## v1.12.0 interpolation (2026-12-28)

v1.11.0 killed the freezes and Dalton's retest split the verdict
cleanly in two: "didnt look frozen at all" — and "still laggy". The
log backs both halves. The v1.11.0 test session had **zero
`GoveeDisconnected`** (the first all night), exactly **2
`GoveeWriteAbandoned`** absorbed invisibly, ~30 writes/s during the
sweep, writeAvgMs 3–4, abandons ≈ 1 per 600 writes. Nothing was
stalling, dropping or waiting — and the strip still stepped, because
the only colours it was ever sent were the capture's own snapshots:
targets arrive at ~7 Hz (one per ~140 ms), and between snapshots the
lamp held the last one, then jumped. The lag Dalton saw was the
frame rate of the source, rendered faithfully. v1.12.0 renders the
frames BETWEEN the snapshots.

### The design: plan from working colours, not targets

A new pure piece, `GoveeInterpolator` (`GoveeWriter.cs`), sits
between the desired state and the planner in the writer:

- The worker still publishes targets exactly as before (per-segment
  colours on the 14-layout; the average + generation otherwise). A
  taken state now **aims the session's easer** (`SetTargets`); the
  writer plans from the easer's **working colours**.
- On a fixed tick the working colours chase the target (below), and
  the existing machinery does the rest unchanged: the zone planner
  diffs/groups the working colours against its committed record
  (tolerance 5), so a gliding segment is resent as its working
  colour travels, grouped with neighbours gliding the same way; the
  whole-strip fallback paints its working colour on the same
  tolerance rule (plus an exact paint when the glide settles — see
  below).
- Per session, like the planner: `WriterSession` carries a zone
  easer (segmentCount × 3 channels) built exactly when the planner
  is, and a strip easer (3 channels) always. A fresh session's
  easers have no target, so the first target snaps wholesale and the
  first paint is exact — no glide in from black at connect.

### The easing numbers, and why

- **Fraction: close HALF the remaining gap per tick**, per channel,
  minimum one count, never overshooting. The largest gap that glides
  at all is the snap threshold (96, below): from 96 counts the
  working colour is **within the planner's tolerance (5) in 5 ticks
  and exact in 8** — the step sequence is pinned in the tests
  (48, 24, 12, 6, 3, 1, 1, 1). Typical per-frame target movement on
  a sweep (~20–40 counts) settles within tolerance in 3–4 ticks.
  A quarter-step fraction — the obvious gentler choice — was
  rejected on its tail: the same 96-count gap needs ~15 ticks to
  reach tolerance, a ~375 ms settle that would itself read as the
  trailing this build exists to end. Half still yields 5–8 distinct
  in-between colours on a full gliding ramp where the old path
  showed one step.
- **Tick: 25 ms** — deliberately the write-pacing floor's number.
  Stepping faster than writes can be issued would compute colours
  the wire cannot carry; at the same rate, each tick's plan issues
  at the pacing rate and the next tick re-plans from the newest
  working colour. The writer's sleep honours the tick while an
  easer is mid-glide (`WriterWaitMs`: wake for the next tick) and
  returns to the 100 ms reap cadence once settled. The step itself
  is clock-gated inside the drain, so passes woken by completions
  or publishes cannot speed the glide up.
- **Scene-cut snap: max per-channel delta > 96 within a segment.**
  Above that, the segment's working colour jumps straight to the
  new target at `SetTargets` time — a hard cut lands in the first
  write that carries it, no glide. The threshold is per segment (a
  cut changing half the frame snaps that half; the rest glides) and
  sits well above motion: at ~7 fps, a 96-count move inside one
  capture interval means ramping full scale in ~0.38 s, faster than
  sweeps and pans in test content or broadcasts (a hue wheel's
  fastest channel moves ≲30 counts per frame), so motion never
  trips it. A cut at or under the threshold glides for at most
  ~200 ms — and the smaller the cut, the less a glide can smear,
  which is why the boundary is safe where it is. A retarget
  mid-glide is judged the same way against the CURRENT working
  colour: a new target within the threshold redirects the glide
  from where it stands (no teleport); past it, it snaps (a cut is
  a cut, even mid-glide).

### Idle stays idle

Settled is a real state, not a slower churn: when every working
colour equals its target and the planner has nothing within
tolerance to send, the writer issues nothing — the session falls
back to heartbeats (0.5/s) plus the planner's 5 s full refresh,
the same ~1 write/s quiet profile v1.11.0's static windows showed
(~20–30 writes per 30 s status interval). Interpolation spends
writes only while colours are actually travelling. The strip path
keeps one refinement: when its glide settles on a colour the lamp
holds only within tolerance, one exact paint lands, so the strip
comes to rest showing the target itself; the zones path gets the
same exactness from the 5 s refresh, as before.

### Abandon coherence (v1.11.0 machinery, unchanged shape)

An abandoned write's rollback now composes with the glide instead
of fighting it. A zone group's descriptor still carries its mask
(and generation −1; a strip paint carries its paint sequence
number — that is the discriminator `HandleAbandoned` branches on).
`Uncommit(mask)` returns the carried segments to unknown, so the
next plan resends them — planned from the easer's CURRENT working
colour, not the colour the abandoned write carried: by the time a
wedge is reaped (1.5 s) the glide has long moved on, and the
resend takes the strip to where it should be now. A strip paint's
abandon forgets the painted colour (`StripPaintedKnown = false`),
and the current working colour repaints next pass. One-shots,
heartbeats, the cluster guard and the traffic watchdog are
untouched.

### Telemetry

`GoveeStatus` gains **`interp=N`**: the interpolation ticks in the
interval that actually moved a colour (drained like the write
stats). During a sweep it should read in the hundreds per 30 s
(up to ~1200 at the 25 ms tick, bounded by how long colours keep
travelling); in a settled scene it reads 0 while `writes=` idles
at the heartbeat/refresh trickle. The status JSON is unchanged.

### Tests

`GoveeWriterTests.cs` gains the interpolator suite (15 checks):
fresh-easer stillness; first-target snap; the exact convergence
sequence from the largest gliding gap (within tolerance at step 5,
exact at step 8, settled and still afterwards); a downward glide's
monotonicity and no-overshoot; the snap boundary (96 glides, 97
snaps); per-segment independence (one segment snaps while its
neighbour glides, in a single `SetTargets`); per-channel
independence with the exact intermediate colours; mid-glide
retarget without teleport, and mid-glide snap; the 14-segment
easer's construction and first paint. Local validation before
pushing: API6 check build 0 warnings / 0 errors (warnaserror);
full test suite ALL TESTS PASSED; protocol check clean;
sync-versions `--check` clean. The threading itself — the tick
racing real completions and publishes on the real stack — is
hardware-proven only, as with every writer build.

### What the retest should show

Install v1.12.0 (restarts the service), log receiver running, and
play a test video with BOTH kinds of content — a sweeping/panning
sequence and hard scene cuts:

1. **Sweeps glide.** The strip moves continuously with the
   picture — no visible stepping between the capture's snapshots,
   no return of trailing. `GoveeStatus` during the sweep:
   `interp=` in the hundreds per 30 s, `writes=` at the v1.11.0
   sweep rate or a little above (each tick's groups are real
   writes; the pacing floor still caps the wire at 40/s).
2. **Cuts land instantly.** A hard scene change takes the strip
   with it in one step — no smearing glide across the cut. (Cuts
   whose per-segment change is ≤96 counts on every channel glide
   for ≤200 ms by design; judge the big cuts.)
3. **Nothing regressed.** `GoveeDisconnected` stays at zero;
   `abandons=` stays ≈1 per 300–900 writes and invisible; a
   static scene settles to `interp=0` and the ~1 write/s idle.
4. **The long watch remains the gate** (Dalton's "perfect" bar):
   a movie-length session, tracking throughout, gliding on motion
   and snapping on cuts, with a log whose only blemishes are
   isolated `GoveeWriteAbandoned` lines.

Shipped: pushed as six content commits ending at `1e860902`
(package.json "release: v1.12.0"), then this section's notes
commit; `GoveeBleOutput.cs` (83,992 bytes), `GoveeWriter.cs`
(22,778 bytes) and `GoveeWriterTests.cs` (16,955 bytes) verified
byte-exact on read-back. Build run
https://github.com/panhead2016/tizen-os-ambilight-pangovee/actions/runs/52264034429
— conclusion **success**. Default `tv-package` artifact:
`ambilight-tv-v1.12.0.wgt`, 299,420 bytes, SHA-256
`6cecd35f06b5ec91e18891af2830c8da64452d178feb53060fd3ee768fda3595`
(matched the artifact's own SHA256SUMS-tv.txt), saved to the goal's
`files/` folder. Next step is Dalton's: install v1.12.0 (restarts
the service), log receiver running, sweeping-colour test video
plus a scene-cut check — then read the tracking by eye against
the retest list above, with `interp=` and the disconnect count
from the log behind it.

## v1.12.1 abandon bound (2026-12-28)

v1.12.0's retest split the verdict again, and this time the split
indicted a constant, not a design. Dalton's video verdict: "Horrible.
Literally so off sync." The log underneath it was the healthiest of
the night — **zero `GoveeDisconnected`**, interpolation active
(`interp=` 320–766 per 30 s) — yet frame-sampled comparison of the
screen's edge hue against the wall glow showed the strip trailing by
a **variable ~0 to ~1.5 s, worst early in fast motion**. The session
also logged **26 `GoveeWriteAbandoned` in ~2 min of sweeping**
(against 2 in the whole v1.11.0 session — interpolation's constant
write stream buys proportionally more roulette tickets), and
writeAvgMs rose 3–4 → 7–8.

### The mechanism: the abandon bound IS the stale window

Under the v1.11.0 abandon design, a wedged write's segment group is
not resent until the writer's reap fires — and the reap fired at the
**1500 ms** bound, a figure inherited from the drop era, when the
same constant also timed the blocking wait before a reconnect and
caution was warranted. So each wedge parked its group at a stale
colour for up to ~1.5 s while the glide moved on without it. On the
test gradient — a full rainbow in ~2.5 s — a group held the full
bound displays a colour **~216° wrong**, and with 26 wedges in two
minutes some group was almost always in the penalty box, the stale
patch hopping around the strip. That variable 0–1.5 s trail is the
single largest lag term in the system: capture contributes ~140 ms,
the glide ~100–200 ms, writes ~3–8 ms — the bound contributed up to
1500.

### The change: split the constant, reap at 200 ms

`WriteTimeoutMs` did double duty (connect-time blocking wait +
steady-state abandon bound), so v1.12.1 splits it:

- **`AbandonBoundMs = 200`** (new, `GoveeBleOutput.cs`) — the
  writer's reap (`Tracker.TryAbandon`) now uses this and only this.
- **`WriteTimeoutMs = 1500`, unchanged** — the connect-time ritual
  keeps its semantics exactly: the CCCD subscribe write and
  `WritePacket` (the handshake writes) still fail the connect at
  1500 ms. A session that cannot be ESTABLISHED is still a different
  failure from a write that wedges mid-stream.

Justification against the measured latency distribution
(v1.10.0–v1.12.0 telemetry): healthy writes complete at a **3–8 ms
mean** with a **typical interval max of 24–80 ms**. A write silent
at 200 ms is ~25–60× the healthy mean — not slow, wedged. The one
outlier on record, a single **352 ms** completion in v1.12.0's
busiest early window, does not argue for a larger bound: 250 or
300 ms would still falsely abandon it (352 > 300) while charging
every true wedge 25–50% more stale time, and covering it outright
(~400 ms) would double the stale window to save one redundant
resend. A false abandon is nearly free by design — the late
completion is swallowed whole (v1.11.0), and the rollback resends
the easer's CURRENT working colour, which by reap time is what the
lamp should show anyway. A true wedge's cost is exactly the stale
window. The asymmetry decides: **200 ms**. Worst-case staleness per
wedge is now ~200 ms + one reap cadence (~25 ms mid-glide, ≤100 ms
settled) instead of ~1.5 s.

### Knock-on re-derivations (no logic changed)

- **Cluster guard.** In a queue-jam, abandons now arrive at the
  200 ms cadence, so ClusterLimit (4) consecutive abandons fire
  **~0.8 s** after the first wedge (was ~6 s) — still ~12× ahead of
  the traffic watchdog's 10 s, which remains the slower backstop
  the guard exists to beat. The false-fire math is **count-based,
  not time-based, and unchanged**: P(4 in a row) ≈ p³ per abandon,
  where p is the per-write abandon probability. The shorter bound
  adds a false-abandon term to p — P(a healthy write exceeds
  200 ms), which the measured distribution puts at ≲1/2000 (one
  352 ms sample in thousands of writes) — leaving p dominated by
  the ~1/300–1/900 true-wedge rate and the false-fire probability
  at ~4×10⁻⁸ per abandon, as before.
- **Heartbeat arithmetic.** Beats still issue at t, t+2 s, t+4 s
  (due 2 s after the previous ISSUE); a wedged beat is now
  abandoned at ~t+0.2 instead of t+1.5, so three consecutive
  abandoned heartbeats span ~4.2 s of issues — still inside the
  traffic watchdog's 10 s of silence, and wedges still trip nothing
  themselves. In a real jam the cluster guard fires first (~0.8 s),
  as before, only sooner.
- **Tests.** The tracker takes the bound as a parameter, so the
  reap checks in `GoveeWriterTests.cs` now run at the production
  value (200, with the boundary timestamps re-derived: no abandon
  at exactly 200, abandon at 201 with `OutstandingMs == 201`, the
  younger write abandoned at its own 201). The guard checks are
  untouched — consecutiveness and the 30 s window are
  bound-independent.

### What the retest should show

Install v1.12.1 (restarts the service), log receiver running, the
same sweeping-colour test video:

1. **The trail collapses.** An abandoned group now resends within
   ~0.2 s; on the fast rotating gradient the wall glow should track
   the screen within a fraction of a second everywhere — no patch
   sitting a quarter-rainbow behind while its group waits out the
   old 1.5 s.
2. **Abandons may read slightly more frequent** in the log — the
   200 ms bound also catches the rare merely-slow write — and that
   is the trade working as intended: each one costs one resend,
   not 1.5 s of wrong colour. `GoveeDisconnected` stays at zero;
   the cluster guard stays silent (4 consecutive abandons would
   now surface within ~0.8 s if a real jam ever occurred).
3. **Nothing else moved:** the glide, the snap, the idle profile,
   the connect ritual and the watchdog are byte-for-byte the
   v1.12.0 behaviour outside the reap call and its comments.

Shipped: pushed as six content commits ending at `db9fe5a5`
(package.json "release: v1.12.1"), then this section's notes
commit; `GoveeBleOutput.cs` (86,512 bytes), `GoveeWriter.cs`,
`GoveeWriterTests.cs`, `package.json`, `tv/ui/config.xml` and
`tv/service/tizen-manifest.xml` verified byte-exact on read-back.
Local validation before pushing: API6 check build 0 warnings /
0 errors (warnaserror); full test suite ALL TESTS PASSED; protocol
check clean; sync-versions `--check` clean. Build run
https://github.com/panhead2016/tizen-os-ambilight-pangovee/actions/runs/52266159868
— conclusion **success**. Default `tv-package` artifact:
`ambilight-tv-v1.12.1.wgt`, 299,436 bytes, SHA-256
`6c2ea49dc5aeeca5862d8627b3cef46cb5880b39f0bc906851fce33a5fc70578`
(matched the artifact's own SHA256SUMS-tv.txt), saved to the goal's
`files/` folder. Next step is Dalton's: install v1.12.1 (restarts
the service), log receiver running, the sweeping-colour test
video — then judge the tracking by eye against point 1 above,
with the abandon count and the disconnect count from the log
behind it; the gate after that remains the movie-length watch.

## v1.13.0 send less, send exact (2026-12-28)

v1.12.1's retest produced the cleanest split verdict of the project,
and it acquits almost everything: Dalton's video showed the strip
faint, smeared, barely tracking the fast rotating gradient — and his
follow-up static test answered the obvious question: **"yeah color
looks great on solids."** The lamp displays perfectly when the
stream settles. The log agrees there was nothing left to blame on
the connection: the v1.12.1 session had **zero `GoveeDisconnected`**,
~32 writes/s sustained, writeAvgMs 7–8, the lamp acking at 12–16 ms.
Lamp, protocol, encrypted session, brightness: all acquitted. The
disease is specifically our fast-content stream — and the cure is
the opposite of the direction the last three builds pushed.

### The rate history (every build, one table)

| Build | Colour send profile | Dalton's verdict |
| --- | --- | --- |
| v1.7.1 | whole-strip, ~7.5 writes/s | "followed the picture" |
| v1.8.0 | zones, delta-only, sparse | "working great" |
| v1.12.0 | 10–24 writes/s + easer intermediates | bright, but "literally so off sync" |
| v1.12.1 | ~32 writes/s + easer intermediates + ~3× resend traffic | dim, smeared, barely tracking; solids perfect |

The two rates Dalton ever praised are the two slowest. Every build
since v1.11.0 pushed the rate up — writer re-plans, interpolation
ticks, a shorter abandon bound buying more resends — and every step
up read worse on fast content, while statics stayed perfect
throughout. The lamp is a device that wants to be told a colour and
left alone with it briefly; flood it and it smears.

### The easer was the wrong direction for this lamp — plainly

Interpolation is removed from the send path, for two compounding
reasons. First, the flood: the glide's whole value proposition is
MORE writes (an in-between colour every 25 ms per moving segment),
and more writes is precisely what this lamp punishes. Second, the
chord problem: the easer eases per-channel in RGB space, so a
segment travelling from one saturated hue to another passes through
the desaturated chord between them — greyish, dimmed intermediates
that are nobody's target colour. At the send rates the glide needs,
the strip spends most of a fast transition LIVING in those in-between
states instead of flashing through them: mud, rendered faithfully,
at 40 frames a second. On a lamp that displays a settled exact
colour perfectly, the right stream is fewer, exact colours — the
capture's own — at a pace it can land. `GoveeInterpolator` is NOT
deleted (the project's nothing-deleted convention): it stays in
`GoveeWriter.cs`, commented as retained-but-unwired with the reason,
and its test suite stays with it, pinning arithmetic that is proven
if a future lamp ever wants it. Nothing in the send path consults it.

### The build

1. **Exact planning restored.** The writer plans from the newest
   desired state's exact colours, as in v1.11.0: zones plan from
   `Current.SegmentTargets` (planner tolerance 5 and grouping
   unchanged); the whole-strip fallback paints on every fresh
   publish (the generation rule — a state whose generation differs
   from the last painted one is painted, exactly; an abandoned paint
   unmarks the generation so the current state repaints). The
   v1.12.0 strip refinements that existed to serve the easer
   (tolerance-gated working-colour paints, the settle-exact paint,
   the paint sequence numbers) go with it.
2. **The cap: `GoveeColourCap`** (new, pure, in `GoveeWriter.cs`).
   One colour slot per **100 ms — 10 colour writes/second, total**
   across zone groups and strip paints. The gate is a single
   deadline, not a token bucket: the writer peeks (`IsOpen`) when a
   group is planned and ready; on a successful issue it consumes the
   slot (`Consume`), and the next opens 100 ms after that issue.
   Asking never consumes, so a colour write that fails to issue
   because the in-flight budget was busy (a heartbeat in flight)
   does not waste the slot; and slots are never banked — after a
   quiet stretch the gate is simply open, with no catch-up burst.
   **Coalescing is the mailbox's, as always:** a group that finds
   the slot closed is not queued — the drain pass ends, and the
   next slot re-plans from whatever state is newest then, so the
   cap sheds superseded intermediate states and nothing stale is
   ever drained. A repaint's dirty groups spread across
   consecutive slots in planner order (planner order is segment
   order; re-planning between slots only shrinks the dirty set as
   commits land), so a full repaint takes a few hundred ms — that
   is the discipline working, at the lamp's measured pace.
   `WriterWaitMs` wakes the writer for the slot when a colour write
   is owed, so slots land on time rather than a reap-cadence late.
3. **The 10/s justification.** The capture source produces ~7 new
   frames a second; no colour write can carry information newer
   than that. The praised rates are ~7.5/s (v1.7.1) and v1.8.0's
   sparse delta stream (a handful per second in motion, near-zero
   settled). 10/s sits just above the source rate and both praised
   rates — high enough that a frame's groups are never the
   bottleneck for long, low enough to stay in the regime the lamp
   was measured to like — with the slot headroom a multi-group
   repaint needs to spread without stalling the next frame's first
   group for long.
4. **Exemptions.** The heartbeat (fixed 2 s) and the connect
   one-shots (power, brightness) are session upkeep and never wait
   for a slot; the 25 ms pacing floor still spaces them, as it
   spaces everything. **The 5 s full refresh rides the cap** like
   any other colour write, and takes no exemption: a refresh cycle
   plans 1–6 groups against the 50 slots the same 5 s contains, so
   even under continuous motion its first group issues at the
   first open slot after the refresh falls due, and the differing
   segments it exists to repair are planned as ordinary colour
   work in the same passes anyway. Starving it would require the
   cap to be saturated for a full 5 s AND the refresh's segments
   to never differ — in which case they are already showing the
   right colour.
5. **Telemetry.** `GoveeStatus` replaces `interp=` with
   **`capped=N`**: drain passes in the interval that found a colour
   group ready to send but the slot closed (drained from a counter
   like the write stats). During fast motion it should read in the
   hundreds per 30 s — the cap visibly shedding superseded states —
   against `writes=` capped at ~300 per 30 s (10/s); settled, it
   reads 0 and writes idle at the heartbeat/refresh trickle. The
   status JSON is unchanged.
6. **Unchanged:** the abandon bound (200 ms), the cluster guard,
   the traffic watchdog, zone mapping / tolerance 5 / grouping,
   the encrypted session, the honest-status UI, the connect-time
   ritual and its 1500 ms bound.

### Tests

`GoveeWriterTests.cs` gains the cap suite (8 checks): the slot is
100 ms; a fresh gate is open (a session's first colour write is
immediate); asking does not consume; an issue closes the gate until
exactly one slot after it; slots chain from each issue rather than
a fixed grid; and an idle gate banks nothing (the post-idle issue
opens a normal slot — no burst). The interpolator suite stays,
re-framed in its comments as pinning retained code. Local
validation before pushing: API6 check build 0 warnings / 0 errors
(warnaserror); full test suite ALL TESTS PASSED; protocol check
clean; sync-versions `--check` clean.

### What the retest should show

Install v1.13.0 (restarts the service), log receiver running, the
fast rotating-gradient test video, then a static scene:

1. **Exact colours, at the lamp's pace.** The strip updates
   ~7–10 times a second in the capture's own saturated colours —
   no smear, no dim in-between mud, no patches sitting a
   quarter-rainbow behind. It will not glide (the glide is what
   was removed); it should step CLEANLY, the way v1.8.0 did, at up
   to the source's own frame rate.
2. **Solids unchanged-perfect** — the static test that acquitted
   the lamp should look exactly as it did.
3. **The log behind it:** `GoveeDisconnected` stays at zero;
   `writes=` never exceeds ~300 per 30 s status interval;
   `capped=` in the hundreds during the gradient (the cap shedding
   superseded states) and 0 once settled; `abandons=` stays ≈1 per
   300–900 writes and invisible.
4. **The long watch remains the gate** (Dalton's "perfect" bar):
   a movie-length session tracking throughout, at this rate, with
   a log whose only blemishes are isolated `GoveeWriteAbandoned`
   lines.

Shipped: pushed as six content commits ending at `bf7f631b`
(package.json "release: v1.13.0" at `65350946`), then this
section's notes commit; `GoveeBleOutput.cs` (84,998 bytes),
`GoveeWriter.cs` (26,500 bytes) and `GoveeWriterTests.cs`
(19,456 bytes) verified byte-exact on read-back. Build run
https://github.com/panhead2016/tizen-os-ambilight-pangovee/actions/runs/52269182092
— conclusion **success**. Default `tv-package` artifact:
`ambilight-tv-v1.13.0.wgt`, 299,229 bytes, SHA-256
`09c13bd6e1bdb1534ad7fbebbcf706db9b917b3bb6fa9664032b9b2fd83eefca`
(matched the artifact's own SHA256SUMS-tv.txt), saved to the goal's
`files/` folder. Next step is Dalton's: install v1.13.0 (restarts
the service), log receiver running, the rotating-gradient test
video plus the solids check — then judge the tracking by eye
against points 1–2 above, with `capped=`, the write rate and the
disconnect count from the log behind it.

## v1.14.0 paint frames (Dalton's find; shipped 2026-12-28)

### The external source — and why it changes the frame, not the theory

Dalton found **github.com/theoryofchao/govee-tv-backlight-sync**
(public, MIT; an Android TV app for the Govee **H2A41**, published
2026-12-27). Its `Protocol.java` + `docs/findings.md` were read
directly. Their measured findings, on their TV + strip:

- A **"paint" frame** (`33 05 15 04`, sub-op 4) carries **four
  segments' exact RGB in one 20-byte message**: bytes 0–4 =
  `33 05 15 04 <page+1>`, bytes 5–16 = 4 × RGB in segment order,
  zero padding to byte 18, XOR checksum at byte 19 — the same
  frame envelope our GoveeProtocol already uses.
- 14 segments = **4 pages** (4+4+4+2; the last page carries two
  segments + zero padding). "One paint command per four segments
  updates the whole strip in 4 messages"; "sending one colour at a
  time was slower" (their wording for our masked-frame approach).
- Their TV app sustained **14.4 updates/s** at the 15/s setting and
  **19.4 updates/s** at the 30/s setting, with strip replies
  **~0.06 s**; a TV-side test connection held **206 s** without a
  drop.
- Their strip is also 14 segments starting bottom-left clockwise —
  same physical layout as the H6098.

Their transport encryption (AES-GCM "V2") differs from this lamp's
`aes_rc4_psk` session — irrelevant: the paint frame is a plaintext
command wrapped by whatever session carries it, exactly like our
existing `33 05 15 01` masked-colour frames.

**The open empirical question this build answers, and nothing
else: does the H6098 firmware accept sub-op 4?** If it does, a
full repaint costs 4 writes instead of up to 14 masked writes
(v1.8.0-era traffic) — and, just as importantly, each page's four
segments change **atomically in one frame**, which no masked plan
could ever guarantee.

### What changed

- **`GoveeProtocol.PaintPage(page, segmentRgb)`** — builds the
  paint frame (page 0-based in the API, 1-based in the frame;
  refuses empty / >4-segment pages).
- **`GoveePaintPlanner`** (new, in GoveeZones.cs) — paint operates
  on the **final per-segment array**, the same array the masked
  planner consumed: capture points are translated to strip
  segments by the existing zone mapping (`zoneStart`/`zoneFlip`)
  FIRST, then pages cover consecutive segments in strip order
  (page 1 = segments 0–3, page 2 = 4–7, page 3 = 8–11, page 4 =
  12–13). **Delta discipline at PAGE level**: a page is (re)sent
  only if any of its segments differ from the committed state by
  more than the existing tolerance (5). Commit per page on issue;
  the v1.11.0 abandon semantics apply per page — an abandoned page
  is uncommitted (mask of its segments) and resends whole. The 5 s
  full refresh is a per-page pending bitmask: a refresh repaints
  all 4 pages, and a refresh tick landing while pages are still
  pending leaves the debt in place (pages never get silently
  marked clean).
- **`ColourWrite`** — the writer's colour group is now a small
  struct (Plain / Mask / Generation / StripPaint / Page / PageRgb)
  so masked and paint frames share one send path. WriterSession
  carries exactly one of Planner / PaintPlanner; zones use paint,
  everything else is byte-identical to v1.13.0.
- **The masked `GoveeZonePlanner` stays in the tree** as the
  documented fallback: reverting to v1.13.0 behaviour is one
  construction site in `BeginSession`.
- **Cap treatment**: the v1.13.0 cap was per-WRITE (1 per 100 ms),
  sized for 6–14-write repaints; keeping it per-write under paint
  would stretch one repaint to ~400 ms and re-create the v1.13.0
  staleness by construction. `GoveeColourCap` now allows a
  **burst of up to 4 colour writes per 100 ms slot** — exactly one
  full paint repaint per slot. The slot deadline is set by the
  burst's first write and never moved by later writes; when the
  plan exhausts mid-burst the writer closes the burst early
  (`EndBurst`), which buys no extra rate. No banking: the ceiling
  is **≤10 full repaints/s and ≤40 writes/s**, below the external
  project's measured sustained 14.4–19.4 updates/s. Heartbeats and
  connect one-shots stay exempt; `capped=` in the status line
  keeps its meaning (bursts refused).
- **Unchanged**: whole-strip fallback (masked/static frames —
  paint is zones-only), heartbeats, one-shots, 200 ms abandon
  bound, cluster guard, traffic watchdog, session/encryption,
  honest-status UI, status JSON (`writes=` now counts paint pages
  for zones; `framesSent` likewise).

### Tests

New `GoveePaintTests.cs` (36 checks): frame format with
independently computed checksum vectors (page 0 full page XOR =
0xEA; page 3 short page = 0x24), builder refusals, page
partition/masks including a 10-segment generality case, page
delta (one segment change dirties only its page), tolerance
boundary, partial commit, abandon resend, refresh cadence +
interrupted-refresh debt, CommitUniform parity. Cap tests in
GoveeWriterTests rewritten for burst semantics. Local validation:
API6 check build **0 warnings / 0 errors**; full suite **ALL
TESTS PASSED**; protocol check clean; sync-versions --check
clean. Byte-exact read-back verified on the four changed service
files.

### Retest protocol (the binary outcome)

1. **Static split test FIRST** — left half red, right half blue,
   held still. If the colours don't move, or land scrambled, the
   H6098 rejects or misreads paint: revert to v1.13.0 behaviour
   (one construction site) and this section's premise is dead. If
   the split is correct, paint is accepted AND page/segment order
   is right — this also settles the zone orientation that was
   never formally confirmed in the v1.8.0 era.
2. **The rotating wheel** — expecting full repaints in 4 writes
   at up to capture rate, with the log's `writes=`/`capped=`/
   abandons and the disconnect count behind the eye verdict.

### Ship record

Build run **52275665250** (head e15d16b4) — TV service (compile
check) ✓ success, TV package / Hybrid .wgt ✓ success, Protocol ✓,
overall run conclusion success.
https://github.com/panhead2016/tizen-os-ambilight-pangovee/actions/runs/52275665250
Artifact `tv-package` (default), `ambilight-tv-v1.14.0.wgt`,
**300,312 bytes**, SHA-256
**202291e06c841b9e8e478a416115a4ecb3696af28726ea3a9b5a6c0f7104d44d**
— verified against the artifact's SHA256SUMS-tv.txt and saved to
the goal's `files/` folder. Next step is Dalton's: install
v1.14.0 (restarts the service), log receiver running, split test
first, then the wheel.

## v1.14.1 paint, fixed: complete sets (shipped 2026-12-28)

### Why this build exists — v1.14.0's sessions split in two

v1.14.0's first session was the breakthrough of the night, and its
later sessions degenerated. Dalton's log (2026-12-28) is the
evidence, session by session:

- **04:33:13 — flawless.** Runtime 1.14.0; GoveeStatus 04:34:42
  writes=815 writeAvgMs=2 writeMaxMs=8 abandons=1; 04:35:12 and
  04:35:43 hold at avg 2, max 12, abandons 0. Zero disconnects.
  Dalton's hue swap tracked "almost 1:1"; his video shows the glow
  locked to the screen through a full hue cycle.
- **04:52:05 — silent death.** The full startup block posts
  (CaptureSettings, Runtime 1.14.0, Config, GoveeConnected,
  CaptureStart, Frame #1, SideColors) — then NOTHING from the
  service for 119 s: no status lines, no Resources lines from other
  components, no disconnect. The next service line is a fresh
  startup block at 04:54:04.
- **04:54:04 — wedge storm.** First `GoveeWriteAbandoned` at
  04:54:10 (kind=colour, outstanding 1320 ms); a HEARTBEAT abandons
  at 04:54:11 (884 ms); the cluster guard fires at 04:54:13 (4
  consecutive abandons → `GoveeDisconnected` "Govee write queue
  jam"); the 04:54:16 reconnect does NOT cure it — abandons
  continue every few seconds; GoveeStatus 04:54:46: writes=80
  writeAvgMs=25 writeMaxMs=560 abandons=14. The content was
  near-static (Frame #201 p0=(6,9,14), near-black sides).
- **04:57:48 — the A/B.** Dalton reinstalled v1.13.0 (masked
  frames): immediately clean (statuses avg 8 → 3 → 2, max 12,
  ~1 abandon per window), same lamp and TV minutes later, and the
  app stayed installed. The fault follows paint sessions, not the
  TV, the lamp, or the install.

Separately, Dalton watched the TV remove the 1.14.0 package from
the Apps list repeatedly, mid-session, with Developer Mode still
on ("It's like it's crashing and then deleting itself, idk, it
didnt do this until this version"). **The deletion mechanism is
UNPROVEN.** Nothing in this build claims to fix deletions; what
the log proves is the jam/crash-loop behaviour above, and that is
what this build fixes. If the platform was reacting to a
misbehaving service, removing the misbehaviour is the fix we have;
if it was not, the deletions will show it.

A first design for this build — a paint circuit breaker that fell
back to the masked planner when paint writes wedged — was
**rejected by Dalton**: "if putting it to 1.14.1 is gonna
reintroduce the lag, i dont want it. I want 1.14 fixed." The
masked planner IS the laggy path to him (v1.13.0). So there is no
breaker and no planner swap in this build: the deliverable is the
paint build, fixed.

### Investigation 1 — how the reference implementation paints

theoryofchao/govee-tv-backlight-sync was re-read in full
(`SyncService.java`, `Link.java`, `Protocol.java`):

- **Granularity: per-page delta, like ours.** `follow()` builds all
  pages via `Protocol.paint(colors)` each pass, then per page skips
  it unless `changed(...)` — any channel of any segment in the page
  differing by **>1 count**. Partial/dirty page sets are normal for
  them; v1.14.0's page-level delta was not, by itself, a deviation.
- **Emission discipline: the decisive difference.** All dirty pages
  of one picture are sent **back-to-back in a single tight loop, in
  page order**, each `link.send()` **synchronously awaited to stack
  completion** (their `Link.write()` blocks on Android's
  `onCharacteristicWrite`, 5 s timeout). NOTHING interleaves inside
  a repaint: their keepalive `AA 01` power query is sent only AFTER
  the page loop, and only when something was sent or 1 s elapsed.
  Replies are actively consumed (3 queries in flight).
- **Failure model:** any stuck/failed write throws → link dropped,
  reconnect, `shown = null` → the next session repaints EVERYTHING.
  An interrupted page sequence is treated as a dead link, never
  resumed. (Works on Android because its write callback is
  reliable; their measured regime: 14.4–19.4 updates/s, ~0.06 s
  strip replies, one 206 s drop-free connection.)
- Their `Protocol.paint()` frame layout is byte-identical to our
  `GoveeProtocol.PaintPage` (page frame `33 05 15 04 <page+1>`, RGB
  triples from byte 5, last page zero-padded).
- One difference **noted, NOT adopted**: they send a one-time
  `33 A3 00` frame ("no cross-fade between segments") before the
  first paint of each follow session. It is unverified on the
  H6098 (their lamp is an H2A41 on a different encryption family)
  and nothing in the evidence implicates cross-fade; it stays out
  until the lamp says otherwise.

Our v1.14.0 emission, by contrast, could produce every violation
of that discipline at once: on near-static content a LONE page
went out with no set context; across drain passes, pages of one
"repaint" could come from DIFFERENT snapshots (the writer took
`pages[0]` per pass and re-planned); a heartbeat could interleave
between pages of one set (the heartbeat is checked before colour
in every drain pass); and a session could end mid-set with the
set never completed.

### Investigation 2 — crash/hang audit of our paint path

`GoveePaintPlanner`, `GoveeProtocol.PaintPage`, and the writer
integration were audited for the 04:52 signature (process death or
hard hang after frame #1). **No managed crash or hang path was
found.** `PaintPage` validates page ≥ 0 and payload length (1–12
bytes, multiple of 3); the planner validates target length ==
segmentCount×3 at Plan and slice length at Commit; 14 segments →
pages of 4/4/4/2 are all exercised by the test suite. Every Govee
thread loop is exception-wrapped — a drain exception routes to
Drop, which logs `GoveeDisconnected`; the 04:52 log has no such
line, and the silence covers OTHER components' periodic lines
too. A removed package's process dies exactly like that: mid-line,
all threads at once, nothing logged. The audit's conclusion is
therefore narrow and honest: the code contains no path that
produces the 04:52 death; the death's signature matches the
package removals Dalton watched the TV perform. Because no crash
path exists, there is no crash regression test in this build —
the regression tests pin the emission defect below, which is the
defect the code actually contains.

### The mechanism (a model — labelled as one)

The established, code-level defect is the partial/mixed set
emission described above. The mechanism that connects it to the
symptoms is a MODEL, consistent with every observation but not
directly observed: the lamp assembles a repaint from a page
SEQUENCE; partial, mixed, or interrupted sets leave its assembler
waiting, which poisons later paint writes (they stop completing →
abandons → the storm, heartbeats included, because the write queue
is shared), while masked frames never engage the assembler and
are unaffected. A fresh BLE reconnect does not clear lamp-side
assembler state — which is why the 04:54:16 reconnect did not
cure the storm, and why only a different frame family (v1.13.0's
masked frames) or a fresh lamp state paints cleanly. The
corroboration is the content split: the flawless 04:33 session was
a hue sweep (every page dirty every repaint — every emission
happened to be a complete set); the degenerate sessions ran on
near-static content (partial sets). The reference implementation
never emits a partial sequence and treats an interrupted one as a
dead link — the same shape, arrived at independently.

### What changed

- **Complete page sets only** (`GoveePaintPlanner` rewritten). The
  unit of emission is the SET: if any segment is unknown or differs
  from its committed colour by more than the existing tolerance
  (5), or the 5 s full-refresh cadence falls due, Plan LATCHES a
  set — a snapshot of the current targets with every page owed —
  and returns the set's remaining pages **in page order, always
  from the snapshot**. A newer target arriving mid-set does not
  rewrite the set being emitted; it is judged again once the set
  completes. If nothing changed, nothing is emitted: the delta
  test moved from page level to REPAINT level, so a still scene
  still settles to zero writes. A set IS a full repaint, so the
  refresh cadence is simply "a set at least every 5 s" (the old
  per-page refresh-debt bitmask is gone).
- **A mid-set abandon aborts the set.** `Uncommit` (the reap's
  rollback) now also drops any latched set: after a mid-set
  failure the next plan is a fresh, complete set from the newest
  targets — never a resumption of a sequence the lamp may hold
  half of.
- **Session-start paint reset.** A fresh planner owes a reset
  (`ResetOwed`, true at construction and after `Reset()`), and
  **Plan returns nothing while it is owed** — the ordering is a
  property of the planner, not a hope about the writer. The
  writer's drain, after the power/brightness one-shots and before
  the colour step, sends ONE masked whole-strip frame carrying the
  current state's average colour (kind "colour" with the plain
  frame as its abandon-retry, cap-exempt like the other one-shots)
  and records it via `CommitUniform` — the frame paints every
  segment that colour, so the reset IS a uniform commit. Every
  session therefore starts the lamp's segment state from the
  masked path, superseding whatever a previous session left
  behind. (Optimistic commit-at-issue, the house discipline: if
  the reset write itself is abandoned, its retry re-issues the
  same frame; the books stay the lamp's truth once it lands.)
- **Heartbeat deferral mid-set.** A heartbeat falling due while a
  set is being emitted waits for the set boundary — unless it is a
  full interval (2 s) overdue, in which case the link's ~10 s
  patience outranks the set. Between sets the heartbeat keeps its
  existing priority, so session upkeep is unchanged.
- **`sets=` telemetry.** `GoveeWriteStats` counts latched sets;
  the GoveeStatus line reports `sets=` alongside `writes=`. On the
  14-segment layout a clean interval sits near writes ≈ sets×4;
  writes running far ahead of that is abandon retries, not
  repaints.
- **Unchanged from v1.14.0:** paint frames and page layout, the
  burst cap (≤4 colour writes per 100 ms slot = ≤10 sets/s), the
  200 ms abandon bound, the cluster guard, the traffic watchdog,
  the masked planner in-tree as the documented fallback, the
  honest-status UI.

### Tests

`GoveePaintTests.cs` planner-semantics section rewritten for set
discipline (frame-format vectors unchanged): reset owed at
construction and Plan empty until it is recorded (the
reset-precedes-first-set contract, pinned at the planner because
GoveeBleOutput is Tizen-bound and outside the test compile set);
first plan a complete set with exact per-page slices; one
segment's change emits ALL 4 pages in order 0→3 carrying current
targets; tolerance boundary (exactly 5 stays home, 6 emits a
set); mid-set latch (remaining pages come from the snapshot, not
newer targets; the newer targets latch a fresh set after);
mid-set abandon aborts (next plan a fresh complete set); post-set
abandon resends as a complete set, never a lone page (the
v1.14.0 regression pin); refresh cadence (baseline set, nothing
at +4999 ms, a complete set at +5000 ms); CommitUniform parity;
Reset() re-arms the reset; 10-segment generality (3-page set).
`GoveeWriterTests.cs` gains the sets counter drain checks. Local
validation: API6 check build **0 warnings / 0 errors**; full
suite **ALL TESTS PASSED**; protocol check clean; sync-versions
--check clean. Byte-exact read-back verified on the three changed
service files (GoveeZones.cs, GoveeBleOutput.cs, GoveeWriter.cs).

### Retest protocol (Dalton)

Repeat sessions are the gate — v1.14.0's first session was
perfect and it still failed.

1. Install v1.14.1, log receiver running. Hue test as before: the
   glow should track like the 04:33 session did.
2. **Then restart the app/TV or reinstall over it, and confirm
   session 2 stays fast** — then do it again and confirm
   **session 3** stays fast. Sessions 2 and 3 are what 1.14.0
   failed.
3. In the log, each GoveeStatus window should show `sets=` with
   writes near sets×4 and writeAvgMs back at ~2. A session that
   opens with the wedge-storm signature (abandons in the first
   seconds, heartbeats included) falsifies the model — send the
   log before reinstalling anything.

### Ship record

Eight content commits ending at **cd8ae2bb** ("release:
v1.14.1"). Build run **52282925992** — conclusion **success**.
https://github.com/panhead2016/tizen-os-ambilight-pangovee/actions/runs/52282925992
Artifact `tv-package` (default), `ambilight-tv-v1.14.1.wgt`,
**300,857 bytes**, SHA-256
**92a13fde4c4118ba28bc2bdedf5ec914538edf422b7b41e7bcdc78489072848a**
— verified against the artifact's SHA256SUMS-tv.txt and saved to
the goal's `files/` folder. Next step is Dalton's: install
v1.14.1 and run the retest protocol above — sessions 2 and 3 are
the gate.

## v1.14.2 saturation boost + subtitle filter (shipped 2026-12-28)

Two Dalton-approved colour treatments, both applied to the plan
INPUT in `GoveeBleOutput.PublishDesired` (worker thread, capture
rate, on a private copy of the frame — the frame may be shared
with the other outputs). Neither touches the send path: paint
sets, the burst cap, the abandon bound and the session-start
reset are exactly v1.14.1's. New code lives in `GoveeColour.cs`
(pure, test-compiled like GoveeZones).

### The saturation boost — a port, with its provenance

Dalton, on the v1.14.1 movie test: "I kinda wish it put a smidge
more color on it" — then: "Do the same sat boost as the other
repo." The other repo is theoryofchao/govee-tv-backlight-sync;
its colour code is `src/local/glowsync/Picture.java`, re-read in
full for this build. Their findings (docs/findings.md,
"Colours"): zone AVERAGING left mixed zones at 46–73%
saturation; "letting the strongest hue win, then boosting it,
gave 75–100%."

Their pipeline has two halves:

- **Strongest-hue selection** (`Picture.vivid`): per zone,
  pixels vote for their hue (24 bins) weighted by
  colourfulness^1.5, votes are smoothed over time, and the
  zone's colour is a weighted average (in linear space) of the
  pixels near the winning hue. **NOT ported — it cannot be.**
  It selects among a zone's PIXELS; our samples arrive
  pre-averaged from the Samsung video processor, one colour per
  edge point, the pixels already mixed by the hardware. There
  is nothing left to vote over. This is the half their 75–100%
  figure belongs to, so expect this build to land below it on
  mixed zones; the gap is the missing vote, not the factor.
- **finish()** — ported WHOLE, as `GoveeColourFinish`:
  `grey = (r+g+b)/3`; each channel pushed from the grey,
  `c = clamp(grey + (c − grey) × boost)`; then a brightness
  gain `top < 5 ? 0 : sqrt(top/255) × 255/top` (top = max
  channel after the push) lifts dark colours most and sends
  near-black to true black. The push cannot tint whites (a
  channel at the grey does not move) and the gain is one factor
  for all channels (it cannot tint either); both properties are
  pinned by tests.

Factors: their finish() runs at **1.4** on the averaging path
(`Picture.colors`) and at **1.8 / 2.6** on the vivid path
(looks 1 / 2; the app's default look is 2). Our default is
**1.4** — the only factor they ever apply to an averaged
colour, which is the input we have. The knob is
`govee.satBoost` (0.5..3.0), so 1.8 / 2.6 are one config edit
away if Dalton wants the push harder. One deliberate deviation:
**satBoost == 1.0 is a true off** (whole transform skipped);
their finish(1.0) would still apply the dark-lift gain. Ours
defines 1.0 as off so the treatment can be A/B'd against
v1.14.1 exactly. Rounding: they round after a smoothing stage;
we round at the transform — immaterial at byte precision.

Worked examples (pinned in the tests): white stays
(255,255,255); mid grey (128,128,128) stays neutral, lifted to
181 by the gain; a muted average (100,90,60) → (165,143,78) —
chroma 40 → 87; a dull red (120,30,30) → (192,24,24).

The boost is applied to the colours each planning path
consumes — per-segment colours on the zones path, the
whole-strip average on the fallback path — so the paint
planner, the masked fallback and the session-start reset
(which averages the published targets) all see treated
colours.

### The subtitle filter

Dalton: "It probably needs to ignore subtitles too." The
bottom capture samples sit where subtitles render; every line
used to flash the strip's bottom bright white in dark scenes.
`GoveeSubtitleFilter` runs FIRST, on raw samples (its
thresholds are calibrated on picture values; the boost would
move them), in capture space — which samples are "bottom" is
a property of the capture walk (EdgeFrame: samples H+V ..
H+V+H−1), independent of the zone map — and only ever
rewrites bottom samples. A sample is HELD at its last settled
colour while it shows the subtitle signature:

- bright: max channel ≥ 70, and
- a leap: max channel ≥ 45 above the sample's settled
  baseline (a subtitle appears within one frame), and
- near-white: chroma (max − min) ≤ 35 — fire, brake lights
  and explosions are saturated and pass untouched, and
- a dark scene: mean max-channel of the NON-bottom samples
  ≤ 110 (a generally bright scene is never damped).

The hold is an exact freeze — no fade, no smear — and it ends
the frame the signature breaks (line gone, sample colours up,
scene brightens): the real colour passes that same frame, so
the filter adds zero latency to anything it does not hold.
Brightness that holds the signature CONTINUOUSLY for
**3000 ms** is judged genuine (a held white car, a lit window
low in frame), released, and becomes the new baseline. A
scene CUT — mean per-channel change across the non-bottom
samples > 40 — resets every baseline to the new frame at
once: a decisive cut passes whole, immediately.

Known limits, by construction: a cut that changes ONLY the
bottom edge is indistinguishable from a subtitle and is held
like one (≤ 3000 ms); back-to-back dialogue with no dark gap
for a full 3000 ms releases once and then passes; a lone
sustained near-white object low in a dark frame waits up to
3000 ms to be believed. The knob is `govee.subtitleFilter`
(default ON; false restores the raw samples exactly).

### Tests

New `GoveeColourTests.cs` (28 checks): finish() pins computed
from the reference transform by hand (white identity, grey
neutrality + lift, near-black → black, saturated identity,
the muted-average and dull-red worked examples, clamping at
2.6, boost 1.0 as true off, ApplyToAll); filter scenarios at
the 14-sample layout (a 1 s subtitle flash held throughout
and clean the frame it ends; per-sample independence —
saturated and dark neighbours pass while the centre is held;
sustained brightness held just inside 3000 ms, released at
3000 ms, and the baseline moved; a scene cut passing whole
on the first frame; an explosion passing immediately; a
bright scene never damped; a wrong-length frame ignored);
config (defaults 1.4 / on, explicit values honoured, 1.0
valid, out-of-range satBoost disabling the output with a
warning). Local validation: API6 check build **0 warnings /
0 errors**; full suite **ALL TESTS PASSED**; protocol check
clean; sync-versions --check clean. Byte-exact read-back
verified on all ten changed files.

### Retest protocol (Dalton)

1. Install v1.14.2 **signed with your own certificate** (the
   v1.14.1 lesson: Jelly2Sams-signed installs are removed by
   the TV within minutes; own-certificate installs stay).
2. Colour: a mixed scene (blue sky + warm windows is the
   reference example) should read visibly richer than
   v1.14.1, with whites still white. If it is too much or too
   little, `satBoost` in the baked config is the dial — 1.8 is
   their vivid factor; say the word and it is rebuilt.
3. Subtitles: a dark scene with dialogue — the bottom of the
   strip should stay with the scene instead of flashing per
   line, and a bright scene change right after dialogue
   should land immediately.
4. The v1.14.1 gates still apply: paint sessions 2 and 3
   stay fast (complete sets), and the movie-length hold is
   the last checklist item.

### Ship record

Ten content commits ending at **5c956bc9** ("release:
v1.14.2 (synced service version)"). Build run **52289667205**
— conclusion **success**.
https://github.com/panhead2016/tizen-os-ambilight-pangovee/actions/runs/52289667205
Artifact `tv-package` (default), `ambilight-tv-v1.14.2.wgt`,
**302,328 bytes**, SHA-256
**83940283113c9cdec399c63cbbc133c890fa8593adf9155ca1d40b80e2b01afe**
— verified against the artifact's SHA256SUMS-tv.txt and saved
to the goal's `files/` folder. Next step is Dalton's: install
v1.14.2 (own certificate) and run the retest protocol above.

## v1.15.0 — the Govee panel, and Govee-only (2026-12-28)

Dalton: "make the app more featured around Govee as a whole" —
and, in the same breath, "You can remove everything about the
other crap, I'm only ever gonna use govee." So this release
does both: the Govee card becomes a real control panel, and
the ESP32 and HyperHDR outputs are removed entirely. The app
is Govee-only now.

### The settings bridge (foundation)

No new channel was invented: the panel rides the existing
set-outputs command and the saved settings file, exactly like
the old outputs did.

- `set-outputs` now takes an optional `govee` section — the
  six panel keys only: `enabled`, `brightness` (int 0..100),
  `satBoost` (1.0..3.0), `subtitleFilter`, `zoneStart`
  (0..13), `zoneFlip`. A payload without the section leaves
  the panel alone. Identity settings (namePrefix, address,
  segmentCount, encryption) are NOT panel keys: they stay
  package-only, and a payload naming one is rejected.
- Precedence, as before: saved file > baked
  `res/ambilight.json`. The saved file is written only once a
  panel value has actually been set from the TV
  (`GoveePanelSaved`): an install that never touches the
  panel keeps following the package defaults, including
  after a package update. Pre-1.15.0 saved files (with
  `esp32`/`hyperhdr` sections) still load — those sections
  are accepted and ignored.
- The service status `outputs` section now reports
  `{source, govee:{the six panel keys}}` — that is what the
  UI renders and what every panel send is built from, so the
  panel can never drift from what the service holds.
- Modes ride a second command, `set-govee`
  (`{mode: ambilight|manual|calibration, color?}`), the
  `rediscover` pattern: a small strict payload, applied at
  once, reported back in the status (`govee.mode`,
  `govee.manualColor`). Modes are runtime-only on purpose —
  a service restart always comes back following the picture.

### Per-control live-apply truth

- **Saturation slider** (1.0 = true off … 3.0, step 0.1,
  default 1.4): LIVE. The output swaps its settings snapshot;
  the next published frame uses the new factor. No reconnect.
- **Brightness slider** (0–100, step 5): LIVE, and it owns
  brightness now — the driver no longer forces 100 at
  connect; the connect frame and every later change use the
  panel value. A live change is sent to the lamp as a
  one-shot brightness frame on the writer queue.
- **Subtitle filter toggle**: LIVE (same snapshot swap).
- **On/off switch**: the switch stops the output — session
  closed, writer stopped — and starting it builds a fresh
  output. A few seconds of reconnect, like any output start.
- **Zone setup** (`zoneStart` stepper 0..13 with the
  side/corner name from the live capture geometry, and the
  `zoneFlip` "mirrored strip" switch): RECONNECTS. The zone
  map is baked into the session at connect, so a zone change
  restarts the output; the panel says so under the controls.
- **Calibration pattern** ("Zone check"): top #FF0000,
  right #00FF00, bottom #0000FF, left #FFBF00, 2 s per step,
  looping, everything else black. Built in capture-walk
  space and converted through the production zone map, so
  what lights on the wall is exactly what the current
  zoneStart/zoneFlip produce — the first true split-test of
  the mapping. Picking "Follow the picture" hands control
  straight back to the feed.
- **Manual colour mode** ("Static colour"): the six kit
  swatches plus a custom colour input. Picked colours are
  published EXACTLY — the subtitle filter and the saturation
  boost are bypassed, so a warm white stays the warm white
  that was picked. Zones mode paints all segments the one
  colour; whole-strip mode sends the strip colour frame.

### The removal record — what was kept and why

Removed: the ESP32 output driver and its status section, the
HyperHDR output/protocol/feed and its status section, the
full-frame picture pipeline they fed (EdgeImage, the
FlatBuffers dependency), the UI's controller polling
(controllers.ts), the Setup wizard, the Layout and Picture
screens, the HyperHDR card and every ESP32/HyperHDR control,
and the baked `esp32`/`hyperhdr` config sections. The rail
is Home / Govee / Diagnostics; Diagnostics keeps its capture
sections and reports the Govee output only. The capture
sources now run with no picture sink (they never needed one
for Govee).

KEPT, deliberately: `Discovery.cs` and the event-log POST.
The service's event log rides on the ESP32 discovery
broadcast (UDP 9003, magic `AMBILIGHT_DISCOVER`): the hosts
that answer it — Dalton's Mac log receiver — get the log
POSTed to port 9000. That feed is the standing debugging
lifeline for this whole project ("pull it whenever needed"),
so discovery stays, functionally unchanged: it broadcasts
the magic and collects hosts, and the log is POSTed to
whatever answers. What is gone is only the ESP32 *light*
output — the frame sending and status polling that treated
those hosts as lamps. (Dalton: the stock "LED controller"
output in the old Outputs screen should stay off — after
this release there is no such output at all, so nothing to
switch.)

### Tests

- New `GoveePanelTests`: set-govee parse/reject cases,
  calibration geometry at H=4/V=3 (the four steps are
  disjoint, cover all 14 walk positions, and convert through
  the default zone map to exactly the top-mapped segments),
  the SameLiveAs truth table, and the status outputs.govee
  shape.
- The config/command/status suites were rewritten Govee-only:
  panel persistence round-trip, precedence of saved values
  over baked ones, pre-1.15.0 saved-file compatibility,
  corrupt/invalid saved fallback, bounds rejection, and
  set-govee dispatch. Full suite: ALL TESTS PASSED.
- Protocol: `protocol:check` (34 fixtures), type-check, and
  73/73 package tests pass. API6 check build clean (0
  warnings, 0 errors). App `tsc --noEmit && vite build`
  clean.

### Retest protocol (Dalton)

1. Install v1.15.0 **signed with your own certificate**
   (Jelly2Sams-signed installs are removed by the TV within
   minutes; own-certificate installs stay).
2. Govee screen: drag Saturation — the picture's colour
   richness should change within a frame or two, no
   reconnect. Same for Brightness and the Subtitle filter.
3. Zone check: run it and watch the wall — top red, right
   green, bottom blue, left amber, in that order. If a side
   is wrong, change "First segment" / "Mirrored strip" on
   the same screen (the lamp reconnects for a few seconds)
   and run the check again. This is the split-test the zone
   mapping never had.
4. Static colour: pick Warm white — the strip should hold
   exactly that colour, steady, until you pick "Follow the
   picture" again.
5. Switch the output off on Home or the Govee screen: the
   strip goes dark and stays dark; switch on: it reconnects
   and follows the picture.
6. The standing gates still apply: sessions 2 and 3 stay
   fast, and the movie-length hold is the last checklist
   item.

### Ship record

82 content commits ending at **c6f664ef** ("release:
v1.15.0 (tv/scripts/make_package.sh)"). Build run
**52300012671** — the **TV package job succeeded** and
produced the artifact below; the run's overall conclusion is
failure for exactly one stale CI step (next paragraph).
https://github.com/panhead2016/tizen-os-ambilight-pangovee/actions/runs/52300012671
Artifact `tv-package` (default), `ambilight-tv-v1.15.0.wgt`,
**261,192 bytes**, SHA-256
**02779a98fc7fe7c76119b0e8ed4a0d4b7ecec03179c4454621f920f0b2c5ab92**
— verified against the artifact's SHA256SUMS-tv.txt and
saved to the goal's `files/` folder.

Known CI wart, not a product defect: the service
compile-check job still contains the upstream step "Decode
our HyperHDR messages with flatc against HyperHDR's schema",
which decodes sample messages of the HyperHDR output this
release removed — it fails because those samples are gone,
by design. Every other step in that job (API6 compile, the
full unit suite, the contract check) passes, and every
other job passes. The step is already deleted in the local
`.github/workflows/build.yml`, but the connector token
cannot push workflow files (403, no workflow scope), so the
deletion lands whenever Dalton next pushes that file
himself or grants the token the workflow scope. The local
`tv/scripts/make_package.sh` fix (no longer requiring
Google.FlatBuffers.dll in the .tpk) DID land — that was the
fix that let the package job succeed. Next step is Dalton's:
install v1.15.0 (own certificate) and run the retest
protocol above.

## v1.15.1 — wake rejoin: the service comes back by itself (2026-12-28)

Tonight's evidence, log-verified: v1.15.0 ran one boot 17:41:23 →
22:34:38 (240k frames, healthy counters, zero video-plane joins), then
the log stops mid-flow — no error, no disconnect — because the TV went
to sleep. On wake the launcher showed "Ambilight service is not
running"; Dalton pressed Start and it reconnected instantly. The
service was never broken. Only the wake trigger was missing. Dalton:
he does not want to "find the app then click Start" after every wake.

### Investigation (the three questions, answered from the code)

1. **How the service starts at boot:** the manifest declaration.
   `tv/service/tizen-manifest.xml`'s `<service-application>` carries
   `on-boot="true"` — Tizen launches the service application when the
   TV boots. There is no other starter: no app-control registration,
   and the launcher does not launch it in normal operation.
2. **How the UI's Start works:** `tv/app/src/data/service.ts`
   `start()` sends `launchAppControl` with an AppControl (operation
   default, extra data `command=start`) to `fCAYP0k0uD.Service`.
   Launching an AppControl **creates the service process if it is not
   running** (its `OnCreate` does the full init); if it is running, the
   control lands in `OnAppControlReceived`, whose "start" branch
   refreshes in place (discovery trigger, `ReconnectNow()`, capture
   `Restart()`). The status check that produced the banner is the
   message port: `requestRemoteMessagePort` throws NotFoundError
   while the service's port is not registered.
3. **Why wake doesn't retrigger it:** `on-boot` fires at a boot, and a
   wake from standby (Samsung's Instant On suspend) is not a boot.
   The process does not survive standby on this TV: on wake the port
   was NotFound — a merely frozen process keeps its registered remote
   port — and the old boot produced no further log lines. (Whether
   the kill happens at sleep entry or at wake can't be told from
   outside, and doesn't change the fix.) Tizen service applications
   *can* be suspended rather than killed on some profiles (docs:
   service apps can enter the suspended state since 2.4), so the fix
   covers that variant too.

### What shipped — three layers, in order of preference

**Layer 1 — a recurring system alarm relaunches the dead service.**
In `OnCreate` the service registers an alarm with the system alarm
manager: `AlarmManager.CancelAll()`, then `CreateAlarm(180, 180,
control)` whose control is an explicit AppControl for
`fCAYP0k0uD.Service` (operation default, extra data
`command=watchdog`). Alarms are held by the system, not the process,
so they survive the standby kill; a tick that finds the service dead
launches it through the same AppControl path as Start (and `OnCreate`
does the real work). A tick that finds it alive is delivered to
`OnAppControlReceived` and answered by the health check (below) —
a healthy service is left exactly as it is. Two platform requirements
came out of the docs and are now in the manifest:

- **A background category.** The native alarm API is explicit: an
  alarm whose app_control names a service application "is only
  allowed to run on which has Background Category". The manifest
  never declared one (the service ran anyway — TV enforcement of the
  general background policy is evidently lax — but the alarm
  manager's check is a hard one). Added
  `<background-category value="media"/>`: the service exists to
  follow media playback, and unlike `background-network` it carries
  no documented stop-when-the-network-drops rule.
- **Privileges** `alarm.get` + `alarm.set` (the .NET alarm guide)
  and `appmanager.launch` (additionally required for alarm
  scheduling since Tizen 4.0, per the native API).

Registration facts that shaped the code: an install/update **cancels
the app's alarms**, so registration happens at every `OnCreate`
(CancelAll first — always exactly one); the alarm is deliberately
**not** cancelled in `OnTerminate`, because a graceful termination
is exactly what it exists to undo (consequence, accepted: the
launcher's diagnostic "stop" is also undone within one period). The
delay/period form (`alarm_schedule_after_delay` underneath) is the
variant that does not turn the LCD on at expiry. The Alarm API is
supported on this profile: Samsung's TizenFX support table lists
`Tizen.Applications.Alarm.dll` as TV = Yes, and the API6 check build
below compile-verifies every call used. Period 180 s: worst case
one period between wake and relaunch, and the ticks are provably
harmless while healthy.

**Layer 2 — wake-gap self-recovery, for the frozen variant.** If a
standby mode freezes the process instead of killing it, the alarm is
unnecessary: the 30 s resources timer simply fires late.
`WakeGapDetector` (in the new `WatchdogPolicy.cs`) is fed
**wall-clock** time from `LogResources` — the monotonic clock stops
during suspend-to-RAM and cannot see the gap — and a gap over
120 s logs `WakeGap` and runs the same health check.

**The health check (`WatchdogPolicy`, shared by both layers):**
restart capture only if it is present, settled (≥30 s since start —
an alarm tick can be the control that launched the service, and "no
chosen source yet" is a starting capture's normal state), not paused,
and has no chosen source; `ReconnectNow()` the Govee output only if
it is present and not connected. Anything else logs
`WatchdogTick source=… healthy` and changes nothing. A full "start"
refresh on a timer was rejected: it restarts capture (a visible
frame gap) and ends a user's pause, every tick, forever.

**Layer 3 — the launcher heals itself on open (fallback).**
`tv/app/src/data/service.ts`: when a status poll finds the port
missing (`not-running` — the process is provably gone), the client
now fires the same launch as the Start button automatically,
throttled to one attempt per 10 s while it stays down, the throttle
resetting whenever the service answers. The banner and its Start
button remain as the manual path. If both service-side layers fail
on this firmware, opening the app — which Dalton did anyway tonight
— is enough; no click.

**Considered and not shipped:** `Tizen.System.Display.StateChanged`
(a real API6 surface) as the wake signal — it only reaches a process
that survived standby, where the gap detector already covers the
same ground, and it costs a new privilege/API risk. There is **no**
resume/wake lifecycle event for .NET service applications on this
profile (`ServiceApplication` has no OnResume); anyone claiming a
direct wake hook for a service app is thinking of UI apps.

### Platform limits, stated plainly

- Whether the alarm manager fires *during* deep standby or defers
  delivery to the wake is Samsung's implementation choice and cannot
  be proven from here. Both outcomes end the same way: the service
  is back within one period (≤3 min) of the wake, with no user
  action. The first install's log is the test — see the retest
  protocol.
- If alarm registration is refused on the TV, `OnCreate` logs
  `WatchdogAlarmError` with the reason and the service runs exactly
  as v1.15.0 did; layers 2 and 3 still apply. Nothing about the
  paint path, the panel, the modes, or the log feed changed.

### Tests

- New `WatchdogPolicyTests` (14 checks): the health check's truth
  table (healthy / wedged / paused / still-starting / absent) and
  the gap detector (baseline, ordinary ticks, exactly-threshold, a
  one-hour suspension reported once, backward steps ignored).
- Full suite: **ALL TESTS PASSED**. API6 check build: **0 warnings,
  0 errors**. Protocol: check (34 fixtures), 73/73 package tests,
  type-check — clean. App `tsc --noEmit && vite build` — clean.

### Retest protocol (Dalton)

1. Install v1.15.1 **signed with your own certificate**. If the
   service isn't running after the install, open the app once (it
   now starts the service by itself); the first start registers the
   alarm. In the log: `WatchdogAlarm: registered id=… period=180s`
   — or `WatchdogAlarmError`, which tells us layer 1 is refused on
   this firmware and we lean on layers 2+3.
2. Watch normally for ten minutes: the log should show
   `WatchdogTick source=alarm healthy` every ~3 minutes, and
   nothing on screen or the strip should so much as blink at those
   moments.
3. Let the TV sleep (or power it off with the remote) and wake it.
   **Don't open the app.** Within ~3 minutes the backlight should
   be back on its own. In the log, one of two signatures: a fresh
   `Runtime: version=1.15.1` boot (the alarm relaunched the killed
   service), or `WakeGap` + `WatchdogTick source=wake-gap` (it was
   frozen, not killed, and healed itself).
4. If neither happens, open the app: the banner should now clear
   by itself within seconds, no Start press — that's layer 3, and
   the log from steps 1–3 will say why layers 1–2 didn't fire.

### Ship record

10 content commits ending at **97bf5424** ("docs: v1.15.1 wake
rejoin investigation + build notes"); `Service_App.cs`,
`WatchdogPolicy.cs` and `tizen-manifest.xml` verify-file exact
matches against the remote. Build run **52456526730** — conclusion
**success** outright (the stale flatc step that made v1.15.0's run
read "failure" was already gone from build.yml).
https://github.com/panhead2016/tizen-os-ambilight-pangovee/actions/runs/52456526730
Artifact `tv-package` (default), `ambilight-tv-v1.15.1.wgt`,
**262,305 bytes**, SHA-256
**42f7a2537b14ed9e50e776a8a104dfddaa7ddbf001d7871ae62e183a44e64c4c**
— verified against the artifact's own SHA256SUMS-tv.txt, and the
packaged `tizen-manifest.xml` was read back out of the .wgt to
confirm version 1.15.1, the `media` background category and the
three new privileges all made it in. Saved to the goal's `files/`
folder. Next step is Dalton's: install v1.15.1 (own certificate)
and run the retest protocol above — the log's `WatchdogAlarm` line
is the first thing to look for.
