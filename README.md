# Lossless Audio Bridge (`vetro-audio-bridge`)

System-wide Layer 0A Vetro Shard (**`v1.5.0-beta.1`**) for Samsung Tizen TVs (verified on Tizen 9 `QE65S90CATXXH`, `armv7l`, `SELP_ENABLE=20227876`) that unlocks native `muse-server` (`libmmfplayer.so` + `libgstffmpeg.so` + `mmpcmsink` on `DEC1`) via 100% reversible private RAM COW (`pwrite64(/proc/<pid>/mem)`), with **Tier 1 + Option 2a live mid-stream DSP updates**, **Cross-Tizen Breakthrough B inspection**, and **zero-stutter 4K HDR10+ remux streaming**.

*(The legacy standalone DEC1 engine `v0.2.0-beta.2` is preserved on branches `legacy/dec1-0.2.0` and `beta`.)*

## Supported Formats & Core Engine

- **System-Wide Lossless & Cinema Audio Unlock**: Unlocks **DTS**, **DTS-HD MA XLL**, **DTS:X**, **Dolby TrueHD**, and **Hi-Res FLAC** directly inside Samsung's native `muse-server` pipeline (`mmpcmsink` on `DEC1`, `Card 2, Device 7`) — works across apps without external transcoding.
- **Optional SW AC-3 / E-AC-3 Dialog Boost**: Routes AC-3 / E-AC-3 through the software DSP path when enabled so dialog boost and TV speaker presets apply consistently.
- **Channel Layout Padding**: Automatically pads `3.0 / 4.0 / 5.0 -> 5.1` (zero-LFE) with live `swChannels` tracking so non-standard layouts play cleanly without channel drops.
- **100% Reversible RAM-Only Patching**: Zero writes to read-only rootfs and zero `muse-server` binary bind-mounts.

## Cross-Tizen & Breakthrough B Foundation (New in 1.5.0)

- **Single-Binary Cross-Tizen Runtime**: Helper targets `.NET Core 3.1` with `RollForward=Major` (`Compat.cs` shims), running cleanly across `.NET Core 3.1`, `.NET 6`, and newer Tizen runtimes.
- **Dynamic ELF32/ELF64 & Memory Inspection (`ElfInspector.cs`)**: Dynamically parses `PT_LOAD`, `PT_DYNAMIC`, `SHT_DYNSYM`, `DT_NEEDED`, `/proc/<pid>/maps` (including coalesced BSS VMAs), and probes `libavcodec` (`TrueHD`, `DCA`, `DCA-XLL`, `AC-3`, `E-AC-3`) across `armv7l` and `aarch64`.
- **Automatic Capability & Mode Selection (`Capabilities.cs`)**: Selects the safest supported engine mode (`breakthrough-b` -> `legacy-layer0a` -> fail-closed `tv-dsp-only`) and exposes **Export Fingerprint** right in the Audio Bridge UI for cross-model diagnostics.
- **Memory-Aware Ring Buffer Capping**: Automatically caps `httpMaxRingBufferBytes` to `32 MiB` on constrained devices (`cgroup <= 320 MiB` or `MemTotal < 2.5 GiB`).

## High-Bitrate 4K HDR10+ Remux Stability (New in 1.5.0)

- **Full 64 MB `queue2` Forward Read-Ahead**: `CodeIni` patches both `http_max_ring_buffer_size` (`+0x2668`) and `http_max_size_bytes` (`+0x2678`), and 6 hardcoded `5 MB` / `15 MB` caps in `libmmfplayer.so` are raised to `64 MB`, eliminating `TCPToZeroWindowAdv` (`rwnd=0`) read-ahead stalls on 90–130 Mbps remuxes.
- **Real-Time HTTP Streaming Thread Priority**: `OutputDetector.BoostHttpStreamingThreads()` promotes `mmhttpsrc_task` and `http_streaming_` to `SCHED_RR rtprio 36` (above `ffdemux_matrosk` / `multiqueue-src` at `rtprio 35`, with `nice -10` fallback), preventing CFS starvation during bitrate spikes.
- **60 ms `DEC0` Audio Cushion Without Frame Drops**: `fastRenderingMs` defaults to `60 ms` (`ts-offset = -60 ms`), while all 3 `gst_base_sink_set_max_lateness` calls in `libgstmmpcmsink.so` are NOPped to preserve stock unlimited `max-lateness = -1`.
- **Multi-Track `swChannels` Guard**: NOPped the build-time `*swChPtr` store in `Code3BHelper` so secondary audio tracks never overwrite the active stream's channel count.

