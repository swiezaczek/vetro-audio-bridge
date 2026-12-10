# Changelog

All notable changes to `vetro-audio-bridge` are documented in this file.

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
