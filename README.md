# Lossless Audio Bridge (`vetro-audio-bridge`)

**System-wide lossless & cinema audio unlock, instant 0 ms live DSP, and 4K HDR10+ remux playback stability for Samsung Tizen TVs** — packaged as a 100% reversible, RAM-only [Vetro](https://github.com/andrearicci93/vetro) Shard (**`v1.5.10-beta`**).

> *(Looking for the older standalone `v0.2.0-beta.2` engine? It is preserved on branches `legacy/dec1-0.2.0` and `beta`.)*

---

## Why Lossless Audio Bridge?

Out of the box, modern Samsung Tizen TVs block **DTS**, **DTS-HD Master Audio (XLL)**, **DTS:X**, **Dolby TrueHD**, and high-resolution multichannel **FLAC** — forcing media servers to transcode audio down to lossy stereo/AC-3 or leaving you with silence. On top of that, multichannel PCM playback on built-in TV speakers often suffers from quiet dialogue buried under loud effects, and high-bitrate 90–130 Mbps 4K HDR10+ remuxes can stutter due to small internal HTTP read-ahead buffers.

**Lossless Audio Bridge** fixes all three natively inside the TV's own media engine:
- **Zero external transcoding** — plays DTS, DTS-HD MA, DTS:X, Dolby TrueHD, and 24-bit Hi-Res FLAC directly on the TV across apps.
- **Zero writes to read-only TV partitions or sound settings** — everything lives in RAM and rolls back 1:1 on stop, disable, or reboot.
- **Instant 0 ms live tuning** — switch Cinema styles, Clear Dialog, Night, or Bit-Exact mid-movie from the Vetro Control Center or Web UI without restarting playback.

---

## Key Features

### 1. System-Wide Lossless & Cinema Audio Unlock
- **Supported Formats**: **DTS**, **DTS-HD MA (XLL)**, **DTS:X**, **Dolby TrueHD**, and **Hi-Res FLAC** (24-bit, 48/96 kHz, up to 7.1 channels).
- **Works Across Apps**: Unlocks native decoding system-wide for `AVPlay`-based apps (Nuvio/Stremio, Plex, Jellyfin, Emby, USB/DLNA player) with zero extra player reloads.
- **Automatic Channel Layout Padding**: Pads non-standard `3.0 / 4.0 / 5.0` layouts to `5.1` (zero-LFE) with live channel tracking so no channels are dropped.
- **Optional Software AC-3 / E-AC-3 Dialog Boost**: Optionally routes standard Dolby Digital (`AC-3`, default ON on TV speakers) and Dolby Digital Plus (`E-AC-3`, optional) through the live DSP path so your dialogue & cinema presets apply consistently, while automatically stepping aside for external outputs and Atmos.

### 2. Instant 0 ms Live Sound Modes & DSP
Switch presets on the fly from the **Vetro Control Center** card or the **Audio Bridge Web UI** with zero playback interruption:

| Mode | Best For | Behavior |
|---|---|---|
| **Cinema** | Movies on TV speakers (7 selectable styles) | Balanced punch + dialogue clarity with 7 tuned styles: `Spatial AI` *(default)*, `Spatial Smooth`, `Living Room` *(Warm)*, `3D Surround`, `Amplify 3D` *(Loud)*, `Pure`, and `Original`. |
| **Clear Dialog** | Voices buried under music/effects | Boosts center-channel dialogue (`+6 dB`) with smooth peak limiting. |
| **Max Dialog** | Whisper-quiet dialogue / noisy rooms | Maximum center-channel clarity (`+9 dB` + limiter). |
| **Night** | Late-night viewing | Reduces loud explosions while keeping speech clear — without harsh waveshaper distortion. |
| **Original (TV Stock) / Bit-Exact** | Music, concerts, stock TV sound | Unlocks DTS / TrueHD / FLAC in mathematically **24-bit bit-exact** bypass while leaving all Samsung TV sound modes, AI Sound+, AutoVolume, and EQ untouched. |

Additional live controls in the Web UI:
- **Keep Samsung Standard TV Modes (Pure Unlock Only)** checkbox — one-click live toggle that unlocks DTS / DTS-HD MA / DTS:X / TrueHD / FLAC in 24-bit bit-exact bypass while leaving all Samsung TV sound modes, AI Sound+, AutoVolume, and EQ 100% untouched (disables custom Audio Bridge presets & AC-3/E-AC-3 SW dialog boost).
- **Extra Dialog `+3 dB`** quick boost toggle on top of the active preset.
- **Fine DSP Sliders**: TV Parity Gain, Dialog Boost, Limiter toggle.
- **Output Mode**: `Auto Multichannel` *(default)* or `Stereo 2.0 Downmix` (ideal for standard ARC or Optical outputs limited to 2.0 PCM).

### 3. Smart Output Detection & RAM-Only TV Speaker DSP Guard
- **Built-in TV Speakers**: Automatically engages a **RAM-only TV Speaker DSP Guard** so Samsung's built-in Amplify / Adaptive Sound+ never double-processes your audio:
  - **Zero flash writes**: never modifies `/opt/dbspace/.avoc.db`; always restores your exact saved TV sound settings on stop or power cycle.
  - **Pre-Roll Activation**: engages presets before unmute on fresh streams and trailers (no sudden loud startup bursts).
  - **Safety Interlocks**: enforces an `AI + 3D` safety interlock, automatically disengages in **Game Mode** and **Standby** (stays active in **Picture Off**), and heals ALSA/AVOC state desyncs automatically.
- **External Audio (`eARC`, `ARC`, `Optical`, `Bluetooth`, `Q-Symphony`, `Wi-Fi`)**:
  - Automatically detects the active output and displays it in Control Center & Web UI.
  - **Standard Bitstream Pass-Through (`AC-3` / `E-AC-3` / `DD+ Atmos`)**: Preserved untouched — TV DSP Guard and software AC-3/E-AC-3 routing step aside automatically, and Control Center displays `Pass-Through · Bitstream`.
  - **Lossless Audio over eARC (`TrueHD` / `DTS-HD MA` / `DTS:X` / `FLAC`)**: Internal TV apps deliver lossless 24-bit 48 kHz **5.1 / 7.1 multichannel LPCM (`MCH PCM`)** with automatic **`eARC Bit-Exact`** (`0 dB`) bypass and read-only `MCH PCM` channel telemetry on 2026 S95H eARC firmware.
  - **Experimental Opt-In Hardware 3D Spatial Audio (`hwSpatialMode`, default OFF)**: On PontusM ARMv7 Samsung TVs (fail-closed on other SoCs / `aarch64`), adds opt-in, 100% RAM-only **V2b HW Dolby MS12 Atmos** (`v2b-atmos`, native realtime TrueHD Atmos decoding on TV speakers — verified live on S90C), **V14 eARC Raw HBR Bit-Exact** (`v14-hbr`, raw TrueHD Atmos / DTS-HD MA / DTS:X HBR bitstream from internal TV apps straight to eARC soundbar/AVR), and **V14+V3 eARC 5.1.2 LPCM** (`v14-pcm512`, `CA=0x2F`), with `earc_state == 7` fail-closed gating and automatic fallback to Layer 0A.
  - **Experimental Opt-In External HDMI-IN → eARC Bitstream Passthrough (default OFF)**: On direct-SoC ARMv7 Samsung TVs (`PontusM`, `RheaL`, `RheaM`; One Connect Box and `aarch64` models fail closed safely), adds an opt-in, 100% RAM-only HDMI-IN → eARC bitstream passthrough engine for **DTS**, **DTS-HD MA**, **DTS:X**, and **Dolby TrueHD / Atmos** from external HDMI 1–4 players, with dynamic on-device kernel symbol discovery, universal HDMI 2.0 (`0x733F`) + HDMI 2.1 (`2.1FS` / `0x7340`) CTA-861 EDID injection, automatic coordination with internal TV apps, and 1:1 rollback on disable or stop.
  - **Standard ARC (non-eARC) & Optical**: Hardware-limited to `2.0 PCM` — use **`Stereo 2.0 Downmix`** in the Web UI.
  - **Samsung Q-Symphony (`HDMI`, `Optical`, `Wi-Fi`)**:
    - Automatically detects all three Q-Symphony transports (`symphony`, `optical-symphony`, `wifi-symphony`, including `wifi symphony tv enable`) and exposes strictly **read-only** Q-Symphony telemetry (mode, stereo mode, TV `main out delay` vs S/PDIF delay, DSP version, soundbar info) in `status.json`, `GET /plugins/audio-bridge`, and the Web UI (**Q-Symphony** row, hidden when inactive).
    - **`Bit-Exact` vs `Keep DSP`**: `Bit-Exact` *(default)* keeps `0 dB` 24-bit bypass; switching **eARC / Q-Symphony / External DSP** to `Keep DSP` applies upstream discrete Center-channel Dialog Boost & Limiter inside `muse-server` **before** Samsung's Q-Symphony splitter — keeping TV speakers and soundbar 100% phase/time-aligned with zero `TvDspGuard` overrides and zero writes to Samsung Q-Symphony ALSA/AVOC controls.
    - **AC-3 Dialog Boost Parity**: Wired eARC Q-Symphony (`symphony` with `earcOn`, excluding Soundframe `17`) supports opt-in software AC-3 Dialog Boost when `Keep DSP` is selected (matching plain `earc`), while `optical-symphony`, `wifi-symphony`, ARC-only, and Soundframe `17` keep AC-3 on stock HW so 5.1 Dolby Digital is never downgraded to 2.0 PCM.
  - **`eARC / Q-Symphony / External DSP` Mode**: `Bit-Exact` *(default — bypasses TV calibration on soundbars/AVRs/Q-Symphony)*, `Keep DSP` *(keeps upstream Dialog/Limiter without TV speaker gain)*, or `Force SW DSP`.

### 4. Smooth High-Bitrate 4K HDR10+ Remux Playback
- **Full 64 MB Forward HTTP Read-Ahead**: Raises internal streaming queue limits to `64 MB` forward read-ahead (auto-capped to `32 MB` on memory-constrained TVs), eliminating read-ahead stalls and TCP zero-window pauses on 90–130 Mbps 4K remuxes.
- **Real-Time HTTP Streaming Thread Priority**: Elevates HTTP streaming threads above demuxer priority (with `nice -10` fallback) to prevent scheduler starvation during bitrate spikes.
- **60 ms Audio Cushion Without Frame Drops**: Defaults to a `60 ms` audio pre-buffer cushion while keeping unlimited late-frame tolerance so brief network jitter never causes audio dropouts.
- **Multi-Track Channel Guard**: Prevents secondary audio tracks from overwriting the active stream's channel count during playback setup.

### 5. App Routing, Cross-Tizen Support & 100% Reversibility
- **HTTP App Routing (`routeHttpToMuse`, default ON)**: Reversible RAM bind-mount that routes HTTP streaming apps through the native media engine (unmounted cleanly on stop).
- **Optional WRT Device Profile (`wrtDeviceProfile`, default OFF)**: Optional reversible override for web apps that hide lossless tracks behind device capability checks.
- **Single Cross-Tizen Binary (`Tizen 6.0–10.0+`)**: Targets `.NET Core 3.1` with automatic major-version roll-forward, running on `.NET Core 3.1`, `.NET 6`, and newer Tizen runtimes with near-zero idle CPU (`0.0%`).
- **Fail-Safe Dynamic Discovery & Atomic 1:1 Rollback**: Uses a semantic ARMv7 Thumb-2 discovery engine to verify every required instruction, stack offset, and zero-cave before patching, applies memory updates atomically with a persistent rollback manifest, and restores every patched byte 1:1 on stop, crash, or restart (`< 4 s` shutdown budget). On unrecognized or incompatible firmware or `aarch64` TVs, it fails closed into safe **`TV DSP-Only`** mode so playback never crashes.

---

## Installation & Quick Start

1. Download **`audio-bridge-1.5.10-beta.vplugin`** from [Releases](https://github.com/swiezaczek/vetro-audio-bridge/releases/tag/v1.5.10-beta).
2. Open **Vetro Dashboard** (`http://<TV-IP>:8099/`) → **Vetro Shards** → **Install from file** and select the `.vplugin` bundle.
3. Enable **Lossless Audio Bridge**.
4. Use the **Audio Bridge** card in Vetro **Control Center** for 1-click preset switching, or open the **Audio Bridge** tab in Vetro Dashboard for full controls, live telemetry, and diagnostics.

---

## Help Us Support Your TV! (Testing on Other Tizen Versions & Models)

The core Layer-0A engine (`v1.5.10-beta` baseline) is **verified live end-to-end on Samsung `QE65S90CATXXH` (2023 Tizen 9, `armv7l` — including opt-in `V2b` HW Dolby MS12 TrueHD Atmos live playback & cableless `V14`/`V3` silicon loopback) and Samsung S95H / RoseM (`T-RSMFDEUC-0090`, 2026 Tizen 9, `armv7l` + HW-Q995GH over eARC), and offline-verified 37/37 PASS (Tier-2 Compact single-page `HDR` + `sdp_alsa.ko`) on 2024 Samsung S85D (`T-PTMDAKUC-0090`, Tizen 9 `armv7l`)**; the opt-in HDMI-IN eARC passthrough engine is **verified live end-to-end on NA Samsung S90C (`T-PTMCAKUC-0090`, HW-Q990C + PS5 Pro: Dolby TrueHD 7.1, DD+ Atmos, DTS-HD MA 7.1, DTS:X 7.1.4) and offline-verified (`VERDICT: PASS`) on both EU and NA S90C firmware dumps**, and engineered to adapt dynamically across **Tizen `6.0–10.0+`** and other Samsung TV/monitor families (QLED, Neo QLED, OLED, Crystal UHD, The Frame, Smart Monitors, `armv7l` & `aarch64`).

If you test `v1.5.10-beta` on **any other Tizen version, firmware build, or TV model**, your feedback directly helps us unlock full native support for your TV!

### Step 1 (10 seconds — needed from EVERY tester)
1. Open **Vetro Dashboard → Vetro Shards → Audio Bridge** and scroll to **Cross-Tizen Support & Diagnostics**.
2. Click **`Export Fingerprint`** → **`Copy`** (includes a ready-to-paste GitHub Issue template with your single-line fingerprint, e.g. `arch=armv7l;muse=armv7l;mode=...;tizen=...;alsa=hw:0;avoc=1;earc=1;...;codecs=thd:1,dca:1,ac3:1,eac3:1`).
3. Open a [GitHub Issue](https://github.com/swiezaczek/vetro-audio-bridge/issues) with:
   - **Your Exported Fingerprint**
   - **TV Model & Year** (e.g., `QN90B 2022`, `S95D 2024`, `CU8000 2023`, `M8 Smart Monitor`)
   - **Audio Setup** (TV speakers / eARC soundbar or AVR / Samsung Q-Symphony / standard ARC / Optical / Bluetooth)
   - **What happened**: Did `TrueHD` / `DTS-HD MA` / `DTS:X` play? Did live preset switching & Control Center work? Or did the Shard enter `tv-dsp-only` / `ota-blocked`?
   - **If using an eARC soundbar / AVR or Samsung Q-Symphony**: Please also report whether lossless `5.1 / 7.1 MCH PCM` plays cleanly with Samsung TV's *Digital Output Audio Format* set to **`Pass-Through`** vs **`Auto`**, and for Q-Symphony (`Issue #3`) click **`Collect Diagnostics`** in the Web UI so we receive the read-only `=== Q-SYMPHONY ===` ALSA + Buxton/vconf dump (our test TV uses built-in speakers only, so physical eARC/Q-Symphony feedback is especially valuable!).

### Step 2 (1-Click — ONLY if your TV enters `tv-dsp-only` or `ota-blocked`)
If your TV runs an unrecognized firmware build, older Tizen (`6.0/6.5/7.0/8.0`), **Tizen 10**, or **`aarch64` (64-bit)**, the Shard intentionally stays in safe **`tv-dsp-only`** mode rather than guessing memory addresses (and highlights the **Cross-Tizen Support & Diagnostics** card in the Web UI).

1. Click **`Collect Diagnostics`** in the **Cross-Tizen Support & Diagnostics** card (100% read-only, zero personal data).
2. Click **`Copy`** (or open the shown `diagnostics/report.txt` URL in a new browser tab to download `audio-bridge-diagnostics.txt`) and attach it to your GitHub Issue.

<details>
<summary>Manual SSH fallback (if you prefer running the read-only probe over SSH)</summary>

```sh
uname -m
cat /etc/tizen-release
grep '^MemTotal:' /proc/meminfo 2>/dev/null
systemctl cat muse-server.service 2>/dev/null | grep -iE 'ExecStart|Memory|User|Smack'
MPID=$(pidof muse-server 2>/dev/null | awk '{print $1}'); [ -n "$MPID" ] && grep -E 'libmmfplayer|libgstffmpeg|libgstmmpcmsink|libavcodec|libgstreamer' /proc/$MPID/maps 2>/dev/null
ls -la /usr/share/dotnet/shared/Microsoft.NETCore.App/ /etc/mmfw_player.ini /hal/etc/multimedia/mmfw_player.ini /opt/usr/apps/multimedia/models/plusplayer_whitelist_conf.ini /etc/multimedia/models/plusplayer_whitelist_conf.ini /etc/plusplayer_whitelist_conf.ini /usr/etc/plusplayer_whitelist_conf.ini /etc/multimedia/plusplayer_whitelist_conf.ini /hal/etc/multimedia/plusplayer_whitelist_conf.ini /usr/share/wrt/app/src/runtime.js 2>/dev/null
sha256sum /usr/lib*/libmmfplayer.so.0.* /usr/lib*/gstreamer-1.0/libgstffmpeg.so /usr/lib*/gstreamer-1.0/libgstmmpcmsink.so 2>/dev/null
gst-inspect-1.0 2>/dev/null | grep -iE 'ffdec_(truehd|dca|ac3|eac3)|avdec_(truehd|dca|ac3|eac3)|mmpcm|mmpure|alsasink|rglimiter|audioconvert'
cat /proc/asound/cards 2>/dev/null
for c in 0 1 2 3; do amixer -c $c controls 2>/dev/null | grep -iE 'main out|earc|arc|spdif|pass through|dnse|dec0|dec1|speaker|symphony|atmos|sound mode' | sed "s/^/c$c: /"; done
vconftool get file/private/sound/feature/SpeakerSelection 2>/dev/null || buxton2ctl get system file/private/sound/feature/SpeakerSelection 2>/dev/null
busctl introspect org.tizen.tv.avoc /org/tizen/tv/avoc 2>/dev/null | grep -E 'SoundMode|AutoVolume|AiAudio|7band|Earc|GameMode|Nordig'
```

</details>

*(For `aarch64` models, sharing the fingerprint + diagnostics report tells us which codecs, GStreamer plugins, ALSA controls, and AVOC APIs your model ships with so we can build verified 64-bit support.)*

### Step 3 (1-Click Optional — Fast-Track Native Unlock for Your Firmware / Model)
If your TV entered **`tv-dsp-only`** or **`ota-blocked`** (for example, newer SoCs like **RoseM / S95H**, older Tizen `6.0–8.0`, **Tizen 10**, or **`aarch64`**) and you want us to add verified native lossless unlock for your exact firmware without guessing memory offsets:

1. In the **Cross-Tizen Support & Diagnostics** card, click **`Package Firmware Libraries (.tar.gz)`** (optionally check **`Include sdp_alsa.ko (eARC R&D, +3–5 MB)`** if you want to help with future Dolby TrueHD Atmos `MAT 2.0` eARC bitstream research).
2. Open the shown download URL in a new browser tab (or paste the ready-to-run `curl` command on your PC) to download `tizen-audio-bins.tar.gz` (~1–15 MB of stock read-only libraries + config files, zero personal data).
3. Attach `tizen-audio-bins.tar.gz` (or a download link) to your GitHub Issue alongside your **`Export Fingerprint`**.

<details>
<summary>Manual SSH fallback (if you prefer packaging via SSH)</summary>

```sh
FILES=""
for f in \
  /usr/lib*/libmmfplayer.so.0.* \
  /usr/lib*/gstreamer-1.0/libgstffmpeg.so \
  /usr/lib*/gstreamer-1.0/libgstmmpcmsink.so \
  /etc/mmfw_player.ini \
  /hal/etc/multimedia/mmfw_player.ini \
  /opt/usr/apps/multimedia/models/plusplayer_whitelist_conf.ini \
  /etc/multimedia/models/plusplayer_whitelist_conf.ini \
  /etc/plusplayer_whitelist_conf.ini \
  /usr/etc/plusplayer_whitelist_conf.ini \
  /etc/multimedia/plusplayer_whitelist_conf.ini \
  /hal/etc/multimedia/plusplayer_whitelist_conf.ini \
  /usr/share/wrt/app/src/runtime.js; do
  [ -f "$f" ] && FILES="$FILES $f"
done
tar -czf /tmp/tizen-audio-bins.tar.gz $FILES
ls -lh /tmp/tizen-audio-bins.tar.gz
```

</details>

---

## Build & Verify (Developers)

```powershell
node pack.cjs
node test.cjs
```
