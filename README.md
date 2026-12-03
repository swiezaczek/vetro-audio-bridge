# Lossless Audio Bridge (`vetro-audio-bridge`)

A Vetro Shard for Samsung Tizen 9 TVs (`armv7l`, `DEC1` MCH PCM sink) that decodes **DTS / DTS-HD MA XLL**, **DTS:X**, **Dolby TrueHD / MLP**, and **hi-res FLAC / PCM (>48 kHz)** via Samsung's signed system libraries (`libavformat.so.60`, `libavcodec.so.55`/`.60`, `libswresample.so.4`, `libppi-mm-audioout.so`) with zero bundled `.so` binaries and zero SELP bypasses.

**Requires [NuvioTVSmart-by-Swiezaczek (`build/samsung-vetro`)](https://github.com/swiezaczek/NuvioTVSmart-by-Swiezaczek/tree/build/samsung-vetro).**

## Supported formats

- **DTS / DTS-HD High Resolution / DTS-HD Master Audio (XLL 48 & 96 kHz)**
- **DTS:X** (lossless bed)
- **Dolby TrueHD / MLP** (including 7.1 Atmos mixes, 48 & 96 kHz)
- **Hi-Res FLAC & LPCM** (`> 48 kHz`, resampled cleanly to 48 kHz 24-bit)

## Architecture & Reliability

- **Node ES5 Shard (`:8103`)**: Runs inside Vetro's Node host (`0.0.0.0:8103` self-only `lan` mode on Tizen 9+, or `127.0.0.1:8103` on Tizen <= 8). Enforces `address.isLocal(req.socket.remoteAddress, os.networkInterfaces())` + strict `Host` validation, returning `403` to any external LAN peer.
- **On-Demand `.NET 6` Helper (`systemd-run --unit=vetro-audio-bridge`)**: Starts lazily only when `/probe` or `/session/open` is requested (`0 MB` idle RAM), uses `DOTNET_EnableDiagnostics=0`, exits automatically after `idleTimeoutSec` (`60 s` default), and auto-retries transient cold-boot startup errors.
- **Hardware Sink & Resampling**: Opens `DEC1` (`Card 2, Device 7`) with a `12`-fragment (`~256 ms`, 5.1) / `10`-fragment (`~213 ms`, 7.1) hardware ring and `~149 ms` pre-start fill; resamples with FFmpeg `swr` Kaiser (`filter_size=32, phase_shift=10, cutoff=0.95`) + `swr_set_compensation()` A/V clock tracking, discarding inactive video/audio demux streams (`AVDISCARD_ALL`) for low CPU load.
- **Streaming & Resume Buffers**: `20 MB` paced async HTTP `Range` read-ahead ring (full speed below threshold, yielding Wi-Fi airtime above threshold) plus a `2 MB` RAM PCM history ring (`~1.8–2.4 s`, freed on stop) for instant pause/buffering resume without redundant HTTP seeks.
- **3-Layer ALSA Watchdog**: Restores TV audio routing (`numid=37 on`, `numid=40 0`) on stop, heartbeat timeout (`8.5 s` / `10 s`), `SIGTERM`/`SIGINT`, or `systemd` `ExecStopPost`.

## Controls

- **Vetro Dashboard (`Vetro Shards -> Audio Bridge`) & Control Center card**:
  - Enable / disable bridge, output mode (`auto-mch` / `stereo-downmix`), A/V sync offset (`-1000 .. +1000 ms`), and idle timeout.
  - **PCM Gain** (`-10 dB (Bit-Exact)` .. `0 dB (Standard)` .. `+10 dB`): channel-aware loudness normalization (`+6 dB` stereo, `+8 dB` 5.1, `+10 dB` 7.1 at `0 dB (Standard)` to match native AC-3/E-AC-3, or exact `>> 8` bit-exact at `-10 dB` when Nuvio Boost is `0`) with a `-1.0 dBFS` `tanh` soft limiter.

## Permissions & Network

- **Manifest permissions**: `["exec"]` (required for `amixer -c 0` DEC1 routing/restore and launching the transient `systemd-run` helper service).
- **Inbound**: Self-only HTTP API on port `8103` (`/health`, `/probe`, `/session/open`, `/session/play`, `/session/pause`, `/session/seek`, `/session/switch-track`, `/session/sync`, `/session/stop`, `/restore-alsa`, `/config`); external LAN callers receive `HTTP 403`.
- **Outbound**: Fetches HTTP/HTTPS media byte ranges (`Range: bytes=...`) strictly for the active playback URL passed by NuvioTVSmart.

## Install

### From a GitHub Release `.vplugin` (Developer mode)

1. Download `audio-bridge-<version>.vplugin` from the [GitHub Releases](https://github.com/swiezaczek/vetro-audio-bridge/releases) page.
2. Open the Vetro Dashboard (`http://<tv-ip>:8099/`) -> **Vetro Shards -> Install from a file or develop a Shard**.
3. Enable **Developer mode**, select the `.vplugin` file, and confirm.
4. Switch **Lossless Audio Bridge** on. [NuvioTVSmart-by-Swiezaczek (`build/samsung-vetro`)](https://github.com/swiezaczek/NuvioTVSmart-by-Swiezaczek/tree/build/samsung-vetro) discovers it automatically.

## Build & Verify

Requires `.NET 6 SDK` (`DOTNET_EXE` env override or `~/.dotnet/dotnet` / `dotnet` on `PATH`) and Vetro's `plugin-host.js` (`VETRO_PLUGIN_HOST` env override or `e:/VETRO/app/service/plugin-host.js`):

```powershell
node pack.cjs
node test.cjs
```

Outputs `dist/audio-bridge-0.1.0.vplugin` and validates strict ES5 syntax, packaging, IP/Host guards, ALSA parsing, HTTP routes, and daemon lifecycle.

## Uninstall

1. Switch **Lossless Audio Bridge** off in **Vetro Shards** (stops any running daemon, closes sockets, and restores ALSA routing).
2. Click **Remove** in **Vetro Shards** to delete the plugin directory and saved config.

## License

[MIT](LICENSE)
