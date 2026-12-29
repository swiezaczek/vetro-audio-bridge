'use strict';

function renderPage(version) {
    var safeVer = String(version || '1.5.10-beta').replace(/[^0-9A-Za-z._-]/g, '');
    return '<!DOCTYPE html>\n' +
        '<html lang="en">\n' +
        '<head>\n' +
        '<meta charset="utf-8">\n' +
        '<meta name="viewport" content="width=device-width,initial-scale=1">\n' +
        '<meta name="color-scheme" content="light dark">\n' +
        '<title>Lossless Audio Bridge</title>\n' +
        '<style>\n' +
        ':root{--bg:#0d131a;--card:#151e29;--border:#243242;--text:#e6edf5;--muted:#8fa2b8;--accent:#3b82f6;--ok:#22c55e;--warn:#f59e0b;--err:#ef4444}\n' +
        '@media (prefers-color-scheme:light){:root{--bg:#f4f6f9;--card:#ffffff;--border:#d8e0ea;--text:#131b24;--muted:#586b82;--accent:#2563eb;--ok:#15803d;--warn:#b45309;--err:#dc2626}}\n' +
        '*{box-sizing:border-box}body{margin:0;padding:18px;font:14px/1.45 system-ui,-apple-system,Segoe UI,Roboto,sans-serif;background:var(--bg);color:var(--text)}\n' +
        'h1{margin:0 0 4px;font-size:20px}p.sub{margin:0 0 16px;color:var(--muted)}\n' +
        '.grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(310px,1fr));gap:14px;margin-bottom:14px}\n' +
        '.card{background:var(--card);border:1px solid var(--border);border-radius:12px;padding:14px}\n' +
        '.card.highlight{border-color:var(--warn);box-shadow:0 0 0 1px var(--warn)}\n' +
        '.card h2{margin:0 0 10px;font-size:15px}\n' +
        '.diag-box{display:none;width:100%;margin-top:8px;min-height:96px;background:var(--bg);color:var(--text);border:1px solid var(--border);border-radius:8px;padding:8px;font:12px/1.4 ui-monospace,Consolas,monospace}\n' +
        '.url-row{display:none;align-items:center;gap:6px;margin-top:6px}\n' +
        '.url-row.show{display:flex}\n' +
        '.url-row input{flex:1;min-width:0;background:var(--bg);color:var(--text);border:1px solid var(--border);border-radius:8px;padding:6px 8px;font:12px/1.3 ui-monospace,Consolas,monospace}\n' +
        '.sep{margin:12px 0 4px;padding-top:10px;border-top:2px solid var(--border);font-size:12px;font-weight:700;text-transform:uppercase;letter-spacing:.05em;color:var(--muted)}\n' +
        '.row{display:flex;align-items:center;justify-content:space-between;gap:12px;padding:7px 0;border-top:1px solid var(--border)}\n' +
        '.row:first-of-type{border-top:0}.lbl{font-weight:500}.hint{font-size:12px;color:var(--muted)}\n' +
        '.chip{display:inline-block;padding:2px 8px;border-radius:999px;font-size:12px;font-weight:600;border:1px solid var(--border)}\n' +
        '.chip.ok{color:var(--ok);border-color:var(--ok)}.chip.warn{color:var(--warn);border-color:var(--warn)}.chip.err{color:var(--err);border-color:var(--err)}\n' +
        'select,input[type=number],input[type=range]{background:var(--bg);color:var(--text);border:1px solid var(--border);border-radius:8px;padding:5px 8px;font:inherit}\n' +
        'input[type=number]{width:84px;text-align:right}\n' +
        '.presets{display:flex;flex-wrap:wrap;gap:6px;margin-bottom:10px}\n' +
        '.preset-btn{background:var(--bg);color:var(--text);border:1px solid var(--border);border-radius:8px;padding:6px 10px;font:inherit;font-size:13px;font-weight:600;cursor:pointer}\n' +
        '.preset-btn.active{background:var(--accent);border-color:var(--accent);color:#fff}\n' +
        '.actions{display:flex;flex-wrap:wrap;gap:8px;margin-top:10px}\n' +
        'select:disabled,input:disabled{opacity:.45;cursor:default}\n' +
        '.row.dim{opacity:.55}\n' +
        'button{background:var(--card);color:var(--text);border:1px solid var(--border);border-radius:8px;padding:8px 12px;font:inherit;font-weight:600;cursor:pointer}\n' +
        'button.primary{background:var(--accent);border-color:var(--accent);color:#fff}\n' +
        'button:disabled{opacity:.5;cursor:default}\n' +
        'pre{margin:0;padding:10px;background:var(--bg);border:1px solid var(--border);border-radius:8px;max-height:190px;overflow:auto;font:12px/1.4 ui-monospace,Consolas,monospace;white-space:pre-wrap}\n' +
        '.banner{display:none;margin-bottom:14px;padding:10px 14px;border-radius:10px;border:1px solid var(--warn);background:rgba(245,158,11,0.12);color:var(--warn);font-size:13px;font-weight:500}\n' +
        '.banner.err{border-color:var(--err);background:rgba(239,68,68,0.12);color:var(--err)}\n' +
        '.banner.show{display:block}\n' +
        '#msg{margin-top:8px;font-size:13px;min-height:18px;color:var(--muted)}\n' +
        '</style>\n' +
        '</head>\n' +
        '<body>\n' +
        '<h1>Lossless Audio Bridge <span class="hint">v' + safeVer + '</span></h1>\n' +
        '<p class="sub">System-wide DTS, DTS-HD MA XLL, DTS:X, Dolby TrueHD &amp; Hi-Res FLAC via Layer 0A + RAM-only TV Speaker Cinema / Clear Dialog / Night modes for HW, PlusPlayer &amp; SW playback.</p>\n' +
        '<div id="warnSession" class="banner err" role="alert"></div>\n' +
        '<div id="warnLegacy" class="banner" role="alert">Legacy Conflict Warning: vetro-native-audio.service is active. Disable or remove native-audio so only Lossless Audio Bridge (audio-bridge) manages muse-server.</div>\n' +
        '<div class="grid">\n' +
        '  <div class="card">\n' +
        '    <h2>Engine &amp; Live Telemetry</h2>\n' +
        '    <div class="row"><span class="lbl">Layer 0A Engine</span><span id="stState" class="chip">Loading...</span></div>\n' +
        '    <div class="row"><span class="lbl">Device Capabilities</span><span id="stCaps" class="chip">-</span></div>\n' +
        '    <div class="row"><span class="lbl">muse-server PID</span><span id="stPid">-</span></div>\n' +
        '    <div class="row"><span class="lbl">Detected Output</span><span id="stOut">-</span></div>\n' +
        '    <div class="row"><span class="lbl">Active Path &amp; Codec</span><span id="stPath">-</span></div>\n' +
        '    <div class="row"><span class="lbl">eARC / S/PDIF Format</span><span id="stSpdif">-</span></div>\n' +
        '    <div id="rowSymphony" class="row" style="display:none"><span class="lbl">Q-Symphony</span><span id="stSymphony">-</span></div>\n' +
        '    <div class="row"><span class="lbl">TV DSP Guard &amp; 7-Band EQ</span><span id="stGuard" class="chip">-</span></div>\n' +
        '    <div class="row"><span class="lbl">Active Sound Processing</span><span id="stDsp">-</span></div>\n' +
        '    <div class="row"><span class="lbl">HTTP WebApp Routing</span><span id="stHttp">-</span></div>\n' +
        '    <div class="row"><span class="lbl">WRT 28.1.0 Profile Hook</span><span id="stWrt">-</span></div>\n' +
        '    <div class="row"><span class="lbl">HDMI-IN eARC Passthrough</span><span id="stHdmiPt" class="chip">off</span></div>\n' +
        '    <div class="row"><span class="lbl">Last Stock Verify</span><span id="stVerify" class="chip">-</span></div>\n' +
        '    <div class="actions">\n' +
        '      <button id="btnRefresh">Refresh</button>\n' +
        '      <button id="btnVerify">Verify Integrity</button>\n' +
        '      <button id="btnRestore">Restore Stock Now</button>\n' +
        '    </div>\n' +
        '    <div id="msg"></div>\n' +
        '  </div>\n' +
        '  <div class="card">\n' +
        '    <h2>Sound Modes &amp; Controls</h2>\n' +
        '    <div class="presets">\n' +
        '      <button id="btnPresetCinema" class="preset-btn">Cinema</button>\n' +
        '      <button id="btnPresetDialog" class="preset-btn">Clear Dialog</button>\n' +
        '      <button id="btnPresetMaxDialog" class="preset-btn">Max Dialog</button>\n' +
        '      <button id="btnPresetNight" class="preset-btn">Night</button>\n' +
        '      <button id="btnPresetOriginal" class="preset-btn">Original (TV Stock)</button>\n' +
        '    </div>\n' +
        '    <div id="modeHint" class="hint" style="margin-bottom:8px">Original (TV Stock) unlocks DTS / TrueHD / FLAC in 24-bit bit-exact bypass while leaving all Samsung TV sound modes, AI Sound+, AutoVolume, and EQ untouched.</div>\n' +
        '    <div id="rowKeepTvModes" class="row"><div><div class="lbl">Keep Samsung Standard TV Modes (Pure Unlock Only) <span class="chip ok">Live</span></div><div class="hint">Unlocks DTS / DTS-HD MA / DTS:X / TrueHD / FLAC in 24-bit bit-exact bypass and leaves all Samsung TV sound modes, AI Sound+, AutoVolume, and EQ 100% untouched (no custom Audio Bridge presets).</div></div><input type="checkbox" id="cfgKeepTvModes"></div>\n' +
        '    <div id="rowDialog" class="row"><div><div class="lbl">Dialog Boost (<span id="valDialog">0</span> dB) <span class="chip ok">Live</span></div><div class="hint">0..9 dB · Clear Dialog (6 dB) keeps Spatial AI=1 + vocal/treble filter on HW/2.0/4.0 (zero Atmos loss) and discrete +6 dB FC on SW 3.0–7.1; Max Dialog (9 dB) uses Speech Isolation C500 (AV=0, no collapse) on HW/2.0/4.0 and Spatial AI=1 +9 dB FC on SW 3.0–7.1</div></div><input type="range" id="cfgDialog" min="0" max="9" step="1"></div>\n' +
        '    <div id="rowLimiter" class="row"><div><div class="lbl">Soft Limiter (rglimiter) <span class="chip ok">Live</span></div><div class="hint">0 ms peak protection on SW streams (TV / eARC PCM / BT); Standby on HW &amp; PlusPlayer</div></div><input type="checkbox" id="cfgLimiter"></div>\n' +
        '    <div id="rowCinemaStyle" class="row"><div><div class="lbl">Cinema Style <span class="chip ok">Live</span></div><div class="hint">Spatial Cinema keeps full Original AI=1 spaciousness + Amplify (+6 dB SW parity); Smooth Spatial adds the vocal/treble filter; Cinema Loud uses AI=0 + DNSE 3D; Warm uses Open Cinema EQ; Pure uses flat Standard</div></div><select id="cfgCinemaStyle"><option value="spatial-ai">Spatial Cinema (AI=1, Recommended)</option><option value="spatial-smooth">Smooth Spatial (AI=1 + Vocal Filter)</option><option value="amplify-3d">Cinema Loud (AI=0 + 3D)</option><option value="living-room">Warm Cinema (Open Cinema EQ)</option><option value="3d-surround">3D Surround (SM=1 + 3D)</option><option value="pure">Pure (Flat Standard)</option></select></div>\n' +
        '    <div id="rowNightStyle" class="row"><div><div class="lbl">Night Style <span class="chip ok">Live</span></div><div class="hint">Night Deep uses SM=1 + AutoVolume AGC (AV=1) + Soft Night EQ for max bass cut &amp; late-night control; Night Spatial keeps full Amplify + AI=1 spatiality + AV=1 AGC + vocal/treble filter (smaller loudness gap); Night Gentle keeps AV=0 for matched loudness with Cinema/Dialog</div></div><select id="cfgNightStyle"><option value="deep">Night Deep (AV=1 AGC + Soft Night EQ, Recommended)</option><option value="spatial">Night Spatial (SM=5 + AI=1 + AV=1 + Vocal Filter)</option><option value="gentle">Night Gentle (Matched Loudness, AV=0)</option></select></div>\n' +
        '    <div id="rowNightVolGuard" class="row"><div><div class="lbl">Night Volume Guard <span class="chip ok">Live</span></div><div class="hint">Automatically steps TV Master Volume downward (TV speakers only, works during pause/idle, never raises 0) right before exiting Night Deep (AV=1) so switching to Cinema, Dialog, or Original never blasts</div></div><input type="checkbox" id="cfgNightVolGuard"></div>\n' +
        '    <div class="sep">Advanced &amp; Layer 0A Engine</div>\n' +
        '    <div class="row"><div><div class="lbl">Enable Layer 0A Engine (TV Apps)</div><div class="hint">Controls internal TV apps (muse-server, DTS/TrueHD unlock, Sound Modes &amp; TV DSP Guard) · Independent of HDMI-IN Passthrough</div></div><input type="checkbox" id="cfgEnabled"></div>\n' +
        '    <div class="row"><div><div class="lbl">Dolby Digital (AC-3) Dialog Boost <span class="chip warn">Next stream</span></div><div class="hint">Enabled by default on TV speakers (outside Original mode) and opt-in on wired eARC / eARC Q-Symphony with Keep DSP: decodes plain Dolby Digital (AC-3, zero Atmos metadata) via Audio Bridge for true discrete Center-channel boost (+6/+9 dB). Keeps Original (TV Stock), Pass-Through, Optical, Wi-Fi Q-Symphony, ARC-only, and Soundframe on stock HW.</div></div><input type="checkbox" id="cfgAc3Boost"></div>\n' +
        '    <div class="row"><div><div class="lbl">Dolby Digital Plus (E-AC-3) Dialog Boost <span class="chip warn">Next stream</span></div><div class="hint">Opt-in (TV speakers only, default Off, never active in Original mode): decodes E-AC-3 / Atmos via ffdec_eac3 &rarr; mmpcmsink for discrete +6/+9 dB Center-channel boost (trades native Atmos JOC object rendering on TV speakers; never active on eARC/ARC/Optical/Pass-Through or DRM).</div></div><input type="checkbox" id="cfgEac3Boost"></div>\n' +
        '    <div id="rowGuard" class="row"><div><div class="lbl">TV DSP Guard (Spatial AI &amp; EQ) <span class="chip ok">Live</span></div><div class="hint">Full manages TV Sound Mode, AI Scene &amp; RAM-only vocal filter automatically: Spatial Amplify (AI=1) for Cinema, Clear Dialog &amp; SW 3.0–7.1 Dialog; Standard + 7-band EQ (AI=0) for Max Dialog HW/2.0/4.0, Warm Cinema &amp; Night</div></div><select id="cfgGuard"><option value="full">Auto TV Mode &amp; Spatial AI (Recommended)</option><option value="keep-tone">Keep Samsung Sound Mode</option><option value="off">Off — Leave Samsung TV Sound 100% untouched</option></select></div>\n' +
        '    <div class="row"><div><div class="lbl">eARC / Q-Symphony / External DSP <span class="chip ok">Live</span></div><div class="hint">Pass-Through is always Bypass; Bit-Exact keeps 0 dB bypass; Keep DSP applies upstream discrete Center-channel Dialog Boost &amp; Limiter before Samsung&rsquo;s Q-Symphony splitter (zero sync/phase interference, zero TV DSP Guard overrides)</div></div><select id="cfgEarc"><option value="bit-exact">Bit-Exact Bypass</option><option value="keep-dsp">Keep DSP (Dialog/Limiter — PCM / Q-Symphony / BT)</option><option value="force-dsp">Force SW DSP (No TV Parity)</option></select></div>\n' +
        '    <div class="row"><div><div class="lbl">SW TV Parity Gain (<span id="valGain">6</span> dB) <span class="chip ok">Live</span></div><div class="hint">Exclusively for SW mmpcmsink on TV speakers (never HW/PlusPlayer or external outputs)</div></div><input type="range" id="cfgGain" min="0" max="9" step="1"></div>\n' +
        '    <div class="row"><div><div class="lbl">SW Output Mode <span class="chip ok">Live</span></div><div class="hint">SW muse-server only: Auto Multi-Channel or 2x6/2x8 Stereo Downmix</div></div><select id="cfgOutputMode"><option value="auto-mch">Auto Multi-Channel (5.1/7.1)</option><option value="stereo-downmix">Stereo 2.0 Downmix</option></select></div>\n' +
        '    <div class="row"><div><div class="lbl">Route HTTP WebApps to muse-server</div><div class="hint">RAM bind-mount flips pp_allow_all_HTTP_apps to false (HLS/DASH/SS untouched)</div></div><input type="checkbox" id="cfgHttpRoute"></div>\n' +
        '    <div class="row"><div><div class="lbl">Fast Rendering <span class="chip warn">Next stream</span></div><div class="hint">Pre-buffers kernel DEC0 via ts-offset (max-lateness stays unlimited so late frames are never dropped; next stream start)</div></div><select id="cfgFr"><option value="0">0 ms (No Pre-Buffer)</option><option value="40">40 ms</option><option value="60">60 ms (Recommended)</option><option value="80">80 ms (Max)</option></select></div>\n' +
        '    <div class="row"><div><div class="lbl">VOD HTTP Buffer Tuning <span class="chip warn">Next stream</span></div><div class="hint">In-RAM override via code_ini (applies on next stream start)</div></div><input type="checkbox" id="cfgVod"></div>\n' +
        '    <div class="row"><div><div class="lbl">VOD Ring Buffer (MB) <span class="chip warn">Next stream</span></div><div class="hint">5 .. 128 MB (default 64 MB, next stream start)</div></div><input type="number" id="cfgRingMb" min="5" max="128" step="1" value="64"></div>\n' +
        '    <div class="row"><div><div class="lbl">VOD Buffering Time (s) <span class="chip warn">Next stream</span></div><div class="hint">1.0 .. 15.0 s (default 5.0 s, next stream start)</div></div><input type="number" id="cfgBufSec" min="1" max="15" step="0.5" value="5.0"></div>\n' +
        '    <div class="row"><div><div class="lbl">WRT 28.1.0 DeviceProfile CDP</div><div class="hint">Optional RAM runtime.js hook for WebApps</div></div><input type="checkbox" id="cfgWrt"></div>\n' +
        '    <div class="sep">HDMI-IN eARC Passthrough (Independent)</div>\n' +
        '    <div class="row"><div><div class="lbl">HDMI-IN DTS / TrueHD Passthrough <span class="chip warn">Experimental</span></div><div class="hint">Independent of Layer 0A Engine (TV Apps) — works standalone without patching muse-server. Opt-in (default Off, 100% RAM-only, fail-closed): routes external HDMI 1&#8211;4 bitstream (DTS, DTS-HD MA, DTS:X, TrueHD) directly to eARC soundbar/AVR. While an HDMI-IN source is active, TV UI sounds are muted on eARC until switching back to TV apps.</div></div><input type="checkbox" id="cfgHdmiPassthrough"></div>\n' +
        '    <div id="rowHdmiEdid" class="row"><div><div class="lbl">Inject DTS / DTS-HD into HDMI 2.0 &amp; 2.1 EDID</div><div class="hint">Default On when HDMI-IN Passthrough is enabled: dynamically adds DTS 6ch, DTS-HD MA &amp; DTS:X SADs into HDMI 2.0 &amp; 2.1FS EDIDs in RAM (restored on disable/stop). Disable for EDID spoofers (HDfury).</div></div><input type="checkbox" id="cfgHdmiPassthroughEdid"></div>\n' +
        '    <div class="row"><span class="lbl">HDMI-IN Passthrough Status</span><span id="stHdmiPtDetail" class="chip">off · stock</span></div>\n' +
        '    <div class="sep">Hardware 3D Spatial Audio (Experimental, Opt-In)</div>\n' +
        '    <div class="row"><div><div class="lbl">HW 3D Spatial Engine Mode <span class="chip warn">Experimental</span></div><div class="hint">Opt-in (default Off, 100% RAM-only, fail-closed): V2b feeds TrueHD Atmos MAT 2.0 (&le;48 kHz) into PontusM HW Dolby MS12 DSP (TV Speakers / Q-Symphony OTS); V14 bypasses DSP for bit-exact eARC Raw HBR (TrueHD Atmos / DTS-HD MA / DTS:X) or 5.1.2 LPCM (CA=0x2F).</div></div><select id="cfgHwSpatialMode"><option value="off">Off (Layer 0A SW mmpcmsink — Default)</option><option value="v2b-atmos">V2b: HW Dolby MS12 Atmos (TV / Q-Symphony)</option><option value="v14-hbr">V14: eARC Raw HBR Bit-Exact (TrueHD / DTS-HD / DTS:X)</option><option value="v14-pcm512">V14+V3: eARC 5.1.2 LPCM (CA=0x2F)</option></select></div>\n' +
        '    <div id="rowHwSpatialDelay" class="row"><div><div class="lbl">HW Spatial A/V Sync Delay (<span id="valHwDelay">0</span> ms)</div><div class="hint">-150 .. +150 ms ring pacing offset for V2b / V14 HW spatial streams</div></div><input type="range" id="cfgHwDelay" min="-150" max="150" step="5" value="0"></div>\n' +
        '    <div id="rowHwSpatialFallback" class="row"><div><div class="lbl">Auto Fail-Closed Fallback to Layer 0A</div><div class="hint">Recommended On: instantly falls back to lossless Layer 0A mmpcmsink on 96/192 kHz TrueHD in V2b mode or any unmet hardware check</div></div><input type="checkbox" id="cfgHwSpatialFallback"></div>\n' +
        '    <div class="row"><span class="lbl">HW 3D Spatial Status</span><span id="stHwSpatial" class="chip">off · stock</span></div>\n' +
        '    <div id="hdrNote" class="hint" style="margin-top:8px">Live vs Next Stream: Sound modes, Cinema Style, Night Style, Dialog Boost, Limiter, Samsung Amplify handling, 7-Band EQ, and SW Output Mode apply live mid-stream (0 ms); VOD HTTP buffer and Fast Rendering apply on next stream start.</div>\n' +
        '    <div class="actions"><button id="btnSave" class="primary">Apply Settings</button></div>\n' +
        '  </div>\n' +
        '</div>\n' +
        '<div id="cardSupport" class="card" style="margin-bottom:14px">\n' +
        '  <h2>Cross-Tizen Support &amp; Diagnostics</h2>\n' +
        '  <div id="supportHint" class="hint" style="margin-bottom:8px">Testing on another Samsung TV model or Tizen version? Use these 1-click read-only tools (zero personal data) to attach diagnostics to a GitHub Issue.</div>\n' +
        '  <div class="actions">\n' +
        '    <button id="btnFingerprint">Export Fingerprint</button>\n' +
        '    <button id="btnCopyFp" style="display:none">Copy</button>\n' +
        '    <button id="btnDiagReport">Collect Diagnostics</button>\n' +
        '    <button id="btnCopyDiag" style="display:none">Copy</button>\n' +
        '    <button id="btnDiagBundle">Package Firmware Libraries (.tar.gz)</button>\n' +
        '  </div>\n' +
        '  <div class="row" style="margin-top:8px"><div><div class="lbl">Include sdp_alsa.ko (eARC R&amp;D, +3&#8211;5 MB)</div><div class="hint">Opt-in: includes read-only ALSA kernel module for future eARC bitstream research</div></div><input type="checkbox" id="cfgIncludeSdpAlsa"></div>\n' +
        '  <div class="row"><div><div class="lbl">Include HDMI kernel modules &amp; EDIDs (Issue #2, +~1 MB)</div><div class="hint">Opt-in: includes read-only cmac.ko, sdp_hdmi.ko, tztv_hdmi_switch_api.ko &amp; 2.0/2.1FS EDIDs for cross-region HDMI-IN eARC Passthrough verification</div></div><input type="checkbox" id="cfgIncludeHdmiModules"></div>\n' +
        '  <textarea id="fpBox" class="diag-box" readonly></textarea>\n' +
        '  <textarea id="diagBox" class="diag-box" readonly></textarea>\n' +
        '  <div id="diagUrlRow" class="url-row"><input id="diagUrl" type="text" readonly><button id="btnCopyDiagUrl">Copy URL</button></div>\n' +
        '  <div id="bundleMeta" class="hint" style="display:none;margin-top:8px"></div>\n' +
        '  <div id="bundleUrlRow" class="url-row"><input id="bundleUrl" type="text" readonly><button id="btnCopyBundleUrl">Copy URL</button></div>\n' +
        '  <div id="bundleCurlRow" class="url-row"><input id="bundleCurl" type="text" readonly><button id="btnCopyBundleCurl">Copy curl</button></div>\n' +
        '</div>\n' +
        '<div class="card"><h2>Recent Events</h2><pre id="logs">Loading...</pre></div>\n' +
        '<script>\n' +
        '(function(){\n' +
        '  function $(id){return document.getElementById(id);}\n' +
        '  var dirty=false;\n' +
        '  var inFlight=false;\n' +
        '  var pendingRefresh=false;\n' +
        '  var configInFlight=false;\n' +
        '  var pendingConfig=null;\n' +
        '  var lastOutput="unknown";\n' +
        '  var lastSoundMode="cinema";\n' +
        '  var lastFingerprint="";\n' +
        '  var pollTimer=null;\n' +
        '  function setMsg(t){$("msg").textContent=t||"";}\n' +
        '  function showSessionExpired(code){\n' +
        '    if(pollTimer&&typeof clearInterval==="function"){clearInterval(pollTimer);pollTimer=null;}\n' +
        '    var ws=$("warnSession");\n' +
        '    if(ws){ws.textContent="Session expired (HTTP "+code+"). Re-open Audio Bridge from the Vetro Dashboard.";ws.className="banner err show";}\n' +
        '    setMsg("Session expired (HTTP "+code+").");\n' +
        '  }\n' +
        '  function isExtOutput(o){\n' +
        '    var s=String(o||"").toLowerCase();\n' +
        '    return Boolean(s&&s!=="tv-speakers"&&s!=="unknown");\n' +
        '  }\n' +
        '  function isDigitalPtOut(o){\n' +
        '    var s=String(o||"").toLowerCase();\n' +
        '    return s==="earc"||s==="arc"||s==="hdmi"||s==="optical"||s==="optical-symphony"||s==="symphony";\n' +
        '  }\n' +
        '  function computeActivePreset(c){\n' +
        '    if(!c||c.enabled===false)return "";\n' +
        '    var sm=c.soundMode||(c.nightMode?"night":"cinema");\n' +
        '    if(sm==="original")return "preset.original";\n' +
        '    if(sm==="night")return "preset.night";\n' +
        '    if(sm==="dialog"){return ((c.dialogBoostDb||0)+(c.extraDialog?3:0)>=9)?"preset.maxdialog":"preset.dialog";}\n' +
        '    return "preset.cinema";\n' +
        '  }\n' +
        '  function updatePresetButtons(activeId){\n' +
        '    var map={"preset.cinema":"btnPresetCinema","preset.dialog":"btnPresetDialog","preset.maxdialog":"btnPresetMaxDialog","preset.night":"btnPresetNight","preset.original":"btnPresetOriginal"};\n' +
        '    var keys=Object.keys(map);\n' +
        '    for(var i=0;i<keys.length;i++){\n' +
        '      var el=$(map[keys[i]]);\n' +
        '      if(el)el.className=keys[i]===activeId?"preset-btn active":"preset-btn";\n' +
        '    }\n' +
        '  }\n' +
        '  function setRowDisabled(rowId,inputId,dis){\n' +
        '    var el=$(inputId),row=$(rowId);\n' +
        '    if(el)el.disabled=Boolean(dis);\n' +
        '    if(row)row.className=dis?"row dim":"row";\n' +
        '  }\n' +
        '  function formatPath(h){\n' +
        '    var p=h.activePath||(h.mmpcmActive?"sw-mmpcmsink":"idle");\n' +
        '    if(p==="hdmi-earc-loopback"){\n' +
        '      var hp=h.hdmiPassthrough;\n' +
        '      return "HDMI-IN → eARC Loopback"+(hp&&hp.activePort?(" · HDMI "+hp.activePort):"");\n' +
        '    }\n' +
        '    var lbl=p==="sw-mmpcmsink"?"SW mmpcmsink":(p==="hw-mmaudiosink"?"HW mmaudiosink":(p==="plusplayer"?"PlusPlayer":(p==="dec1"?"DEC1":"Idle")));\n' +
        '    if(p==="idle")return lbl;\n' +
        '    var parts=[lbl];\n' +
        '    var cd=String(h.dec0Codec||"");\n' +
        '    var cdLow=cd.toLowerCase();\n' +
        '    var cdUp=cd.toUpperCase();\n' +
        '    if(cd&&cdLow!=="unknown"&&cdLow!=="none"&&cd!=="0"){parts.push(cd);}\n' +
        '    var ch=(p==="sw-mmpcmsink"&&h.swChannels)?h.swChannels:h.dec0Channels;\n' +
        '    if(ch){parts.push(String(ch)+"ch");}\n' +
        '    if(h.atmosPresent&&p!=="sw-mmpcmsink"&&(cdUp==="EAC3"||cdUp==="MAT"||cdUp==="AC4"||cdUp==="TRUEHD")){parts.push("Atmos");}\n' +
        '    return parts.join(" · ");\n' +
        '  }\n' +
        '  function req(path,opts){\n' +
        '    return fetch(path,opts||{}).then(function(r){\n' +
        '      if(r.status===401||r.status===403){\n' +
        '        showSessionExpired(r.status);\n' +
        '        throw new Error("Session expired (HTTP "+r.status+")");\n' +
        '      }\n' +
        '      var parse=typeof r.text==="function"?r.text().then(function(t){try{return t?JSON.parse(t):{};}catch(_){return {error:t||("HTTP "+r.status)};}}):r.json();\n' +
        '      return parse.then(function(j){if(!r.ok)throw new Error((j&&j.error)||("HTTP "+r.status));return j;});\n' +
        '    });\n' +
        '  }\n' +
        '  function render(d,preserveForm){\n' +
        '    d=d||{};\n' +
        '    var h=d.helper||{};\n' +
        '    var c=d.config||{};\n' +
        '    lastOutput=h.output||"unknown";\n' +
        '    lastSoundMode=c.soundMode||(c.nightMode?"night":"cinema");\n' +
        '    var st=h.state||d.unitState||"idle";\n' +
        '    var chip=$("stState");\n' +
        '    chip.textContent=st;\n' +
        '    chip.className="chip "+((st==="active"||st==="hdmi-only")?"ok":(st==="ota-blocked"||st==="error"?"err":"warn"));\n' +
        '    var wl=$("warnLegacy");\n' +
        '    if(wl){wl.className=d.nativeAudioConflict?"banner show":"banner";}\n' +
        '    $("stPid").textContent=h.musePid?String(h.musePid)+(h.reapplyCount?" (reapplied "+h.reapplyCount+"x)":""):"-";\n' +
        '    var caps=h.capabilities||null;\n' +
        '    var capsEl=$("stCaps");\n' +
        '    if(capsEl){\n' +
        '      var fwProf=h.firmwareProfile?String(h.firmwareProfile):"";\n' +
        '      if(caps){\n' +
        '        var pm=caps.patchMode||"unknown";\n' +
        '        capsEl.textContent=(caps.arch||"?")+" · "+pm+(fwProf?(" · "+fwProf):"");\n' +
        '        capsEl.className="chip "+(pm==="tv-dsp-only"?"warn":"ok");\n' +
        '      }else{\n' +
        '        capsEl.textContent=h.state==="tv-dsp-only"?"tv-dsp-only":(fwProf||"-");\n' +
        '        capsEl.className="chip"+(h.state==="tv-dsp-only"?" warn":"");\n' +
        '      }\n' +
        '    }\n' +
        '    lastFingerprint=h.fingerprint||(caps?JSON.stringify(caps,null,2):"");\n' +
        '    var cs=$("cardSupport");\n' +
        '    if(cs){cs.className=(st==="tv-dsp-only"||st==="ota-blocked"||h.otaBlocked===true)?"card highlight":"card";}\n' +
        '    $("stOut").textContent=h.output||"-";\n' +
        '    $("stPath").textContent=d.helper?formatPath(h):"-";\n' +
        '    var spFmt=h.spdifFormat&&h.spdifFormat!=="unknown"?h.spdifFormat:"-";\n' +
        '    var pt=h.passThrough&&h.passThrough!=="unknown"?h.passThrough:"-";\n' +
        '    var mch=h.mchPcmOutCh&&h.mchPcmOutCh!=="n/a"&&h.mchPcmOutCh!=="unknown"?String(h.mchPcmOutCh):"";\n' +
        '    var spTxt=spFmt==="-"&&pt==="-"?"-":(spFmt+" · Pass-Through: "+pt);\n' +
        '    if(mch){spTxt=(spTxt==="-"?"":(spTxt+" · "))+"MCH PCM: "+mch;}\n' +
        '    $("stSpdif").textContent=spTxt;\n' +
        '    var rowSym=$("rowSymphony"),stSym=$("stSymphony");\n' +
        '    var isQsym=(lastOutput==="symphony"||lastOutput==="wifi-symphony"||lastOutput==="optical-symphony");\n' +
        '    if(rowSym&&rowSym.style){rowSym.style.display=isQsym?"":"none";}\n' +
        '    if(stSym){\n' +
        '      if(isQsym){\n' +
        '        var sParts=[];\n' +
        '        if(h.symphonyMode!=null){sParts.push("Mode "+h.symphonyMode);}\n' +
        '        if(h.symphonyStereoMode!=null){sParts.push("Stereo "+h.symphonyStereoMode);}\n' +
        '        if(h.mainOutDelayMs!=null||h.spdifOutDelayMs!=null){sParts.push("Delay TV "+(h.mainOutDelayMs!=null?(h.mainOutDelayMs+"ms"):"-")+" / SPDIF "+(h.spdifOutDelayMs!=null?(h.spdifOutDelayMs+"ms"):"-"));}\n' +
        '        if(h.symphonyDspVersion!=null){sParts.push("DSP v"+h.symphonyDspVersion);}\n' +
        '        stSym.textContent=sParts.length?sParts.join(" · "):"Active";\n' +
        '      }else{stSym.textContent="-";}\n' +
        '    }\n' +
        '    var gs=h.tvDspGuardState||(c.enabled===false?"off":(lastSoundMode==="original"?"bypass":(c.tvDspGuardMode==="off"?"off":"standby")));\n' +
        '    var gChip=$("stGuard");\n' +
        '    var gParts=[gs];\n' +
        '    if(h.tvDspGuardDetail){gParts.push("("+h.tvDspGuardDetail+")");}\n' +
        '    if(h.tvAiBoostActive){gParts.push("AI Vocal");}\n' +
        '    if(h.tv3dActive){gParts.push("3D");}\n' +
        '    if(h.tvEqActive&&h.tvEqBands&&h.tvEqBands.length===7){gParts.push("EQ["+h.tvEqBands.join(",")+"]");}\n' +
        '    gChip.textContent=gParts.join(" ");\n' +
        '    gChip.className="chip "+(gs==="active"?"ok":(gs==="standby"||gs==="bypass"?"warn":""));\n' +
        '    var outM=(h.effectiveOutputMode||c.outputMode)==="stereo-downmix"?"2.0 ":"";\n' +
        '    var ap=h.activePath||(h.mmpcmActive?"sw-mmpcmsink":"idle");\n' +
        '    var ext=isExtOutput(lastOutput);\n' +
        '    var dspText="-";\n' +
        '    if(ap==="hdmi-earc-loopback"){dspText="HDMI-IN → eARC Loopback (Bitstream)";}\n' +
        '    else if(c.enabled===false){dspText=c.hdmiPassthrough?"Stock TV Apps (HDMI-IN Only)":"Stock (Engine Off)";}\n' +
        '    else if(lastSoundMode==="original"){dspText="Original (TV Stock) (24-bit Bypass / Stock TV)";}\n' +
        '    else if(d.helper){\n' +
        '      if(ap==="hw-mmaudiosink"||ap==="plusplayer"){\n' +
        '        var effPt=(pt==="on"||pt==="1")&&isDigitalPtOut(lastOutput);\n' +
        '        if(ext){dspText="Bypass ("+(effPt?"Pass-Through":"External HW/PlusPlayer")+") · Limiter: Standby";}\n' +
        '        else{\n' +
        '          var tvParts=[];\n' +
        '          if(h.nightAutoVolActive)tvParts.push("Night Comp");\n' +
        '          else{\n' +
        '            if(gs==="active")tvParts.push("Guard");\n' +
        '            if(h.tvAutoVolActive)tvParts.push("AutoVol AGC");\n' +
        '          }\n' +
        '          if(h.tvAiBoostActive)tvParts.push("AI Vocal");\n' +
        '          if(h.tv3dActive)tvParts.push("3D");\n' +
        '          if(h.tvEqActive)tvParts.push("7-Band EQ");\n' +
        '          dspText=(tvParts.length?("TV "+tvParts.join(" + ")):"Stock TV")+" · Soft Limiter: Standby (HW/PlusPlayer)";\n' +
        '        }\n' +
        '      }else if(h.effectiveDsp){\n' +
        '        dspText="F32LE "+outM+"+"+h.effectiveBaseGainDb+"dB / FC+"+h.effectiveDialogBoostDb+"dB"+(h.effectiveLimiter?" +Lim":"")+(h.tvAiBoostActive?" +AIVocal":"")+(h.tv3dActive?" +3D":"")+(h.nightAutoVolActive?" +Night":(h.tvAutoVolActive?" +AGC":""))+(h.tvEqActive?" +EQ":"");\n' +
        '      }else{\n' +
        '        dspText=(outM?"24-bit 2.0 Downmix":"24-bit Exact (Bypass)")+" ("+(h.effectiveReason||"bypass")+")";\n' +
        '      }\n' +
        '    }\n' +
        '    $("stDsp").textContent=dspText;\n' +
        '    var hr=d.httpRouting||{};\n' +
        '    var httpTxt="-";\n' +
        '    if(hr.mounted){httpTxt=hr.ppAllowAllHttpApps===false?"muse-server (RAM bind)":"Mounted (allowHttp="+String(hr.ppAllowAllHttpApps)+")";}\n' +
        '    else if(hr.available===false){httpTxt="Unavailable ("+(hr.reason||"not-found")+")";}\n' +
        '    else if(hr.ppAllowAllHttpApps===false){httpTxt="muse-server (Stock)";}\n' +
        '    else if(hr.ppAllowAllHttpApps===true){httpTxt="PlusPlayer (Stock)";}\n' +
        '    $("stHttp").textContent=httpTxt;\n' +
        '    var w=d.wrt||{};\n' +
        '    $("stWrt").textContent=w.mounted?"Active (RAM CDP)":(w.isStock?"Off (Stock)":"Off");\n' +
        '    var hp=h.hdmiPassthrough||null;\n' +
        '    var hpState=(hp&&hp.state)?String(hp.state):(c.hdmiPassthrough?"starting":"disabled");\n' +
        '    var hpEdidTag=(hp&&hp.edidHooked)?"EDID hooked":"stock";\n' +
        '    var hpText="off";\n' +
        '    var hpCls="chip";\n' +
        '    if(hpState==="loopback-active"){\n' +
        '      hpText="loopback-active"+(hp&&hp.activePort?(" (HDMI "+hp.activePort+")"):"")+" · "+hpEdidTag;\n' +
        '      hpCls="chip ok";\n' +
        '    }else if(hpState==="armed-idle"){\n' +
        '      var armWhy=(hp&&hp.reason&&hp.reason!=="idle"&&hp.reason!=="tv-app-source")?(" ("+hp.reason+")"):"";\n' +
        '      hpText="armed-idle"+armWhy+" · "+hpEdidTag;\n' +
        '      hpCls="chip ok";\n' +
        '    }else if(hpState==="preflight-blocked"){\n' +
        '      hpText="preflight-blocked ("+((hp&&hp.failClosedReason)||(hp&&hp.reason)||"blocked")+")";\n' +
        '      hpCls="chip err";\n' +
        '    }else if(hpState==="standby-wait"){\n' +
        '      hpText="standby-wait"+(hp&&hp.reason?(" ("+hp.reason+")"):"")+" · "+hpEdidTag;\n' +
        '      hpCls="chip warn";\n' +
        '    }else if(hpState==="restoring"){\n' +
        '      hpText="restoring · "+hpEdidTag;\n' +
        '      hpCls="chip warn";\n' +
        '    }else if(c.hdmiPassthrough){\n' +
        '      hpText=hpState+" · "+hpEdidTag;\n' +
        '      hpCls="chip warn";\n' +
        '    }\n' +
        '    if($("stHdmiPt")){$("stHdmiPt").textContent=hpText;$("stHdmiPt").className=hpCls;}\n' +
        '    if($("stHdmiPtDetail")){$("stHdmiPtDetail").textContent=hpText+(hpState==="disabled"?" · stock":"");$("stHdmiPtDetail").className=hpCls;}\n' +
        '    var sb=h.spatialBridge||null;\n' +
        '    var sbMode=(sb&&sb.mode)?String(sb.mode):(c.hwSpatialMode||"off");\n' +
        '    var sbSt=(sb&&sb.state)?String(sb.state):(sbMode==="off"?"disabled":"starting");\n' +
        '    var sbText="off · stock";\n' +
        '    var sbCls="chip";\n' +
        '    if(sbSt==="active-v2b"){sbText="MS12_MAT Atmos Active"+(sb&&sb.atmosPresent?" (Atmos=1)":"")+" · frames="+(sb?sb.framesSent:0);sbCls="chip ok";}\n' +
        '    else if(sbSt==="paused-v2b"){sbText="MS12_MAT Atmos Paused · frames="+(sb?sb.framesSent:0);sbCls="chip warn";}\n' +
        '    else if(sbSt==="active-v14-hbr"){sbText="eARC HBR Locked ("+((sb&&sb.codec)||"hbr")+") · frames="+(sb?sb.framesSent:0);sbCls="chip ok";}\n' +
        '    else if(sbSt==="active-v14-pcm512"){sbText="eARC 5.1.2 LPCM (CA=0x2F) · frames="+(sb?sb.framesSent:0);sbCls="chip ok";}\n' +
        '    else if(sbSt==="fallback-no-earc"){sbText="No eARC (Layer 0A Fallback: "+((sb&&sb.failClosedReason)||sbSt)+")";sbCls="chip warn";}\n' +
        '    else if(sbSt==="fail-closed"||sbSt==="fallback"){sbText="Fail-Closed Fallback ("+((sb&&sb.failClosedReason)||sbSt)+")";sbCls="chip err";}\n' +
        '    else if(sbMode!=="off"){sbText=sbSt+" · "+sbMode;sbCls="chip warn";}\n' +
        '    if($("stHwSpatial")){$("stHwSpatial").textContent=sbText;$("stHwSpatial").className=sbCls;}\n' +
        '    var vEl=$("stVerify");\n' +
        '    if(vEl){\n' +
        '      var lv=d.lastVerify;\n' +
        '      if(lv&&typeof lv.allRxpStock==="boolean"){\n' +
        '        var vSrc=lv.source?String(lv.source):"verify";\n' +
        '        var vPid=lv.musePid?(" · pid "+lv.musePid):"";\n' +
        '        var vEdid=lv.hdmiEdidHookLoaded===true;\n' +
        '        var vActivePatched=!lv.ok&&c.enabled!==false&&lv.firmwareDiskOk!==false&&!vEdid&&lv.allRxpStock===false;\n' +
        '        if(lv.ok){\n' +
        '          vEl.textContent="OK · "+vSrc+vPid;\n' +
        '          vEl.className="chip ok";\n' +
        '        }else if(vActivePatched){\n' +
        '          vEl.textContent="ACTIVE (patched) · edid=stock"+vPid;\n' +
        '          vEl.className="chip ok";\n' +
        '        }else{\n' +
        '          var vWhy=vEdid?"vab_edid loaded":(lv.firmwareDiskOk===false?"disk-fw":(lv.failReason?String(lv.failReason):"rxp-modified"));\n' +
        '          vEl.textContent="FAIL ("+vWhy+") · "+vSrc+vPid;\n' +
        '          vEl.className="chip err";\n' +
        '        }\n' +
        '        vEl.title=(lv.timestamp?String(lv.timestamp):"")+(lv.failReason?(" · "+lv.failReason):"")+(lv.firmwareDetail?(" · "+lv.firmwareDetail):"");\n' +
        '      }else{\n' +
        '        vEl.textContent="-";\n' +
        '        vEl.className="chip";\n' +
        '        vEl.title="";\n' +
        '      }\n' +
        '    }\n' +
        '    if(!preserveForm){\n' +
        '      $("cfgEnabled").checked=c.enabled!==false;\n' +
        '      $("cfgAc3Boost").checked=c.ac3DialogBoost!==false;\n' +
        '      $("cfgEac3Boost").checked=c.eac3DialogBoost===true;\n' +
        '      $("cfgCinemaStyle").value=c.cinemaStyle||"spatial-ai";\n' +
        '      if($("cfgNightStyle"))$("cfgNightStyle").value=c.nightStyle||"deep";\n' +
        '      if($("cfgNightVolGuard"))$("cfgNightVolGuard").checked=c.nightVolumeGuard!==false;\n' +
        '      $("cfgHttpRoute").checked=c.routeHttpToMuse!==false;\n' +
        '      $("cfgOutputMode").value=c.outputMode||"auto-mch";\n' +
        '      $("cfgGuard").value=c.tvDspGuardMode||"full";\n' +
        '      $("cfgGain").value=String(c.tvParityGainDb!=null?c.tvParityGainDb:6);$("valGain").textContent=String(c.tvParityGainDb!=null?c.tvParityGainDb:6);\n' +
        '      $("cfgDialog").value=String(c.dialogBoostDb||0);$("valDialog").textContent=String(c.dialogBoostDb||0);\n' +
        '      $("cfgLimiter").checked=c.limiterEnabled!==false;\n' +
        '      $("cfgEarc").value=c.earcDspMode||"bit-exact";\n' +
        '      $("cfgFr").value=String(c.fastRenderingMs!=null?c.fastRenderingMs:60);\n' +
        '      $("cfgVod").checked=c.vodBufferTuning!==false;\n' +
        '      var ringMb=Math.round((c.httpMaxRingBufferBytes||67108864)/1048576);\n' +
        '      $("cfgRingMb").value=String(ringMb);\n' +
        '      $("cfgBufSec").value=String(c.httpBufferingTimeSec!=null?c.httpBufferingTimeSec:5.0);\n' +
        '      $("cfgWrt").checked=c.wrtDeviceProfile===true;\n' +
        '      if($("cfgHdmiPassthrough")){$("cfgHdmiPassthrough").checked=c.hdmiPassthrough===true;}\n' +
        '      if($("cfgHdmiPassthroughEdid")){$("cfgHdmiPassthroughEdid").checked=c.hdmiPassthroughEdid!==false;}\n' +
        '      setRowDisabled("rowHdmiEdid","cfgHdmiPassthroughEdid",c.hdmiPassthrough!==true);\n' +
        '      var spM=c.hwSpatialMode||"off";\n' +
        '      if($("cfgHwSpatialMode")){$("cfgHwSpatialMode").value=spM;}\n' +
        '      if($("cfgHwDelay")){$("cfgHwDelay").value=String(c.hwAudioDelayMs||0);}\n' +
        '      if($("valHwDelay")){$("valHwDelay").textContent=String(c.hwAudioDelayMs||0);}\n' +
        '      if($("cfgHwSpatialFallback")){$("cfgHwSpatialFallback").checked=c.hwSpatialAutoFallback!==false;}\n' +
        '      setRowDisabled("rowHwSpatialDelay","cfgHwDelay",spM==="off");\n' +
        '      setRowDisabled("rowHwSpatialFallback","cfgHwSpatialFallback",spM==="off");\n' +
        '      if($("cfgKeepTvModes")){$("cfgKeepTvModes").checked=(c.soundMode==="original"&&c.tvDspGuardMode==="off"&&c.ac3DialogBoost===false&&!c.eac3DialogBoost);}\n' +
        '      updatePresetButtons(computeActivePreset(c));\n' +
        '      var isPtOut=ext&&(pt==="on"||pt==="1")&&isDigitalPtOut(lastOutput);\n' +
        '      var modesDisabled=(c.enabled===false)||(lastSoundMode==="original")||isPtOut;\n' +
        '      setRowDisabled("rowDialog","cfgDialog",modesDisabled);\n' +
        '      setRowDisabled("rowGuard","cfgGuard",modesDisabled);\n' +
        '      setRowDisabled("rowLimiter","cfgLimiter",modesDisabled);\n' +
        '      setRowDisabled("rowCinemaStyle","cfgCinemaStyle",modesDisabled||lastSoundMode!=="cinema");\n' +
        '      setRowDisabled("rowNightStyle","cfgNightStyle",modesDisabled||lastSoundMode!=="night");\n' +
        '      setRowDisabled("rowNightVolGuard","cfgNightVolGuard",c.enabled===false);\n' +
        '      var mh=$("modeHint");\n' +
        '      if(mh){\n' +
        '        if(c.enabled===false)mh.textContent=c.hdmiPassthrough?"Layer 0A Engine (TV Apps) is Off — HDMI-IN eARC Passthrough is running standalone without patching muse-server.":"Layer 0A Engine is Off — enable it below to use sound modes or DTS/TrueHD.";\n' +
        '        else if(isPtOut)mh.textContent="Digital Pass-Through active — TV sends raw bitstream directly to your AVR/soundbar.";\n' +
        '        else if(lastSoundMode==="original")mh.textContent="Original (TV Stock) active — unlocks DTS / TrueHD / FLAC in 24-bit bit-exact bypass while leaving all Samsung TV sound modes, AI Sound+, AutoVolume, and EQ untouched.";\n' +
        '        else{\n' +
        '          var csLbl=c.cinemaStyle==="spatial-smooth"?"Smooth Spatial":(c.cinemaStyle==="amplify-3d"?"Cinema Loud":(c.cinemaStyle==="3d-surround"?"3D Surround":(c.cinemaStyle==="living-room"?"Warm Cinema":(c.cinemaStyle==="pure"?"Pure":"Spatial Cinema"))));\n' +
        '          var nsLbl=c.nightStyle==="gentle"?"Night Gentle (Matched Loudness, AV=0 + Soft Night EQ)":(c.nightStyle==="spatial"?"Night Spatial (Amplify + AI=1 + AutoVolume AGC + Vocal Filter / SW FC)":"Night Deep (AutoVolume AGC + Soft Night EQ)");\n' +
        '          mh.textContent="Active mode: "+(lastSoundMode==="night"?nsLbl:(lastSoundMode==="dialog"?((c.dialogBoostDb||0)+(c.extraDialog?3:0)>=9?"Max Dialog (C500 on HW/2.0/4.0; Spatial AI +9 dB FC on SW 3.0–7.1)":"Clear Dialog (Spatial AI + Vocal Filter on HW/2.0/4.0; Spatial AI +6 dB FC on SW 3.0–7.1)"):"Cinema ("+csLbl+")"))+".";\n' +
        '        }\n' +
        '      }\n' +
        '    }\n' +
        '    $("logs").textContent=(d.logs&&d.logs.length)?d.logs.join("\\n"):"(no logs yet)";\n' +
        '  }\n' +
        '  function refresh(keepMsg,fromPoll){\n' +
        '    if(inFlight){if(!fromPoll)pendingRefresh=true;return Promise.resolve();}\n' +
        '    inFlight=true;\n' +
        '    if(!keepMsg)setMsg("Refreshing...");\n' +
        '    return req("status").then(function(d){\n' +
        '      inFlight=false;\n' +
        '      render(d,Boolean(fromPoll&&dirty));\n' +
        '      if(!keepMsg)setMsg("");\n' +
        '      if(pendingRefresh){pendingRefresh=false;return refresh(true,false);}\n' +
        '    }).catch(function(e){\n' +
        '      inFlight=false;\n' +
        '      pendingRefresh=false;\n' +
        '      if(!keepMsg)setMsg("Error: "+e.message);\n' +
        '    });\n' +
        '  }\n' +
        '  function postConfig(payload,okText){\n' +
        '    setMsg("Applying...");\n' +
        '    if(configInFlight){\n' +
        '      pendingConfig={payload:payload,okText:okText};\n' +
        '      return Promise.resolve();\n' +
        '    }\n' +
        '    configInFlight=true;\n' +
        '    return req("config",{method:"POST",headers:{"Content-Type":"application/json"},body:JSON.stringify(payload)})\n' +
        '      .then(function(d){\n' +
        '        configInFlight=false;\n' +
        '        if(pendingConfig){\n' +
        '          var nxt=pendingConfig;pendingConfig=null;\n' +
        '          return postConfig(nxt.payload,nxt.okText);\n' +
        '        }\n' +
        '        dirty=false;render(d,false);setMsg(okText||"Settings applied.");\n' +
        '      })\n' +
        '      .catch(function(e){\n' +
        '        configInFlight=false;\n' +
        '        if(pendingConfig){\n' +
        '          var nxt=pendingConfig;pendingConfig=null;\n' +
        '          return postConfig(nxt.payload,nxt.okText);\n' +
        '        }\n' +
        '        setMsg("Save failed: "+e.message);return refresh(true,false);\n' +
        '      });\n' +
        '  }\n' +
        '  function applyPreset(id){\n' +
        '    var ext=isExtOutput(lastOutput);\n' +
        '    var p=null;\n' +
        '    if(id==="preset.cinema"){p={soundMode:"cinema",tvParityGainDb:6,dialogBoostDb:0,extraDialog:false,limiterEnabled:true,nightMode:false};if(ext)p.earcDspMode="bit-exact";}\n' +
        '    else if(id==="preset.dialog"){p={soundMode:"dialog",tvParityGainDb:6,dialogBoostDb:6,extraDialog:false,limiterEnabled:true,nightMode:false};if(ext)p.earcDspMode="keep-dsp";}\n' +
        '    else if(id==="preset.maxdialog"){p={soundMode:"dialog",tvParityGainDb:6,dialogBoostDb:9,extraDialog:false,limiterEnabled:true,nightMode:false};if(ext)p.earcDspMode="keep-dsp";}\n' +
        '    else if(id==="preset.night"){p={soundMode:"night",tvParityGainDb:6,dialogBoostDb:5,extraDialog:false,limiterEnabled:true,nightMode:true};if(ext)p.earcDspMode="keep-dsp";}\n' +
        '    else if(id==="preset.original")p={soundMode:"original",tvParityGainDb:6,dialogBoostDb:0,extraDialog:false,limiterEnabled:false,nightMode:false,earcDspMode:"bit-exact"};\n' +
        '    if(p){updatePresetButtons(id);postConfig(p,"Mode applied.");}\n' +
        '  }\n' +
        '  var dirtyIds=["cfgEnabled","cfgAc3Boost","cfgEac3Boost","cfgCinemaStyle","cfgNightStyle","cfgNightVolGuard","cfgHttpRoute","cfgOutputMode","cfgGuard","cfgGain","cfgDialog","cfgLimiter","cfgEarc","cfgFr","cfgVod","cfgRingMb","cfgBufSec","cfgWrt","cfgHdmiPassthrough","cfgHdmiPassthroughEdid","cfgHwSpatialMode","cfgHwDelay","cfgHwSpatialFallback"];\n' +
        '  for(var i=0;i<dirtyIds.length;i++){\n' +
        '    if($(dirtyIds[i]))$(dirtyIds[i]).addEventListener("change",function(){dirty=true;});\n' +
        '  }\n' +
        '  if($("cfgHdmiPassthrough")){$("cfgHdmiPassthrough").addEventListener("change",function(){setRowDisabled("rowHdmiEdid","cfgHdmiPassthroughEdid",!this.checked);});}\n' +
        '  if($("cfgHwSpatialMode")){$("cfgHwSpatialMode").addEventListener("change",function(){var isOff=this.value==="off";setRowDisabled("rowHwSpatialDelay","cfgHwDelay",isOff);setRowDisabled("rowHwSpatialFallback","cfgHwSpatialFallback",isOff);});}\n' +
        '  if($("cfgHwDelay")){$("cfgHwDelay").addEventListener("input",function(){dirty=true;if($("valHwDelay"))$("valHwDelay").textContent=this.value;});}\n' +
        '  $("cfgGain").addEventListener("input",function(){dirty=true;$("valGain").textContent=this.value;});\n' +
        '  $("cfgDialog").addEventListener("input",function(){dirty=true;$("valDialog").textContent=this.value;});\n' +
        '  $("btnPresetCinema").addEventListener("click",function(){applyPreset("preset.cinema");});\n' +
        '  $("btnPresetDialog").addEventListener("click",function(){applyPreset("preset.dialog");});\n' +
        '  $("btnPresetMaxDialog").addEventListener("click",function(){applyPreset("preset.maxdialog");});\n' +
        '  $("btnPresetNight").addEventListener("click",function(){applyPreset("preset.night");});\n' +
        '  $("btnPresetOriginal").addEventListener("click",function(){applyPreset("preset.original");});\n' +
        '  if($("cfgKeepTvModes")){\n' +
        '    $("cfgKeepTvModes").addEventListener("change",function(){\n' +
        '      if(this.checked){postConfig({soundMode:"original",tvDspGuardMode:"off",ac3DialogBoost:false,eac3DialogBoost:false},"Pure Unlock Only enabled (Samsung TV modes untouched).");}\n' +
        '      else{postConfig({soundMode:"cinema",tvDspGuardMode:"full",ac3DialogBoost:true},"Audio Bridge sound modes restored.");}\n' +
        '    });\n' +
        '  }\n' +
        '  $("btnRefresh").addEventListener("click",function(){dirty=false;refresh(false,false);});\n' +
        '  $("btnSave").addEventListener("click",function(){\n' +
        '    var ringMb=Number($("cfgRingMb").value);\n' +
        '    var payload={\n' +
        '      enabled:$("cfgEnabled").checked,\n' +
        '      ac3DialogBoost:$("cfgAc3Boost").checked,\n' +
        '      eac3DialogBoost:$("cfgEac3Boost").checked,\n' +
        '      soundMode:lastSoundMode,\n' +
        '      cinemaStyle:$("cfgCinemaStyle").value,\n' +
        '      nightStyle:$("cfgNightStyle")?$("cfgNightStyle").value:"deep",\n' +
        '      nightVolumeGuard:$("cfgNightVolGuard")?$("cfgNightVolGuard").checked:true,\n' +
        '      extraDialog:false,\n' +
        '      routeHttpToMuse:$("cfgHttpRoute").checked,\n' +
        '      outputMode:$("cfgOutputMode").value,\n' +
        '      tvDspGuardMode:$("cfgGuard").value,\n' +
        '      nightMode:lastSoundMode==="night",\n' +
        '      tvParityGainDb:Number($("cfgGain").value),\n' +
        '      dialogBoostDb:Number($("cfgDialog").value),\n' +
        '      limiterEnabled:$("cfgLimiter").checked,\n' +
        '      earcDspMode:$("cfgEarc").value,\n' +
        '      fastRenderingMs:Number($("cfgFr").value),\n' +
        '      vodBufferTuning:$("cfgVod").checked,\n' +
        '      httpMaxRingBufferBytes:(isNaN(ringMb)?64:ringMb)*1048576,\n' +
        '      httpBufferingTimeSec:Number($("cfgBufSec").value),\n' +
        '      wrtDeviceProfile:$("cfgWrt").checked,\n' +
        '      hdmiPassthrough:Boolean($("cfgHdmiPassthrough")&&$("cfgHdmiPassthrough").checked),\n' +
        '      hdmiPassthroughEdid:$("cfgHdmiPassthroughEdid")?$("cfgHdmiPassthroughEdid").checked:true,\n' +
        '      hwSpatialMode:$("cfgHwSpatialMode")?$("cfgHwSpatialMode").value:"off",\n' +
        '      hwSpatialAutoFallback:$("cfgHwSpatialFallback")?$("cfgHwSpatialFallback").checked:true,\n' +
        '      hwAudioDelayMs:$("cfgHwDelay")?Number($("cfgHwDelay").value):0\n' +
        '    };\n' +
        '    postConfig(payload,"Settings applied.");\n' +
        '  });\n' +
        '  $("btnVerify").addEventListener("click",function(){\n' +
        '    setMsg("Verifying disk & r-xp integrity...");\n' +
        '    req("verify",{method:"POST"}).then(function(r){setMsg(r.message?("Verify: "+r.message):("Verify: ok="+r.ok+(r.failReason?(" ("+r.failReason+")"):"")+" diskFw="+r.firmwareDiskOk+" allRxpStock="+r.allRxpStock+" edidHook="+Boolean(r.hdmiEdidHookLoaded)));return refresh(true,false);}).catch(function(e){setMsg("Verify error: "+e.message);});\n' +
        '  });\n' +
        '  $("btnRestore").addEventListener("click",function(){\n' +
        '    setMsg("Restoring stock...");\n' +
        '    req("restore",{method:"POST"}).then(function(r){dirty=false;var vInfo=(r&&typeof r.allRxpStock==="boolean")?(" (verify ok="+r.verifyOk+", stock="+r.allRxpStock+")"):"";setMsg("Restored: "+((r&&r.message)||(r&&r.ok))+vInfo);return refresh(true,false);}).catch(function(e){setMsg("Restore error: "+e.message);});\n' +
        '  });\n' +
        '  function diagUrlFor(suffix){\n' +
        '    var href=(typeof window!=="undefined"&&window.location&&window.location.href)?String(window.location.href):"";\n' +
        '    if(!href)return suffix;\n' +
        '    return href.replace(/\\/ui(\\?[^#]*)?(?:#.*)?$/,"/"+suffix+"$1");\n' +
        '  }\n' +
        '  function copyBox(el,label){\n' +
        '    if(!el)return;\n' +
        '    try{\n' +
        '      if(typeof el.focus==="function")el.focus();\n' +
        '      if(typeof el.select==="function")el.select();\n' +
        '      var ok=(typeof document.execCommand==="function")&&document.execCommand("copy");\n' +
        '      setMsg(ok?(label+" copied."):("Selected "+label+" — press Ctrl+C to copy."));\n' +
        '    }catch(_){setMsg("Selected "+label+" — press Ctrl+C to copy.");}\n' +
        '  }\n' +
        '  if($("btnFingerprint")){\n' +
        '    $("btnFingerprint").addEventListener("click",function(){\n' +
        '      var box=$("fpBox"),cp=$("btnCopyFp");\n' +
        '      if(!box)return;\n' +
        '      if(box.style.display==="none"||!box.style.display){\n' +
        '        var fp=lastFingerprint||"(no fingerprint yet)";\n' +
        '        box.value=fp+"\\n\\n--- GitHub Issue Template ---\\nTV Model & Year: \\nAudio Setup: (TV speakers / eARC / Q-Symphony / ARC / Optical / BT)\\nResult: (DTS/TrueHD played / tv-dsp-only / ota-blocked)\\nFingerprint: "+fp;\n' +
        '        box.style.display="block";\n' +
        '        if(cp)cp.style.display="inline-block";\n' +
        '      }else{\n' +
        '        box.style.display="none";\n' +
        '        if(cp)cp.style.display="none";\n' +
        '      }\n' +
        '    });\n' +
        '  }\n' +
        '  if($("btnCopyFp")){$("btnCopyFp").addEventListener("click",function(){copyBox($("fpBox"),"Fingerprint");});}\n' +
        '  if($("btnDiagReport")){\n' +
        '    $("btnDiagReport").addEventListener("click",function(){\n' +
        '      setMsg("Collecting read-only TV diagnostics...");\n' +
        '      req("diagnostics/report",{method:"POST"}).then(function(r){\n' +
        '        var box=$("diagBox"),cp=$("btnCopyDiag"),uRow=$("diagUrlRow"),uIn=$("diagUrl");\n' +
        '        if(box){box.value=(r&&r.report)||"";box.style.display="block";}\n' +
        '        if(cp)cp.style.display="inline-block";\n' +
        '        if(uIn){uIn.value=diagUrlFor("diagnostics/report.txt");}\n' +
        '        if(uRow)uRow.className="url-row show";\n' +
        '        setMsg("Diagnostics collected ("+((r&&r.bytes)||0)+" B). Open URL in a new tab to download.");\n' +
        '      }).catch(function(e){setMsg("Diagnostics error: "+e.message);});\n' +
        '    });\n' +
        '  }\n' +
        '  if($("btnCopyDiag")){$("btnCopyDiag").addEventListener("click",function(){copyBox($("diagBox"),"Diagnostics report");});}\n' +
        '  if($("btnCopyDiagUrl")){$("btnCopyDiagUrl").addEventListener("click",function(){copyBox($("diagUrl"),"Report download URL");});}\n' +
        '  if($("btnDiagBundle")){\n' +
        '    $("btnDiagBundle").addEventListener("click",function(){\n' +
        '      var inc=Boolean($("cfgIncludeSdpAlsa")&&$("cfgIncludeSdpAlsa").checked);\n' +
        '      var incHdmi=Boolean($("cfgIncludeHdmiModules")&&$("cfgIncludeHdmiModules").checked);\n' +
        '      setMsg("Packaging stock firmware libraries (.tar.gz)...");\n' +
        '      req("diagnostics/bundle",{method:"POST",headers:{"Content-Type":"application/json"},body:JSON.stringify({includeSdpAlsa:inc,includeHdmiModules:incHdmi})}).then(function(r){\n' +
        '        var meta=$("bundleMeta"),uRow=$("bundleUrlRow"),uIn=$("bundleUrl"),cRow=$("bundleCurlRow"),cIn=$("bundleCurl");\n' +
        '        var url=diagUrlFor("diagnostics/bundle");\n' +
        '        var sz=r&&r.bytes?((r.bytes/1048576).toFixed(2)+" MB ("+r.bytes+" B)"):"0 B";\n' +
        '        var files=(r&&r.files&&r.files.length)?r.files.join(", "):"(none)";\n' +
        '        if(meta){meta.textContent="Archive ready: "+sz+" | SHA-256: "+((r&&r.sha256)||"-")+" | Files ("+((r&&r.files&&r.files.length)||0)+"): "+files;meta.style.display="block";}\n' +
        '        if(uIn)uIn.value=url;\n' +
        '        if(uRow)uRow.className="url-row show";\n' +
        '        if(cIn)cIn.value="curl -fLo tizen-audio-bins.tar.gz \\""+url+"\\"";\n' +
        '        if(cRow)cRow.className="url-row show";\n' +
        '        setMsg("Firmware library archive ready ("+sz+"). Open URL in a new tab or run curl.");\n' +
        '      }).catch(function(e){setMsg("Bundle error: "+e.message);});\n' +
        '    });\n' +
        '  }\n' +
        '  if($("btnCopyBundleUrl")){$("btnCopyBundleUrl").addEventListener("click",function(){copyBox($("bundleUrl"),"Bundle download URL");});}\n' +
        '  if($("btnCopyBundleCurl")){$("btnCopyBundleCurl").addEventListener("click",function(){copyBox($("bundleCurl"),"curl command");});}\n' +
        '  if(typeof setInterval==="function"){pollTimer=setInterval(function(){if(typeof document!=="undefined"&&document.hidden)return;if(configInFlight)return;refresh(true,true);},3000);}\n' +
        '  if(typeof document!=="undefined"&&typeof document.addEventListener==="function"){document.addEventListener("visibilitychange",function(){if(!document.hidden&&pollTimer)refresh(true,true);});}\n' +
        '  refresh(false,false);\n' +
        '})();\n' +
        '</script>\n' +
        '</body>\n' +
        '</html>\n';
}

module.exports = {
    renderPage: renderPage
};
