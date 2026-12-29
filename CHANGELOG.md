# Changelog

All notable changes to `vetro-audio-bridge` are documented in this file.

## [1.5.10-beta] - 2026-12-30

### Fixed
- **Native 7.1 (8ch) TrueHD Atmos Startup-Stall Fix (`Code3BHelper` `6ch`/`8ch` Matrix Deferral)**:
  - On multi-track TrueHD 7.1 Atmos (`8ch`, `channel-mask=0xc3f`) streams with an accompanying 5.1 AC-3 track, `sw_audio_setup` (`FUN_00073d24`) can return stale `in_ch = 6` before `ffdec_truehd` decodes frame #1. `Code3BHelper` previously pre-locked `slot 4` (`audioconvert`) to a `6x6` `mix-matrix`, causing `gst_audio_converter_new` to reject `GST_EVENT_CAPS` (`Invalid mix matrix row size, should be 8` → `could not make converter` → `FAILED to configure`) before `BUFFER`-only `CodeProbe` could fire — looping frames until `RT throttling` / `startup-stall` (~20 s).
  - Updated `Code3BHelper` (`+0x54..+0x61`, unchanged `266 B` size and `BL` targets, compatible with both Tier-1 `1,312 B` and Tier-2 Compact `1,184 B` S85D HDR layouts) to initialize `slot 4` `mix-matrix` to `"<>"` (`HDR+0x100`) for `in_ch == 6` and `8`, allowing native `8ch -> 8ch` (and `6ch -> 6ch`) negotiation immediately while `CodeProbe` applies the exact `8x8` / `6x6` discrete FC boost matrix on Buffer #1 before the first sample is processed.
  - Added regression check in `helper-tests/Program.cs`. Verified **6/6** consecutive cold starts on Samsung `QE65S90CATXXH` (TrueHD 7.1 Atmos + DV P7, `dialogBoostDb=6` and `night/gain6/boost5`) with `SWCH: 0 -> 8`, `/dev/snd/comprC2D7`, `status.swChannels=8`, `activePath=sw-mmpcmsink`, `seekTo` OK, and `0` `multiqueue` `RT throttling` events.

## [1.5.9-beta] - 2026-12-21