## Tier 1 + Option 2a Live Mid-Stream DSP (0 ms)

- **Zero Pipeline Rebuild**: Always instantiates the 4 `0-xref` DSP slots (`8: vab-vol`, `17: vab-lim`, `15: vab-conv2` with explicit `dithering=0`, `16: vab-caps-s24`), keeping **Bit-Exact** (`volume=1.0`, `rglimiter.enabled=false`, `mix-matrix=<>`) mathematically 24-bit exact (`S24LE -> F32LE -> S24LE`).
- **Lock-Free Live Parameter Updates**: Uses a Thumb-2 `GST_PAD_PROBE_TYPE_BUFFER` probe (`CodeProbe` @ `0x139c78`) with a 3-step `hdrSeq` seqlock (`dmb ish`, odd-skip, `s1 != s2` retry) so **Cinema** (7 calibrated styles: `spatial-ai`, `spatial-smooth`, `living-room`, `3d-surround`, `amplify-3d`, `pure`, `original`), **Clear Dialog**, **Night**, **Bit-Exact**, **Extra Dialog +3 dB**, **Gain**, **Dialog Boost**, **Limiter**, and **Auto MCH <-> Stereo 2.0 Downmix** switch instantaneously mid-stream.

## Zero-Fork Native TV Speaker DSP Guard & Low-CPU Daemon

- **In-Process ALSA & AVOC D-Bus**: Uses native `libasound.so.2` (`NativeAlsa.cs` with cached `numid`s + `AlsaEventMonitor` + `AlsaWakeCoalescer`, cutting kernel `[ALSA-CTRL]` writes 10x) and non-variadic `libsystemd.so.0` `sd_bus` (`NativeAvoc.cs`, with automatic shell fallback) to eliminate subprocess fork stalls.
- **Pre-Roll Arming & Safety Interlocks**: Muted `DEC0` pre-roll arming (`PreRollWindowMs = 3000`) engages presets before unmute on trailers/PlusPlayer; includes an `AI + 3D` hard safety interlock, ALSA-vs-AVOC desync bounce-healing (`bounceSm`/`bounceAv`), `+600 ms` settle recheck, 20-entry `tvDspGuardEvents` telemetry in `status.json`, and `--bench-native` CLI diagnostics.
- **Ultra-Low Idle CPU**: O(1) sink FD checks, streaming `File.ReadLines` on `/proc/<pid>/maps`, and a 5 s fallback gate in `mmpcm-watch` when `inotify` is active (`0.0%` idle CPU).

## Atomic Patching, Crash Safety & Teardown

- **`SIGSTOP`-Bracketed Patching & `applied-plan.json` Rollback**: Suspends `muse-server` briefly during `/proc/<pid>/mem` writes and records a persistent rollback manifest so every patched byte is restored 1:1 on `SIGTERM`, parent exit, `ExecStopPost`, `POST /restore`, or Shard `stop()`.
- **Fail-Closed OTA Verification**: Verifies exact on-disk SHA-256 of `libmmfplayer.so.0.0.0`, `libgstffmpeg.so`, `libgstomx.so`, and `libgstmmpcmsink.so` before patching.
- **Hardened Lifecycle**: `<4 s` `stop()` budget, `>=45 s` `parent.pid` grace period with PID-reuse adoption, PID-1 mount-namespace RAM bind-mount for `plusplayer_whitelist_conf.ini` (`routeHttpToMuse`, default ON), and optional WRT 28.1.0 `DeviceProfile` CDP hook (`wrtDeviceProfile`, default OFF).

## Build & Verify

```powershell
node pack.cjs
node test.cjs
```
