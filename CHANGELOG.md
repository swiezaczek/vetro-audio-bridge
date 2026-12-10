# Changelog

All notable changes to `vetro-audio-bridge` are documented in this file.

## [1.5.0-beta.1] - 2026-12-10

### Added
- **Cross-Tizen `.NET Core 3.1` (`RollForward=Major`) & Breakthrough B Foundation**: Single-binary helper (`Compat.cs`) targeting `netcoreapp3.1` with forward compatibility on `.NET 6+`, paired with dynamic `ELF32`/`ELF64` & `/proc/<pid>/maps` inspection (`ElfInspector.cs`) and live `libavcodec` codec probing (`TrueHD`, `DCA`, `DCA-XLL`, `AC-3`, `E-AC-3`).
- **`DeviceCapabilities` Auto-Mode Selection & Export Fingerprint UI**: Automatically selects `breakthrough-b`, `legacy-layer0a`, or fail-closed `tv-dsp-only`, exposes an **Export Fingerprint** diagnostics button in the UI, and caps `httpMaxRingBufferBytes` to `32 MiB` on memory-constrained devices (`cgroup <= 320 MiB` or `MemTotal < 2.5 GiB`).
- **Atomic `SIGSTOP`-Bracketed Patching & Lifecycle Hardening**: Suspends `muse-server` during `/proc/<pid>/mem` writes with persistent `applied-plan.json` 1:1 rollback, enforces a `<4 s` `stop()` budget, adds `>=45 s` `parent.pid` grace + PID-reuse adoption, and stages `plusplayer_whitelist_conf.ini` via PID-1 mount namespace.

### Fixed
- **Full 64 MB `queue2` forward read-ahead for 4K HDR10+ Remuxes**: `CodeIni` now sets both `http_max_ring_buffer_size` (`+0x2668`) and `http_max_size_bytes` (`+0x2678`) to `HttpMaxRingBufferBytes`, and 6 hardcoded `libmmfplayer.so` `5 MB` / `15 MB` queue2 caps are raised to `64 MB`, eliminating `TCPToZeroWindowAdv` (`rwnd=0`) read-ahead stalls.
- **RT priority for HTTP streaming threads**: `OutputDetector.BoostHttpStreamingThreads()` promotes `mmhttpsrc_task` and `http_streaming_` to `SCHED_RR rtprio 36` (above `ffdemux_matrosk` / `multiqueue-src` at `rtprio 35`, with `nice -10` fallback), preventing CFS starvation during high-bitrate remux spikes.
- **60 ms `DEC0` audio cushion without dropping late frames**: `fastRenderingMs` now defaults to `60 ms` (`ts-offset = -60 ms`), while all 3 `gst_base_sink_set_max_lateness` call sites in `libgstmmpcmsink.so` are NOPped so stock unlimited `max-lateness = -1` is preserved.
- **Prevented secondary audio tracks from overwriting live `swChannels`**: NOPped the build-time `*swChPtr` store in `Code3BHelper` so only the active stream's probe updates `swChannels`.
- **Idle daemon & ALSA CPU optimizations**: Cached `NativeAlsa` `numid`s, added `AlsaWakeCoalescer` (10x fewer kernel `[ALSA-CTRL]` writes), O(1) sink FD checks, `File.ReadLines` on `/proc/<pid>/maps`, and a 5 s fallback gate in `mmpcm-watch` when `inotify` is active (`0.0%` idle CPU).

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
