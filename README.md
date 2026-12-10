# Lossless Audio Bridge (`vetro-audio-bridge`)

System-wide Layer 0A Vetro Shard (`v1.1.0-beta.1`) for Samsung Tizen 9 (`QE65S90CATXXH`, `armv7l`, `SELP_ENABLE=20227876`) that unlocks native `muse-server` (`libmmfplayer.so.0.0.0` + `libgstffmpeg.so` + `mmpcmsink` on `DEC1` `Card 2, Device 7`) via 100% reversible private RAM COW (`pwrite64(/proc/<pid>/mem)`), with **Tier 1 + Option 2a live mid-stream DSP updates**.

*(The legacy standalone DEC1 engine `v0.2.0-beta.2` is preserved on local branch `legacy/dec1-0.2.0` and `beta`.)*

## Highlights

- **Tier 1 + Option 2a Live DSP Updates (0 ms, zero pipeline rebuild)**:
  - Always instantiates the 4 `0-xref` DSP slots (`8: vab-vol`, `17: vab-lim`, `15: vab-conv2` with explicit `dithering=0`, `16: vab-caps-s24`), so **Bit-Exact** (`volume=1.0`, `rglimiter.enabled=false`, `mix-matrix=<>`) is mathematically 24-bit exact (`S24LE -> F32LE -> S24LE`).
  - Attaches a Thumb-2 `GST_PAD_PROBE_TYPE_BUFFER` probe (`CodeProbe` @ `0x139c78`) inside `libmmfplayer.so.0.0.0`'s own `0-xref` cave using a 3-step `hdrSeq` seqlock (`dmb ish`, odd-skip, `s1 != s2` retry) so **Cinema / Clear Dialog / Night / Bit-Exact**, **Extra Dialog +3 dB**, **Gain**, **Dialog Boost**, **Limiter**, and **Auto MCH <-> Stereo 2.0 Downmix** switch live mid-stream with zero `gst_element_set_state(NULL)` and zero caps/event leaks.
- **Zero RO Writes & Zero `muse-server` Bind Mounts**:
  - Hooks `mm_player_ini_load` (`file+0x58e8a`) in RAM (`CodeIni`) to route `name_of_pcmaudiosink -> mmpcmsink` and tune VOD HTTP buffering (`httpMaxRingBufferBytes`, `httpBufferingTimeSec`) + `fastRenderingMs` (next stream start).
  - Reversible RAM bind-mount for `plusplayer_whitelist_conf.ini` (`routeHttpToMuse`, default ON) and optional WRT 28.1.0 `DeviceProfile` CDP hook (`wrtDeviceProfile`, default OFF).
- **Fail-Closed OTA & Teardown Safety**:
  - Verifies exact on-disk SHA-256 of `libmmfplayer.so.0.0.0`, `libgstffmpeg.so`, `libgstomx.so`, and `libgstmmpcmsink.so` before touching `/proc/<pid>/mem`.
  - Restores stock bytes 1:1 from disk and restores AVOC TV Speaker DSP Guard (`save_type=0` RAM-only) on `SIGTERM`, parent exit, `ExecStopPost`, `POST /restore`, or Shard `stop()`.
- **Zero-Fork Native TV Speaker DSP Guard & Pre-Roll Arming**:
  - Uses in-process `libasound.so.2` (`NativeAlsa.cs` + `AlsaEventMonitor`) and non-variadic `libsystemd.so.0` `sd_bus` (`NativeAvoc.cs`, with shell fallback) to eliminate subprocess fork stalls under playback startup load, plus `PreRollWindowMs = 3000` muted `DEC0` pre-roll arming so trailers/PlusPlayer engage `Night`/`Dialog`/`Cinema` before unmute.
  - Includes ALSA-vs-AVOC desync bounce-healing (`bounceSm`/`bounceAv`), `+600 ms` stream-open settle recheck, 20-entry `tvDspGuardEvents` diagnostics in `status.json`, and read-only `--bench-native` CLI benchmarking.

## Build & Verify

```powershell
node pack.cjs
node test.cjs
```