### Added & Fixed
- **2024 Samsung S85D (`T-PTMDAKUC-0090`, Tizen 9 PontusM `PTMD`) Full Layer-0A Support — Tier-2 Compact Single-Page `HDR` (Issue #4)**:
  - Added a self-contained **Tier-2 Compact Single-Page `HDR` layout (`1,184 B` `HDR`, `2,374 B` total region, `CreateTable @ +0x464`)** in `Trampoline.cs`, `SemanticPatcher.cs`, and `MusePatcher.cs` with dynamic Thumb-2 relocation (`EncodeThumb2AddWImm12` + `EncodeBL` for `Code3B`, `Code3BHelper`, and `CodeProbe`) and `16 B → 4 B` single-page zero-cave alignment fallback.
  - Unlocks full 37/37 semantic patching (`degradedOptional = []`) on firmwares whose `libmmfplayer.so.0.0.0` `r-xp` segment leaves ~2.4 KiB of single-page zero-cave space (such as 2024 S85D `0x13943c..0x139da8 = 2,412 B < 2,502 B`), while preserving Tier-1 (`2,502 B` / `1,312 B` `HDR`) byte-for-byte on 2023 S90C (EU/NA) and 2026 S95H.
  - Hardened `MusePatcher.UpdateLiveHdr` / `WriteHdrSeqlock` / `RestoreToStock` with `AppliedPlan.HdrLength` persistence and fail-closed `TryReconstructPlanFromApplied` reconstruction so live seqlock updates never overshoot a `1,184 B` Tier-2 `HDR`.
  - Fixed stale `Fingerprint` (`mode=breakthrough-b` → `mode=tv-dsp-only`) on fail-closed `OtaBlocked` transitions and added `Firmware: <profile> | Detail: <message>` to `diagnostics.js` (`formatFullReport`).

## [1.5.8-beta] - 2026-12-20

### Added
- **Experimental Opt-In Hardware 3D Spatial Audio Engine (`hwSpatialMode`, default `'off'`, 100% RAM-only, fail-closed)**:
  - **`AlsaKernelDiscovery` + `KoHollower.Spatial`**: streaming zero-LOH `sdp_alsa.ko` / `sdp_hdmi.ko` / `cmac.ko` symbol discovery (fails closed on `aarch64` or modified prologues) and RAM-only `vab_sp_ro.ko` / `vab_spatial.ko` debugfs modules with automatic crash-safe teardown in `vab_release()` and zero kernel `.text` patching.
  - **`V2b: HW Dolby MS12 Atmos` (`hwSpatialMode='v2b-atmos'`)**: live-verified end-to-end on Samsung QE65S90CATXXH built-in speakers (`AV_SYNC(LOCK) Codec[14]`, `atmosPresent=true`, `MS12 acmod=31`, `co[MAT:LPCM]`). Powers `I2S RX 2` with DMA stopped so `TDSP0 HBR_Parser_GetFrame` unlocks native realtime Dolby TrueHD Atmos MAT 2.0 decoding over the `1.8 MiB` `ioremap_wc` ring, with automatic `main out mute` unmute/restore on start/pause/stop, seek flush (`GST_PAD_PROBE_TYPE_EVENT_FLUSH`), live `hwAudioDelayMs` (`-150..+150 ms`), and instant fallback to Layer 0A (`hwSpatialAutoFallback=true`) for DTS / DTS-HD MA / DTS:X / E-AC-3 / 96+ kHz TrueHD.
  - **`V14: eARC Raw HBR Bit-Exact` (`hwSpatialMode='v14-hbr'`) & `V14+V3: eARC 5.1.2 LPCM` (`hwSpatialMode='v14-pcm512'`)**: bypasses TV DSP via `spdif_bypass_mode=8` (isolated `I2S TX 4`) to transmit bit-exact TrueHD MAT 2.0 HBR (`Pc=0x0016`), DTS-HD MA / DTS:X HBR (`Pc=0x0411`), or 8ch 5.1.2 LPCM with V3 Channel Status `CA=0x2F` (`0x4020` & `0x3910`) directly over eARC from internal TV apps (USB player, Nuvio, Plex, Jellyfin). Verified 100% bit-exact in cableless V12 silicon loopback on S90C (`61 440 / 61 440 B` TrueHD MAT, `32 768 / 32 768 B` DTS-HD/DTS:X HBR, `4 096 / 4 096 B` 8ch 24-bit PCM, `0` bit errors) with fail-closed `earc_state == 7` gating (`fallback-no-earc` → Layer 0A when no eARC sink is active).
  - **Live `muse-server` ES Tap (`CodeSpatialCave` in `libgstffmpeg.so` `r-xp` + `Code3A`/`Code3B`/autoplug branch + `Iec61937Packer` zero-alloc BE16/LE16 + `SpatialBridgeController`)**: zero overhead when `hwSpatialMode='off'` (default), full 1:1 `SIGKILL` / `--verify-stock` rollback (`restored=40/40`, `0` `Oops`/`BUG`).

## [1.5.7-beta] - 2026-12-17

### Fixed
- **Home Screen & TV App Loopback Release on S90C (Issue #2)**:
  - Live `v1.5.5-beta` diagnostics on NA S90C showed that returning to Samsung Home leaves **both** `memory/system/source_type = 16` **and** ALSA `main out source select = 8 (HDMI)` latched to HDMI.
  - Added zero-fork `vconf_get_str` telemetry in `OutputDetector` for `memory/appfw/current_fullscreen_appid` and `memory/appfw/current_partial_appid`, upgrading `HdmiPassthroughController`'s active HDMI viewing check to a 3-signal gate (`source_type 13..16` + foreground `org.tizen.tv-viewer` / no Samsung Home fullscreen or partial overlay + HDMI ALSA route; fails open on older firmware if keys are absent, avoids sticky `memory/eden/show_status=full`, and ignores non-Home overlays like Game Bar/Quick Settings/Volume OSD so HDMI viewing never false-drops).
  - Returning to Samsung Home Screen or launching a TV app now reliably releases `vab_lp` after the `1.5 s` debounce (`armed-idle (home-screen)` / `armed-idle (tv-app-foreground)`).
- **Standby (`memory/pm/state=4`) Zero-MMIO Loopback Release (Issue #2)**:
  - Extended `KoHollower.BuildLoopbackModule(plan, enable: false, ramOnly: true)` to emit a strictly **zero-MMIO** RAM-only module (acquires `state_machine_thread_sem`, clears kernel RAM `is_enable_earc_loopback = 0` — plus RheaL `alsa_sw_dep = 1` — releases `up()`, returns `-ENOENT` with zero `fn_hmon` / `fn_set_state` calls and zero `sdp-hdmi/get` writes).
  - Entering standby (`pmState != 1`) now immediately clears loopback in kernel RAM, flips `loopbackActive = false` (`standby-wait (standby(pm=4)) | loopback=false | edid=true`), persists `loopbackActive: false`, and schedules a single clean HMON/CLKMUX reset on wake (`pmState == 1`) without re-pulsing HPD.
- **Eliminate HDMI Handshake Slowdowns (`Apple TV 4K Connection Test` / `PS5 Pro Cold Boot`) & Accurate Active Path Reporting (Issue #2)**:
  - Split loopback release hysteresis: kept `1.5 s` for Home Screen / non-HDMI transitions and `0 ms` for internal TV app audio / TV Speakers / Optical / BT, while raising transient `"hdmi"` eARC-dip hold (`SpeakerSelection == 2`, `earcOn == false`) to **`8.0 s`** (`EarcTransientDipHoldSeconds`) so 2–5 s resolution/chroma/HDR/VRR renegotiations no longer trigger repeated `AUD_CHG_REACQ_STATE` ping-pong cycles.
  - Shortened guarded HPD pulse duration from `1500 ms` to **`850 ms`** (`HpdPulseMs`, inside Samsung's validated `800..2000 ms` range, preserving Auto Game Mode / ALLM while cutting blackout nearly in half) and added a **`3.0 s`** post-HPD settle window (`HpdPostSettleSeconds`) so FRL 40 Gbps + HDCP 2.3 + ALLM finish cleanly before engaging loopback.
  - Fixed `activePath` reporting (`Program.ResolveReportedActivePath`): when `tvAudioPath == "idle"` and HDMI loopback is active, `status.json`, diagnostics, Control Center (`eARC · HDMI-IN`), and Web UI now report **`hdmi-earc-loopback`** / **`HDMI-IN → eARC Loopback · HDMI <port>`** instead of `Path: idle`.
  - Added `memory/appfw/current_fullscreen_appid` and `memory/eden/show_status` to `diagnostics.js` (`buildAudioProbeCommand()`).

## [1.5.6-beta] - 2026-12-17

### Fixed
- **Eliminate One-Way Volume Ratchet & Idle Drops in `NightVolumeGuard`**:
  - Added `--min-vol` entry-volume floor to `NightVolumeGuard.ComputeExitVolume()` / `--night-vol-guard` and piggybacked live `speaker out gain` capture (`SPK_VOL=`) onto `writeHelperConfig()` when entering Night AGC (`deep` / `spatial`) with zero extra root FIFOs.
  - Exiting Night now skips volume step-down completely when Night AGC (`AV=1`) never engaged during the session (`nightAgcEverEngaged == false` on matching `configFingerprint` -> `reason: "night-agc-inactive"`, 0 FIFOs) or when TV Master Volume was not raised above the pre-Night baseline (`curVol <= entryVol` -> ~10 ms shell fast-skip, `reason: "not-raised"`, zero `.NET` spawn), eliminating the `20 -> 10 -> 4 -> 2 -> 1` volume drop during rapid `Cinema <-> Night` toggling while preserving downward step-down protection (clamped `>= entryVol`) whenever volume actually was raised in Night mode.
- **Instant Stream Sink Detection (`compr*` `inotify`) & Live Mode Responsiveness**:
  - Added Linux `inotify` (`IN_OPEN | IN_CLOSE_WRITE | IN_CLOSE_NOWRITE`) watches on `/dev/snd/compr*` inside `NativeAlsa.AlsaEventMonitor`'s existing `poll()` loop (0 extra threads, 0% idle CPU, `< 1 ms` wake on `comprC2D7` / HW sink open & close), and forced an immediate sink scan (`ProbeMuseSinks`) + `OutputDetector.Probe()` on `cfgChanged` (eliminating the up-to-60 s idle blind spot where rapid mode clicks left `TvDspGuard` in `standby-idle`).
  - Fixed native `TvDspGuard` apply events logging false `" noop"` (`!plan.HasWork` instead of `plan.Script.Length == 0`), restoring immediate post-apply ALSA telemetry refresh (`guardMutated`).
  - Tightened `waitHelperSync` polling to `50 ms` (`index.js`) and added latest-wins `POST /config` coalescing with immediate preset button highlight in `ui.js`.

## [1.5.5-beta] - 2026-12-16

### Fixed
- **Physical SoC Port Mapping in `vab_hpd.ko` — Restores Post-Restart Auto Game Mode / ALLM & Protects Real eARC Port (Issue #2)**:
  - Disassembly of `tztv_hdmi_switch_api.ko` and `sdp_hdmi.ko` revealed that `earc_port_on_board` and `tztv_hdmi_soc_switch_request_hpd_toggle_w_time` use **physical** SoC ports (reversed `DCBA [3,2,1,0]` on S90C: logical HDMI 4 = physical port `0`, logical HDMI 3 eARC = physical port `1`), whereas `vab_hpd.ko` previously passed the **logical** port index directly (pulsing HDMI 1 instead of HDMI 4 after boot `DATA_RELOAD`, preventing PS5 Pro from re-sending `HF-VSIF ALLM=1`).
  - `HdmiKernelDiscovery` now dynamically discovers `Util_GetInputPort` and its entry instruction inside `tztv_hdmi_switch_api.ko`, and `KoHollower.BuildHpdModule` (fail-closed when missing) translates `logicalPort → physicalPort` in ring 0 with entry-opcode and `<= 3` bounds checks before comparing against physical `earc_port_on_board` (`-EACCES`) and pulsing HPD on the verified physical SoC port.
  - Verified byte-for-byte on NA/EU S90C `2.1FS` and `2.0` EDIDs that our CTA-861 Block 1 rewriter preserves **HDMI Forum VSDB (`ALLM=1`, `VRR 48–144 Hz`, `FRL 40 Gbps`)**, **HDMI 1.4 VSDB (`CEC PA`, `CNC Game=1`)**, and **AMD FreeSync VSDB** 100% bit-for-bit intact.
- **Home Screen Loopback Release & Wake/CEC Hysteresis (Issue #2)**:
  - Fixed sticky `memory/system/source_type = 16` on Samsung Tizen 9 Home Screen by gating active HDMI viewing on **both** HDMI `source_type (13..16)` **and** ALSA `main out source select` routed to HDMI (`HDMI DEC0`/`HDMI DEC1`/`HDMI`, read via single-ioctl `NativeAlsa.TryReadEnumName` in `OutputDetector`), releasing `vab_lp` cleanly when returning to Home Screen (`None` / `MULTIMEDIA DEC0`, `armed-idle (home-or-non-hdmi)`).
  - Added deadline-driven settle/debounce hysteresis (`1.5 s` engage & one-time auto-HPD settle on HDMI entry/wake; `1.5 s` release debounce on non-HDMI or transient eARC dips on `SpeakerSelection == 2`, while keeping **0 ms immediate release** for internal TV app audio), eliminating wake/CEC auto-switch disruption and inline HDMI sync-box (FancyLED) flickering. Never pulses HPD on Home Screen.
- **HDMI-IN Disable Sync, `rmmod` Retry & Stock Verify UI Clarity (Issue #2)**:
  - Added bounded retry/backoff (`DeleteEdidModuleWithRetry`, up to 5 attempts on transient `EAGAIN`/`EBUSY`) for `delete_module("vab_edid", O_NONBLOCK)` across `UninstallEdidHook`, `RestoreAll`, and `RestoreFromDiskStateIfNeeded`.
  - Flushed `hdmiPassthrough.state = "restoring"` before `RestoreAll()` and extended `index.js` `waitHelperSync` (`3.5 s`) to wait for `restoring → disabled` before returning `POST /config`.
  - Added structured `failReason` to `VerifyStockReport` (`--verify-stock`) and updated the Web UI **Last Stock Verify** chip to clearly distinguish **`ACTIVE (patched) · edid=stock`** (expected when Layer 0A Engine remains enabled) from real failures (**`FAIL (vab_edid loaded)`**, **`FAIL (disk-fw)`**, **`FAIL (rxp-modified)`**).
- **Enhanced HDMI Diagnostics Telemetry (`diagnostics.js`)**: Included `memory/system/source_type`, `memory/pm/state`, ALSA `main out source select`, and a compact `HDMI-IN:` summary header line in 1-click diagnostic reports.

## [1.5.4-beta] - 2026-12-16

### Added
- **Standalone `HDMI-IN Only` Mode (Decoupled `HdmiPassthrough` from `Enabled`)**:
  - Decoupled external HDMI-IN → eARC passthrough (`hdmiPassthrough`) from the internal-app Layer-0A switch (`enabled`) across the entire stack (`HdmiPassthroughController.cs`, `Program.cs`, `config.js`, `index.js`, `ui.js`).
  - Users with external HDMI players (e.g., Nvidia Shield, Apple TV, Blu-ray players, consoles) can now run standalone HDMI-IN DTS / DTS-HD MA / DTS:X / TrueHD passthrough (`enabled=false, hdmiPassthrough=true`) without patching `muse-server`, activating TV DSP Guard, or mounting `pp-whitelist` (`state: "hdmi-only"`, `allRxpStock: true` verified live on S90C).
  - Switching `enabled` live (`true ↔ false`) while `hdmiPassthrough=true` updates config in-place without restarting the watcher or disrupting active `vab_edid` / loopback state; disabling both switches cleanly stops the watcher and performs a 1:1 stock rollback (`CrossShardLock`, `RestoreFromDiskStateIfNeeded`, fail-closed defaults preserved).
  - Updated Web UI and Vetro Control Center card (`HDMI-IN Only`) to clearly separate **Enable Layer 0A Engine (TV Apps)** from **HDMI-IN eARC Passthrough (Independent)**.

### Changed & Performance
- **Leaner `.vplugin` Bundle (`-57.6 KB` / `-13.3%`, `432,050 B → 374,445 B`, `153.9 KB` headroom under Vetro's `528,384 B` cap)**:
  - **`#if DEV_CLI` Compilation Gating (`AudioBridge.csproj`, `Program.cs`, `TvDspGuard.cs`)**: Excluded developer-only CLI tools (`--self-test`, `--smoke-play` + 14 `libcapi-media-player.so.0` P/Invokes, `--bench-native`, `--discover-check`, `--hdmi-discover-check`, `BenchmarkReadAvocBatch`) from production `Release` builds (`553,472 B → 476,672 B` DLL, `-76.8 KB`), while keeping `Debug` / `-p:DevCli=true` builds and `helper-tests/AudioBridge.Tests` 100% intact.
  - **ES5 JS + HTML/CSS/Inline-`<script>` Minification in `pack.cjs`**: Added a zero-dependency, Node 4.4 / ES5 & CSP-safe minifier with string-concat folding, optimal quote selection (minimizing JSON `\"` escaping), ASI-safe compaction, and HTML/CSS/inline-script minification for `ui.js` (keeping readable sources in git and validating every minified artifact via `vm.Script`).
  - **UEP-Safe Z85 Embedded Helper Encoding (`audio-bridge.dll.gz.z85`)**: Replaced Base64 (`1.333×`) with ZeroMQ RFC 32 Z85 (`1.25×`, zero `"` or `\` JSON escaping overhead, `280,481 B → 236,855 B`), decoded in Node (`vetrotvapp.svc`) to an atomic temporary `.gz` staged for signed `gzip -dc` in `root-agent` (`0 B` added to `ExecStopPost`, zero unsigned `.sh` scripts, zero leaked temp files, `.dll.sha` cache hit fast-path, live-verified on S90C Tizen 9).

## [1.5.3-beta] - 2026-12-16

### Added
- **Night Volume Guard & Selectable Night Styles (`deep` / `spatial` / `gentle`)**: Added automatic speaker-only master volume step-down guard (`--night-vol-guard`, isolated from `--watch` so `sound_manager` is never loaded into the resident watcher process) plus selectable Night styles (`Deep`, `Spatial`, `Gentle`) in Web UI, Control Center, and config validation (`[NV2]/[NV3]/[NV4]`).
- **Q-Symphony Phase 1 Detection, Read-Only Telemetry & Diagnostics (Issue #3)**:
  - Completed Q-Symphony output detection across all three Samsung transports: wired HDMI/Soundframe (`8`/`12`/`17` → `symphony`), Optical/Soundframe Optical (`9`/`18` + `symphony sound enable` → `optical-symphony`), and Wi-Fi/Soundframe Wi-Fi (`10`/`16` or `'wifi symphony tv enable'` → `wifi-symphony`), watching `'wifi symphony tv enable'` (`Routing`) and `'symphony sound mode'`/`'symphony stereo mode'` (`Telemetry`) in `NativeAlsa.AlsaEventMonitor`.
  - Added strictly read-only, active-only, `-ENOENT`-cached Q-Symphony ALSA telemetry (`wifiSymphonyTv`, `symphonyMode`, `symphonyStereoMode`, `symphonyDspVersion`, `symphonySoundbarInfo`, `mainOutDelayMs` from `'main out delay'`, `spdifOutDelayMs`, and `soundObjectGain`) in `status.json`, `GET /plugins/audio-bridge`, and a conditional **Q-Symphony** Web UI row (hidden when inactive; zero extra syscalls on standalone TV speakers, zero writes to Q-Symphony ALSA/AVOC controls).
  - Brought wired eARC Q-Symphony (`symphony` with `earcOn` and `SpeakerSelection != 17`) to parity with plain `earc` for opt-in `ComputeForceSwAc3` when `earcDspMode != "bit-exact"` and `!IsEffectivePassThrough`, while keeping `optical-symphony`, `wifi-symphony`, ARC-only, and Soundframe `17` excluded from SW AC-3 hijack (preserving working 5.1 Dolby Digital alongside lossless unlock and upstream `Keep DSP` Dialog Boost / Limiter), and added explicit Q-Symphony DSP reason labels (`symphony-*`, `wifi-symphony-*`, `optical-symphony-*`, `symphony-passthrough-bypass`).
  - Extended 1-click **Collect Diagnostics** (`diagnostics.js` `buildQsymphonyProbeCommand()`) with a read-only `=== Q-SYMPHONY ===` probe capturing all 15 Card 0 Q-Symphony/delay/gain ALSA controls, Card 1 `'amp center speaker mode'`, and 14 `ssc-service`/`acm-service`/`hdmicec-service` Buxton/vconf keys (including proper `memory/*` Buxton2 layer dispatch).
- **Opt-In Experimental HDMI-IN → eARC Bitstream Passthrough (Default OFF, Issue #2)**: Adds an isolated, 100% RAM-only, fail-closed external HDMI 1–4 → eARC passthrough engine for **DTS**, **DTS-HD MA**, **DTS:X**, and **Dolby TrueHD / Atmos** while keeping default users strictly userspace-only:
  - **Cross-Region Dynamic On-Device Discovery (`KoElfParser` + `HdmiKernelDiscovery`)**: Dynamically inspects the TV's own stock `cmac.ko`, `sdp_hdmi.ko`, and `tztv_hdmi_switch_api.ko` (zero hardcoded offsets or EU-only `vermagic`), supporting direct-SoC ARMv7 topologies (**PontusM**, **RheaL**, **RheaM**) and failing closed safely on One Connect Box models (`is_ocl` / `one-connect-unsupported`), `aarch64`, or unrecognized kernels.
  - **Universal HDMI 2.0 (`0x733F`) + HDMI 2.1 (`2.1FS` / `0x7340`) CTA-861 EDID Injection (`KoHollower`)**: Builds a resident rollback-capable `vab_edid.ko` in RAM that injects DTS 6ch, DTS-HD MA, and DTS:X SADs into both HDMI 2.0 and HDMI 2.1 (`2.1FS`, preserving 4K120/VRR/DTDs) EDIDs without colliding with `EdidSelfTest`. Optional sub-toggle allows disabling EDID injection for external EDID spoofers (e.g., HDfury).
  - **Synchronized Loopback, Auto-HPD, Power-State Safety & Cross-Shard EDID Lock (`HdmiPassthroughController` + `CrossShardLock`)**: Synchronizes `vab_lp.ko` with `down_interruptible`/`up(&state_machine_thread_sem)` for race-free HMON/CLKMUX/DMAC switching, enforces a ring-0 `earc_port_on_board` (`-EACCES`) guard in `vab_hpd.ko` so the eARC soundbar port is never HPD-toggled, settles `EdidTask` (`600 ms`) inside `try/finally sdp-hdmi/get..put` with `pmState == 1` standby guards and `10 s` wake settle, serializes all EDID / `DATA_RELOAD` / HPD operations across shards via kernel `flock("/tmp/vetro-hdmi-edid.lock")` (full coexistence with `vetro-lldv-bridge`), coordinates automatically with internal TV apps, and rolls back 1:1 on disable, stop, or `ExecStopPost` (`rmmod vab_edid`).
  - **Web UI Controls & Diagnostics Dump Support**: Adds *Experimental — HDMI-IN eARC Passthrough* toggles and live status chips to the Audio Bridge Web UI, plus an opt-in *Include HDMI kernel modules & EDIDs* checkbox in the 1-click diagnostics bundler.
- **Offline Community Dump Verifier (`scripts/verify_hdmi_dump.py`)**: 1-command offline verification tool combining `--hdmi-discover-check --emit-dir`, `pyelftools` + Capstone ARMv7 machine-code auditing of all 4 generated modules, and direct ARMv7 A32 simulation of CTA-861 EDID rewriting across all HDMI 2.0 & `2.1FS` templates. Offline-verified `VERDICT: PASS` against NA Samsung S90C (`T-PTMCAKUC-0090-REL-202603190200`) and EU S90C (`T-PTMCDEUC-0090`) firmware dumps.

### Changed & Performance
- **Wave 1 — Lean Bundle, Zero-LOH Verification & Smarter Caching (`[CM1]/[H3]/[N1]/[N2]/[D1]/[D2]/[D7]`)**:
  - Migrated full host unit/mock tests into dedicated `helper-tests/AudioBridge.Tests` (excluded from `.vplugin`) with ES5/CSP-safe JS compaction in `pack.cjs`, keeping bundle size ~99 KiB below Vetro's `524,288 B` limit.
  - Replaced full-segment LOH reads in `VerifyStockRxp` with 64 KiB `ArrayPool<byte>` streaming + `IncrementalHash`, cached per-PID live metadata in `MusePatcher`, guarded `libcapi` probes, compacted `buildRestoreTvDspSnippet()` to scan `amixer controls` once, and added Engine-Off status caching + coalesced `GET /status` + lean `stop()` ordering.
- **Wave 2 — Streaming HDMI Discovery & Q-Symphony Telemetry Split (`[QS1]/[QS3]/[QS4]/[H1]/[H2]/[H4]/[H6]/[H7]`)**:
  - Split `OutputDetector` scene telemetry from routing probes (`[QS1]`), gated Q-Symphony diagnostics behind active state (`[QS3]`), and switched `HdmiKernelDiscovery` to streaming sequential `.ko` parsing + RAM-only persisted offset plan (`hdmi-plan.json`) + non-blocking `starting/discovering` status flush + O(1) `/sys/module` checks (`[H1]/[H2]/[H4]/[H6]/[H7]`).
- **Wave 3A — 1-FIFO Live Switching, Deadline Loop & Native Zero-Alloc Scans (`[N3]/[N4]/[N6]/[D4]-[D10]/[CM2]`)**:
  - Cut live preset changes to **1 root FIFO** (`writeHelperConfig` only), skipped redundant `--restore-only` on `CLEAN_STOP=1`, batched `.dll.sha`-cached `extractBinary` + `writeHelperConfig`, verified `pp-whitelist` mount inline, eliminated `RegexOptions.Compiled` overhead, switched `/proc` PID/thread-stop scans to zero-alloc `libc` `opendir`/`readdir64`/`openat`, and replaced fixed polling with a unified deadline-driven `ComputeLoopWaitMs` loop across `TvDspGuard` and `HdmiPassthroughController`.
- **Wave 3B — Single-Page Thumb-2 Trampoline & `muse-server` Hot-Path Optimizations (`[M1]-[M3]/[M5]-[M7]`)**:
  - **`[M6]`**: Tightened `Code3B` (`186 B → 148 B`), relocated `CodeSetArgDup` to `0x139478`, reclaimed the 48 B `HDR+0x58..+0x87` gap (0 B taken from `StringPool`), and tightened `CodeProbe` (`378 B → 362 B`, LDM/STM HDR snapshot) — keeping the entire `2,502 B` trampoline strictly inside the single `0x139000` 4 KiB page (`0` new COW pages).
  - **`[M1]`**: Added an in-place doubly-linked `GList` splice in `Code3BHelper` moving `slot 7 (vab-split)` immediately before `slot 13 (audioresample)` (right after `slot 9 F32LE interleaved`) on 96/192 kHz streams (~51× fewer `audioresample` calls).
  - **`[M3]`**: Set `audiobuffersplit` `output-buffer-duration = "8/375"` (`1,024 / 2,048 / 4,096` exact frames at `48 / 96 / 192 kHz`), eliminating `mmpcmsink` VLA wraparound / double `memcpy`.
  - **`[M2]`**: Automatically disabled `rglimiter` (`slot 17 enabled="false"`) for `1.0` Mono / `2.0` Stereo streams in both `Code3BHelper` and live `CodeProbe` while preserving `0 ms` live switching for 3.0+ MCH.
  - **`[M5]`**: Added a Thumb-2 `MOV.W Rd, #imm32` encoder/decoder so `mmf_q2_5m_1..4` and `mmf_q2_cap_2..3` dynamically honor `VodBufferTuning=false` (stock 5/15 MiB) and `ComputeSafeRingBufferBytes()` (e.g. 32 MiB on 300 MiB cgroup-capped TVs).
  - **`[M7]`**: Added byte-level HDR payload deduplication (`HdrPayloadEquals`, ignoring `hdrSeq` at `+0x8c..+0x8f`) in `WriteHdrSeqlock` to skip redundant `/proc/<pid>/mem` writes and `hdrSeq += 2` wakeups on TV-DSP-only config changes.

### Fixed
- **Eliminated Disable `SIGABRT` & Hardened `systemd` Teardown (`[SG1]/[SG2]/[SG3]`)**: Added `WatchShutdownScope` with atomic shutdown state machine and shared join deadline, replaced multi-fork `systemctl` polling with atomic single-fork `systemctl show -p ActiveState -p LoadState`, and added bounded `reset-failed` recovery on sticky `LoadState=loaded` / `UnitExists`.
- **Rapid `disable → install → enable` Staging Race (`helper-manager.js`)**: Reordered `startWatcher()` to execute `stopUnitOnly()` (including retries and `UnitExists` recovery) strictly **before** `extractAndWriteConfig(cfg)` and `systemd-run`, preventing an asynchronous `stopCleanup` (`rm -rf /tmp/vetro-audio-bridge`) from wiping a freshly extracted `audio-bridge.dll` (`status=255/EXCEPTION`).
- **Q-Symphony Diagnostics Layer & Non-Finite Guard**: Dispatched Buxton2 `memory/*` keys to the `memory` layer in diagnostics and guarded non-finite `speakerSelection` values in `OutputDetector`.

## [1.5.2-beta] - 2026-12-15

### Added
- **Automatic Post-Stop Stock Verification & RAM Receipt (`/tmp/vetro-audio-bridge-last-verify.json`)**: Automatically verifies `muse-server` `r-xp` segments and on-disk firmware baselines right after restoring stock bytes on watcher teardown (`watcher-stop`) and `--restore-only` (`restore-only`), persisting a SMACK-readable RAM-only JSON receipt that stays inspectable via `cat` even after disabling the Vetro shard, is logged by `stopAndCleanup()` / next `start()`, and is surfaced in the Web UI (**Last Stock Verify** chip) and `Restore Stock Now` feedback.

### Fixed
- **Fast Clean `SIGTERM` Watcher Teardown on `.NET 6/8/10+`**: Fixed `RegisterPosixSignals()` reflection lookup to resolve `PosixSignalRegistration` from `System.Runtime.InteropServices` / `System.Private.CoreLib` (previously returned `null` on `.NET 6+`, forcing a 6 s `ProcessExit` timeout + fallback `ExecStopPost --restore-only`), cutting shard disable/teardown to a fast clean `watcher-stop` cycle.
- **Top-Level `mmpcmPatched` in Vetro Plugin Status**: Exposed `mmpcmPatched` (and `lastVerify`) in `GET /plugins/audio-bridge` summary output alongside `status.json`.
- **Teardown Verification Safety**: Gated `/tmp/vab.ok` (`CLEAN_STOP_SENTINEL`) on post-stop `allRxpStock` verification when patches were active so `ExecStopPost` still runs `--restore-only` if verification fails, consumed `/tmp/vab.ok` in `stopUnitOnly()` after `ExecStopPost` finishes, validated live non-zombie `muse-server` PIDs before verifying, and enforced source + timestamp checks when reading post-stop receipts.

## [1.5.1-beta] - 2026-12-15

### Added
- **Dynamic Semantic ARMv7 Thumb-2 Discovery Engine (`SemanticPatcher`)**: Replaced hardcoded S90C SHA-256 firmware checks with a pure-C# `.NET Core 3.1` ELF32 ARMv7 semantic patcher that dynamically locates and verifies all 37 Layer-0A sites (`libgstffmpeg.so`, `libmmfplayer.so.0.0.0`, `libgstmmpcmsink.so`), stack-frame offsets (triple-witness `mmf_ret_channels` `[sp, #imm]` discovery), single-page `r-xp` trampoline caves, `.bss` `swCh` cell, and relocatable Thumb-2 trampolines via `PT_LOAD` runtime mapping. Verified 100% byte-exact against both Samsung **S90C (2023 Tizen 9)** and **S95H / RoseM (`T-RSMFDEUC-0090`, 2026 Tizen 9)** retail binaries, while still failing closed into safe **`tv-dsp-only`** mode on any unrecognized or incompatible firmware.
- **Tightened `76 B` `MmpcmCave` & Universal `gst_base_sink_set_max_lateness` Patching**: Shrunk `MmpcmCave` from `84 B` to `76 B` so it fits S95H's exact `76 B` `.eh_frame`-to-`PT_LOAD[1]` zero-cave (`0xbd78..0xbdc3`), and generalized `gst_base_sink_set_max_lateness@plt` scanning to neutralize all 4 callsites (including `gst_mmpcmsink_init`) on both S90C and S95H.
- **Read-Only `mchPcmOutCh` Telemetry (2026 S95H eARC)**: Added strictly read-only monitoring of ALSA `'mch pcm output channel'` (cached `-ENOENT` on older TVs so zero hot-loop syscalls occur), surfaced in `status.json`, Web UI (`eARC / S/PDIF Format`), and Diagnostics — with zero ALSA writes.
- **Offline `--discover-check` CLI Flag**: Added `--discover-check <libmmfplayer.so> <libgstffmpeg.so> <libgstmmpcmsink.so>` to the helper binary for offline firmware verification.

### Fixed
- **Multi-Path & Non-Fatal `plusplayer_whitelist_conf.ini` HTTP Routing**: Added multi-path candidate discovery across all 6 Samsung firmware paths (including S95H's `/etc/multimedia/models/plusplayer_whitelist_conf.ini`) in PID 1's mount namespace, updated `ExecStopPost` cleanup to cover all candidate paths within Vetro's command budget, and made missing or unsupported-schema whitelist files strictly non-fatal so they never block plugin boot, WRT hooks, or roll back `routeHttpToMuse`.
- **Clean Fail-Closed `tv-dsp-only` Loop, Full-RELRO VMA Mapping & Restore-From-Plan**: Eliminated the 5-second `ota-blocked` retry loop when semantic discovery fails closed, added Full-RELRO split-VMA resolution for `SwChAddress` and `VerifyStockRxp` (skipping `ld.so`-relocated `PT_LOAD[PF_R|PF_W]` `r--p` `.got`/`.data.rel.ro` pages while preserving Tizen 10 `-z separate-code` `.rodata` verification), added a sub-millisecond `stat(2)` cache in `SemanticPatcher.DiscoverCached` so cold-boot `ApplyMmpcmIfMapped` completes well inside `CodeWaitMmpcm`'s `150 ms` window, skipped zombie processes in `FindMuseServerPid`, and persisted all discovered runtime addresses and stock bytes in `applied-plan.json` for deterministic 1:1 restore without re-scanning.

## [1.5.0-beta.3] - 2026-12-14

### Changed
- **56% Lower TrueHD Audio-Thread CPU (`audiobuffersplit` Coalescing)**: Prepended GStreamer's built-in `audiobuffersplit` (`20 ms` frames, 24-bit bit-exact across 2.0/5.1/7.1 48/96 kHz) inside `muse-server`'s audio bin when available, cutting real-time TrueHD playback CPU from `50.4%` to `22.0%` (-80% kernel time, 19× fewer voluntary context switches) and eliminating mid-movie audio stutter on high-bitrate remuxes.
- **Event-Driven Helper, Zero-LOH Inspection & Leaner Footprint**: Switched speaker-selection detection to direct `libvconf.so.0` (`vconf_get_int`, avoiding 71 transitive libraries and 3 GLib/GDBus threads), moved ALSA and `inotify` monitors to `eventfd`-backed infinite `poll()`, parked `mmpcm-watch` once patched, inlined fast native output probes (eliminating 3 `.NET ThreadPool` threads), replaced `/proc` directory scans with zero-alloc `libc` `opendir`/`readdir64`/`readlinkat`/`faccessat`, streamed `libavcodec`/ELF symbol lookups without LOH spikes or `dlopen`, removed `System.Linq.Expressions` signal compilation, enabled `System.GC.ConserveMemory` + `System.Runtime.TieredCompilation=false`, and cached `TvDspGuardSnapshot`, `EffectiveDspPlan`, and Shard mount-status reads (cutting helper threads `13 → 8`, steady-state helper CPU `~8×` to `0.13%`, and background `alsa-events`/`mmpcm-watch` idle wakeups to `0/s`).
- **Unity-Gain Limiter Bypass & Safe Ring-Buffer Cap**: Bypassed `rglimiter` when both base gain and dialog boost are `0 dB` (saving ~2.75% audio-thread CPU on unity streams) and wired `DeviceCapabilities.ComputeSafeRingBufferBytes()` directly into HDR generation for memory-constrained TVs.
- **Visibility-Aware Web UI Polling**: Paused 3-second Web UI polling while the tab is hidden (`document.hidden`) and refreshed immediately on return.

### Fixed
- **Live `swChannels` Detection & 4 Hz `/proc/<musePid>/mem` Contention**: Fixed `Code3BHelper` initial probe generation (`movs r2, #1`) so active-track `CodeProbe` populates `*swChPtr` on buffer #1 without multi-track clobbering, restoring live `swChannels` reporting in `status.json` / Web UI and ending continuous 4 Hz `/proc/<musePid>/mem` `mmap_lock` reads during playback.

## [1.5.0-beta.2] - 2026-12-10

### Fixed
- **Crash-Free Live Reload, Disable & Upgrade During Active Playback**: Fixed `muse-server` `SIGSEGV` when disabling, upgrading, or reloading Audio Bridge mid-stream by passing exact `GST_PAD_PROBE_TYPE_BUFFER` (`0x10`) in `AttachProbe`, retiring active pad probes safely with `GST_PAD_PROBE_REMOVE` (`2`) via an 18-byte self-removing stub while `libgstmmpcmsink.so` is mapped, draining for `>= 220 ms` (`> CodeWaitMmpcm` `150 ms`), and verifying all `muse-server` threads are stopped (`/proc/<pid>/task/*/stat`) during atomic restore.
- **Zero-Overhead `waiting-mmfplayer` Polling & Clean Stop Budget**: Added a lightweight `AreCoreMuseMapsReady` gate while waiting for `libmmfplayer.so` + `libgstffmpeg.so` to map after `muse-server` respawns (avoiding 4×/s capability/HAL probes while idle), skipped redundant `--restore-only` invocations via the `/tmp/vab.ok` clean-stop sentinel, and raised `STOP_BUDGET_MS` to `9000 ms` so live teardown completes cleanly without tripping `ExecStopPost`.

## [1.5.0-beta.1] - 2026-12-10

### Added
- **Cross-Tizen `.NET Core 3.1+` Runtime & Dynamic Inspection**: Single helper binary with automatic major-version roll-forward (`.NET Core 3.1` through `.NET 6+`), dynamic `ELF32`/`ELF64` & memory map inspection, and live `libavcodec` decoder probing (`TrueHD`, `DCA`, `DCA-XLL`, `AC-3`, `E-AC-3`) across `armv7l` and `aarch64`.
- **Automatic Capability Detection & 1-Click Cross-Tizen Diagnostics Web UI**: Automatically selects the safest supported mode (with fail-closed TV DSP-only fallback on unsupported firmware), caps HTTP ring buffers to `32 MiB` on memory-constrained TVs, and adds a **Cross-Tizen Support & Diagnostics** Web UI card (auto-highlighted in `tv-dsp-only`/`ota-blocked`) with 1-click **`Export Fingerprint`** (+ GitHub Issue template), **`Collect Diagnostics`** (`POST/GET diagnostics/report.txt`), and **`Package Firmware Libraries (.tar.gz)`** (`POST/GET diagnostics/bundle`, with opt-in **`Include sdp_alsa.ko (eARC R&D, +3–5 MB)`** checkbox, direct download URL, and ready-to-paste `curl` command).
- **Atomic Patching & Lifecycle Hardening**: Pause-and-patch memory updates with persistent 1:1 rollback on stop/crash/restart, strict `<4 s` shutdown budget, clean restart/PID adoption handling, and reliable mount-namespace HTTP routing.

### Fixed
- **Full 64 MB Forward HTTP Read-Ahead for 4K HDR10+ Remuxes**: Raised internal streaming queue caps to a full `64 MB` forward buffer, eliminating read-ahead stalls and TCP zero-window pauses on high-bitrate streams.
- **Real-Time Priority for HTTP Streaming Threads**: Elevated HTTP streaming threads above demuxer priority (with `nice -10` fallback) to prevent scheduler starvation during bitrate spikes.
- **60 ms Audio Cushion Without Dropping Late Frames**: Defaulted audio pre-buffer cushion to `60 ms` while preserving unlimited late-frame tolerance.
- **Accurate Multi-Track Channel Detection**: Prevented secondary audio tracks from overwriting the active stream's channel count.
- **Low Idle CPU & Coalesced ALSA Updates**: Cached ALSA control IDs, coalesced wakeups (10x fewer kernel ALSA writes), optimized file-descriptor/map scanning, and gated fallback polling when `inotify` is active (`0.0%` idle CPU).
- **Complete HAL Telemetry in `Export Fingerprint`**: Populated live ALSA, AVOC, eARC, 3D, AI Sound, 7-band EQ, Amplify, and Game Mode capabilities in `status.json` and plugin status so `Export Fingerprint` reports full hardware diagnostics.
- **Q-Symphony & Stale ALSA Routing Hardening**: Made `SpeakerSelection == 0` authoritative over lingering `symphony`/`earc`/`arc`/`wifi`/`bt` ALSA flags (with `buxton2ctl` fallback), prevented SW AC-3 forcing on Optical/HDMI/Wi-Fi Q-Symphony routes, excluded Wi-Fi Q-Symphony (`10`/`16` -> `wifi-symphony`) from digital Pass-Through, and gated `TvDspGuard` & `ExecStopPost` DNSE writes on standalone TV speakers so Q-Symphony DNSE is never disturbed.
- **TV Stock Mode Clarity, Pure Unlock Only Web UI Toggle & True `tvDspGuardMode = "off"` Isolation**: Renamed `Original (Music)` to `Original (TV Stock)` across Control Center, Web UI, and docs; added a live **`Keep Samsung Standard TV Modes (Pure Unlock Only)`** checkbox in Web UI (`#cfgKeepTvModes`) that switches to 24-bit bit-exact unlock with `tvDspGuardMode = "off"` and AC-3/E-AC-3 SW dialog boost disabled; stopped preset buttons (`Cinema`, `Clear Dialog`, `Max Dialog`, `Night`) from overwriting a user's `tvDspGuardMode` preference; and ensured `tvDspGuardMode = "off"` leaves 100% of Samsung's TV Sound Mode, Adaptive Sound+, AutoVolume, 3D, `dnse ai sound`, and 7-band EQ untouched (including Night mode).

## [1.1.0-beta.1] - 2026-12-10

### Added
- Calibrated TV speaker presets and Cinema styles (`spatial-ai`, `spatial-smooth`, `living-room`, `3d-surround`, `amplify-3d`, `pure`, `original`) with RAM-only 7-band EQ curves, `dnse ai sound` vocal filter, and an `AI + 3D` hard safety interlock.
- Optional SW AC-3 / E-AC-3 dialog boost routing and `3.0 / 4.0 / 5.0 -> 5.1` zero-LFE channel padding with live `swChannels` detection.
- Native in-process `libasound.so.2` (`NativeAlsa` + `AlsaEventMonitor`) and non-variadic `libsystemd.so.0` `sd_bus` (`NativeAvoc`) fast paths with automatic shell fallback, plus read-only `--bench-native` CLI diagnostics.
- Muted `DEC0` pre-roll arming (`PreRollWindowMs = 3000`) on fresh `mainOutSource != 10 -> 10` transitions so trailers and PlusPlayer streams engage the active preset before unmute.
- 20-entry RAM-only `tvDspGuardEvents` ring buffer and live ALSA telemetry (`alsaAutoVol`, `alsaSoundMode`, `dnseScene`, `dnse3dOn`) in `status.json`.

### Fixed
- Eliminated 1.5–5.6 s loud trailer startup bursts caused by sequential `amixer`/`busctl` subprocess forks stalling under media-decode CPU load.
- Fixed ALSA-vs-AVOC D-Bus cache desyncs on stream open via `+600 ms` settle rechecks, `bounceSm`/`bounceAv` recovery with 30 s anti-thrash backoff, and apply/restore timeout retries without falsely latching `_engaged`.

## [1.0.0] - 2026-12-06

### Added
- Initial system-wide Layer-0A native `muse-server` + `mmpcmsink` engine with Tier 1 + Option 2a 0 ms live mid-stream DSP updates (3-step `hdrSeq` seqlock), fail-closed OTA SHA-256 verification, VOD HTTP buffer tuning, and RAM-only TV Speaker DSP Guard.
