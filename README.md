# Lossless Audio Bridge (`vetro-audio-bridge`)

System-wide Vetro plugin (**`v1.5.0-beta.1`**) for Samsung Tizen TVs that unlocks native lossless and cinema audio decoding directly in the TV's media engine via 100% reversible in-memory patching, with **instant live DSP switching**, **broad Tizen compatibility**, and **smooth high-bitrate 4K HDR10+ remux playback**.

*(The legacy standalone `v0.2.0-beta.2` engine is preserved on branches `legacy/dec1-0.2.0` and `beta`.)*

## Supported Audio Formats

- **System-Wide Lossless & Cinema Audio**: Unlocks **DTS**, **DTS-HD MA (XLL)**, **DTS:X**, **Dolby TrueHD**, and **Hi-Res FLAC** directly on the TV without external transcoding.
- **Optional Software AC-3 / E-AC-3 Dialog Boost**: Routes AC-3 and E-AC-3 through the live DSP path when enabled so dialog enhancement and TV speaker presets apply consistently.
- **Automatic Channel Layout Padding**: Pads `3.0 / 4.0 / 5.0 -> 5.1` (zero-LFE) with live channel tracking so non-standard layouts play cleanly without missing channels.

## Broad Tizen Compatibility & Diagnostics (New in 1.5.0)

- **Single Cross-Tizen Binary**: Targets `.NET Core 3.1` with automatic major-version roll-forward, running cleanly across `.NET Core 3.1`, `.NET 6`, and newer Tizen runtimes.
- **Automatic Binary & Codec Inspection**: Inspects system media libraries (`ELF32`/`ELF64`) and available `libavcodec` decoders (`TrueHD`, `DCA`, `DCA-XLL`, `AC-3`, `E-AC-3`) dynamically across `armv7l` and `aarch64`.
- **Safe Automatic Fallback & UI Diagnostics**: Automatically falls back to TV DSP-only mode on unsupported firmware, adds an **Export Fingerprint** button in the UI for cross-model diagnostics, and automatically caps HTTP ring buffers to `32 MiB` on memory-constrained TVs.

## Smooth High-Bitrate 4K HDR10+ Remux Playback (New in 1.5.0)

- **Full 64 MB Forward HTTP Read-Ahead**: Raises internal streaming queue limits to a full `64 MB` forward read-ahead buffer, eliminating read-ahead stalls and TCP zero-window pauses on 90–130 Mbps remuxes.
- **Real-Time HTTP Streaming Thread Priority**: Elevates HTTP streaming threads above demuxer priority (with `nice -10` fallback) to prevent scheduler starvation during heavy bitrate spikes.
- **60 ms Audio Output Cushion Without Frame Drops**: Defaults to a `60 ms` pre-buffer cushion while keeping unlimited late-frame tolerance so brief jitter never triggers audio dropouts.
- **Accurate Multi-Track Channel Detection**: Prevents secondary audio tracks from overwriting the active stream's channel count during playback setup.

## Instant Live DSP Switching (0 ms)

- **Zero Playback Interruption**: Switch **Cinema** (7 tuned styles: `spatial-ai`, `spatial-smooth`, `living-room`, `3d-surround`, `amplify-3d`, `pure`, `original`), **Clear Dialog**, **Night**, **Bit-Exact** (mathematically 24-bit exact), **Extra Dialog +3 dB**, **Gain**, **Dialog Boost**, **Limiter**, and **Auto Multichannel <-> Stereo 2.0** live mid-stream without restarting playback.

## Fast Native TV Speaker DSP Guard & Low CPU Overhead

- **Direct In-Process ALSA & System D-Bus**: Eliminates shell subprocess lag under playback load and cuts kernel ALSA control writes by 10x.
- **Pre-Roll Arming & Safety Interlocks**: Engages active presets before unmute on fresh streams and trailers (preventing loud startup bursts), enforces an `AI + 3D` safety interlock, automatically recovers from state desyncs, and keeps idle daemon CPU usage near zero.

## 100% Reversible & Fail-Safe Operation

- **RAM-Only Patching**: Zero writes to read-only TV partitions and zero system binary replacements.
- **Strict Firmware Verification & Atomic Rollback**: Verifies exact on-disk SHA-256 checksums before patching, applies memory updates atomically, and restores every byte 1:1 on stop, crash, or restart with a fast `<4 s` shutdown budget and reversible HTTP routing.

## Build & Verify

```powershell
node pack.cjs
node test.cjs
```
