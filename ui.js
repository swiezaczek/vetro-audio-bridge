'use strict';

function renderPage(version) {
    var safeVer = String(version || '1.0.0').replace(/[^0-9A-Za-z._-]/g, '');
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
        '.card h2{margin:0 0 10px;font-size:15px}\n' +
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
        '<p class="sub">System-wide DTS, DTS-HD MA XLL, DTS:X, Dolby TrueHD &amp; Hi-Res FLAC via native muse-server + mmpcmsink (100% RAM COW, Tier 1 live DSP).</p>\n' +
        '<div id="warnSession" class="banner err" role="alert"></div>\n' +
        '<div id="warnLegacy" class="banner" role="alert">Legacy Conflict Warning: vetro-native-audio.service is active. Disable or remove native-audio so only Lossless Audio Bridge (audio-bridge) manages muse-server.</div>\n' +
        '<div class="grid">\n' +
        '  <div class="card">\n' +
        '    <h2>Engine Status</h2>\n' +
        '    <div class="row"><span class="lbl">Layer 0A State</span><span id="stState" class="chip">Loading...</span></div>\n' +
        '    <div class="row"><span class="lbl">muse-server PID</span><span id="stPid">-</span></div>\n' +
        '    <div class="row"><span class="lbl">Detected Output</span><span id="stOut">-</span></div>\n' +
        '    <div class="row"><span class="lbl">eARC / S/PDIF Format</span><span id="stSpdif">-</span></div>\n' +
        '    <div class="row"><span class="lbl">TV DSP Guard</span><span id="stGuard" class="chip">-</span></div>\n' +
        '    <div class="row"><span class="lbl">Active DSP Chain</span><span id="stDsp">-</span></div>\n' +
        '    <div class="row"><span class="lbl">HTTP WebApp Routing</span><span id="stHttp">-</span></div>\n' +
        '    <div class="row"><span class="lbl">WRT 28.1.0 Profile Hook</span><span id="stWrt">-</span></div>\n' +
        '    <div class="actions">\n' +
        '      <button id="btnRefresh">Refresh</button>\n' +
        '      <button id="btnVerify">Verify Integrity</button>\n' +
        '      <button id="btnRestore">Restore Stock Now</button>\n' +
        '    </div>\n' +
        '    <div id="msg"></div>\n' +
        '  </div>\n' +
        '  <div class="card">\n' +
        '    <h2>Audio &amp; DSP Controls</h2>\n' +
        '    <div class="presets">\n' +
        '      <button id="btnPresetCinema" class="preset-btn">Cinema</button>\n' +
        '      <button id="btnPresetDialog" class="preset-btn">Clear Dialog</button>\n' +
        '      <button id="btnPresetNight" class="preset-btn">Night</button>\n' +
        '      <button id="btnPresetBitExact" class="preset-btn">Bit-Exact</button>\n' +
        '      <button id="btnPresetOff" class="preset-btn">Stock (Off)</button>\n' +
        '    </div>\n' +
        '    <div class="row"><div><div class="lbl">Extra Dialog +3 dB <span class="chip ok">Live</span></div><div class="hint">Adds +3 dB to Front Center (clamped to 9 dB)</div></div><input type="checkbox" id="cfgExtraDialog"></div>\n' +
        '    <div class="row"><div><div class="lbl">Enable Layer 0A Unlock</div><div class="hint">In-RAM muse-server unlock (zero bind-mount)</div></div><input type="checkbox" id="cfgEnabled"></div>\n' +
        '    <div class="row"><div><div class="lbl">Route HTTP WebApps to muse-server</div><div class="hint">RAM bind-mount flips pp_allow_all_HTTP_apps to false (HLS/DASH/SS untouched)</div></div><input type="checkbox" id="cfgHttpRoute"></div>\n' +
        '    <div class="row"><div><div class="lbl">Output Mode <span class="chip ok">Live</span></div><div class="hint">Stereo 2.0 Downmix uses 2x6/2x8 normalized mix-matrix</div></div><select id="cfgOutputMode"><option value="auto-mch">Auto Multi-Channel (5.1/7.1)</option><option value="stereo-downmix">Stereo 2.0 Downmix</option></select></div>\n' +
        '    <div class="row"><div><div class="lbl">TV DSP Guard <span class="chip ok">Live</span></div><div class="hint">Gated strictly on TV Speakers + active mmpcmsink (HW AC-3 untouched)</div></div><select id="cfgGuard"><option value="full">Full (Standard + AutoVol Off + AI Off)</option><option value="keep-tone">Keep Tone (Preserve Sound Mode on DSP)</option><option value="off">Off (Stock TV DSP)</option></select></div>\n' +
        '    <div class="row"><div><div class="lbl">Night Mode (DNSE AutoVol) <span class="chip ok">Live</span></div><div class="hint">Uses RAM-only AutoVolume Night on DEC0 when Guard is active</div></div><input type="checkbox" id="cfgNight"></div>\n' +
        '    <div class="row"><div><div class="lbl">TV Parity Gain (<span id="valGain">6</span> dB) <span class="chip ok">Live</span></div><div class="hint">Matches HW Dolby RF level on TV speakers</div></div><input type="range" id="cfgGain" min="0" max="9" step="1"></div>\n' +
        '    <div class="row"><div><div class="lbl">Dialog Boost (<span id="valDialog">0</span> dB) <span class="chip ok">Live</span></div><div class="hint">Discrete Front Center boost on 5.1/7.1 (2.0 no-op)</div></div><input type="range" id="cfgDialog" min="0" max="9" step="1"></div>\n' +
        '    <div class="row"><div><div class="lbl">Soft Limiter (rglimiter) <span class="chip ok">Live</span></div><div class="hint">0.000% THD below -6.02 dBFS</div></div><input type="checkbox" id="cfgLimiter"></div>\n' +
        '    <div class="row"><div><div class="lbl">eARC / External DSP Mode <span class="chip ok">Live</span></div><div class="hint">Bit-Exact Bypass skips DSP on eARC</div></div><select id="cfgEarc"><option value="bit-exact">Bit-Exact Bypass</option><option value="keep-dsp">Keep Dialog/Limiter</option><option value="force-dsp">Force Full DSP</option></select></div>\n' +
        '    <div class="row"><div><div class="lbl">Fast Rendering <span class="chip warn">Next stream</span></div><div class="hint">Strictly &lt;= 80 ms per mmpcmsink (applies on next stream start)</div></div><select id="cfgFr"><option value="0">0 ms (Stock)</option><option value="40">40 ms (Recommended)</option><option value="80">80 ms (Max)</option></select></div>\n' +
        '    <div class="row"><div><div class="lbl">VOD HTTP Buffer Tuning <span class="chip warn">Next stream</span></div><div class="hint">In-RAM override via code_ini (applies on next stream start)</div></div><input type="checkbox" id="cfgVod"></div>\n' +
        '    <div class="row"><div><div class="lbl">VOD Ring Buffer (MB) <span class="chip warn">Next stream</span></div><div class="hint">5 .. 64 MB (default 32 MB, next stream start)</div></div><input type="number" id="cfgRingMb" min="5" max="64" step="1" value="32"></div>\n' +
        '    <div class="row"><div><div class="lbl">VOD Buffering Time (s) <span class="chip warn">Next stream</span></div><div class="hint">1.0 .. 10.0 s (default 3.0 s, next stream start)</div></div><input type="number" id="cfgBufSec" min="1" max="10" step="0.5" value="3.0"></div>\n' +
        '    <div class="row"><div><div class="lbl">WRT 28.1.0 DeviceProfile CDP</div><div class="hint">Optional RAM runtime.js hook for WebApps</div></div><input type="checkbox" id="cfgWrt"></div>\n' +
        '    <div id="hdrNote" class="hint" style="margin-top:8px">Live vs Next Stream: DSP presets, Extra Dialog, Gain, Dialog Boost, Limiter, Output Mode (Auto MCH / Stereo Downmix), and TV DSP Guard apply live mid-stream (0 ms); VOD HTTP buffer (Ring MB / Buffering Time) and Fast Rendering apply on next stream start.</div>\n' +
        '    <div class="actions"><button id="btnSave" class="primary">Apply Settings</button></div>\n' +
        '  </div>\n' +
        '</div>\n' +
        '<div class="card"><h2>Recent Events</h2><pre id="logs">Loading...</pre></div>\n' +
        '<script>\n' +
        '(function(){\n' +
        '  function $(id){return document.getElementById(id);}\n' +
        '  var dirty=false;\n' +
        '  var inFlight=false;\n' +
        '  var pendingRefresh=false;\n' +
        '  var lastOutput="unknown";\n' +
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
        '  function computeActivePreset(c,o){\n' +
        '    if(!c||c.enabled===false)return "preset.off";\n' +
        '    if(isExtOutput(o)&&(c.earcDspMode||"bit-exact")==="bit-exact")return "preset.bitexact";\n' +
        '    if(c.nightMode===true)return "preset.night";\n' +
        '    if((c.tvParityGainDb||0)===0&&(c.dialogBoostDb||0)===0&&!c.extraDialog&&c.limiterEnabled===false)return "preset.bitexact";\n' +
        '    if((c.dialogBoostDb||0)>=6)return "preset.dialog";\n' +
        '    return "preset.cinema";\n' +
        '  }\n' +
        '  function updatePresetButtons(activeId){\n' +
        '    var map={"preset.cinema":"btnPresetCinema","preset.dialog":"btnPresetDialog","preset.night":"btnPresetNight","preset.bitexact":"btnPresetBitExact","preset.off":"btnPresetOff"};\n' +
        '    var keys=Object.keys(map);\n' +
        '    for(var i=0;i<keys.length;i++){\n' +
        '      var el=$(map[keys[i]]);\n' +
        '      if(el)el.className=keys[i]===activeId?"preset-btn active":"preset-btn";\n' +
        '    }\n' +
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
        '    var st=h.state||d.unitState||"idle";\n' +
        '    var chip=$("stState");\n' +
        '    chip.textContent=st;\n' +
        '    chip.className="chip "+(st==="active"?"ok":(st==="ota-blocked"||st==="error"?"err":"warn"));\n' +
        '    var wl=$("warnLegacy");\n' +
        '    if(wl){wl.className=d.nativeAudioConflict?"banner show":"banner";}\n' +
        '    $("stPid").textContent=h.musePid?String(h.musePid)+(h.reapplyCount?" (reapplied "+h.reapplyCount+"x)":""):"-";\n' +
        '    $("stOut").textContent=h.output||"-";\n' +
        '    var spFmt=h.spdifFormat&&h.spdifFormat!=="unknown"?h.spdifFormat:"-";\n' +
        '    var pt=h.passThrough&&h.passThrough!=="unknown"?h.passThrough:"-";\n' +
        '    $("stSpdif").textContent=spFmt==="-"&&pt==="-"?"-":(spFmt+" · Pass-Through: "+pt);\n' +
        '    var gs=h.tvDspGuardState||(c.enabled===false||c.tvDspGuardMode==="off"?"off":"standby");\n' +
        '    var gChip=$("stGuard");\n' +
        '    gChip.textContent=gs+(h.tvDspGuardDetail?" ("+h.tvDspGuardDetail+")":"");\n' +
        '    gChip.className="chip "+(gs==="active"?"ok":(gs==="standby"?"warn":""));\n' +
        '    var outM=(h.effectiveOutputMode||c.outputMode)==="stereo-downmix"?"2.0 ":"";\n' +
        '    var dspText="-";\n' +
        '    if(c.enabled===false){dspText="Stock (Disabled)";}\n' +
        '    else if(d.helper){\n' +
        '      if(h.effectiveDsp){dspText="F32LE "+outM+"+"+h.effectiveBaseGainDb+"dB / FC+"+h.effectiveDialogBoostDb+"dB"+(h.effectiveLimiter?" +Lim":"");}\n' +
        '      else{dspText=(outM?"24-bit 2.0 Downmix":"24-bit Exact (Bypass)")+" ("+(h.effectiveReason||"bypass")+")";}\n' +
        '    }\n' +
        '    $("stDsp").textContent=dspText;\n' +
        '    var hr=d.httpRouting||{};\n' +
        '    var httpTxt="-";\n' +
        '    if(hr.mounted){httpTxt=hr.ppAllowAllHttpApps===false?"muse-server (RAM bind)":"Mounted (allowHttp="+String(hr.ppAllowAllHttpApps)+")";}\n' +
        '    else if(hr.ppAllowAllHttpApps===false){httpTxt="muse-server (Stock)";}\n' +
        '    else if(hr.ppAllowAllHttpApps===true){httpTxt="PlusPlayer (Stock)";}\n' +
        '    $("stHttp").textContent=httpTxt;\n' +
        '    var w=d.wrt||{};\n' +
        '    $("stWrt").textContent=w.mounted?"Active (RAM CDP)":(w.isStock?"Off (Stock)":"Off");\n' +
        '    if(!preserveForm){\n' +
        '      $("cfgEnabled").checked=c.enabled!==false;\n' +
        '      $("cfgExtraDialog").checked=c.extraDialog===true;\n' +
        '      $("cfgHttpRoute").checked=c.routeHttpToMuse!==false;\n' +
        '      $("cfgOutputMode").value=c.outputMode||"auto-mch";\n' +
        '      $("cfgGuard").value=c.tvDspGuardMode||"full";\n' +
        '      $("cfgNight").checked=c.nightMode===true;\n' +
        '      $("cfgGain").value=String(c.tvParityGainDb||0);$("valGain").textContent=String(c.tvParityGainDb||0);\n' +
        '      $("cfgDialog").value=String(c.dialogBoostDb||0);$("valDialog").textContent=String(c.dialogBoostDb||0);\n' +
        '      $("cfgLimiter").checked=c.limiterEnabled!==false;\n' +
        '      $("cfgEarc").value=c.earcDspMode||"bit-exact";\n' +
        '      $("cfgFr").value=String(c.fastRenderingMs!=null?c.fastRenderingMs:40);\n' +
        '      $("cfgVod").checked=c.vodBufferTuning!==false;\n' +
        '      var ringMb=Math.round((c.httpMaxRingBufferBytes||33554432)/1048576);\n' +
        '      $("cfgRingMb").value=String(ringMb);\n' +
        '      $("cfgBufSec").value=String(c.httpBufferingTimeSec!=null?c.httpBufferingTimeSec:3.0);\n' +
        '      $("cfgWrt").checked=c.wrtDeviceProfile===true;\n' +
        '      updatePresetButtons(computeActivePreset(c,lastOutput));\n' +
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
        '    return req("config",{method:"POST",headers:{"Content-Type":"application/json"},body:JSON.stringify(payload)})\n' +
        '      .then(function(d){dirty=false;render(d,false);setMsg(okText||"Settings applied.");})\n' +
        '      .catch(function(e){setMsg("Save failed: "+e.message);return refresh(true,false);});\n' +
        '  }\n' +
        '  function applyPreset(id){\n' +
        '    var ext=isExtOutput(lastOutput);\n' +
        '    var p=null;\n' +
        '    if(id==="preset.cinema")p={enabled:true,tvParityGainDb:6,dialogBoostDb:0,limiterEnabled:true,nightMode:false};\n' +
        '    else if(id==="preset.dialog"){p={enabled:true,tvParityGainDb:6,dialogBoostDb:6,limiterEnabled:true,nightMode:false};if(ext)p.earcDspMode="keep-dsp";}\n' +
        '    else if(id==="preset.night"){p={enabled:true,tvParityGainDb:3,dialogBoostDb:3,limiterEnabled:true,nightMode:true};if(ext)p.earcDspMode="keep-dsp";}\n' +
        '    else if(id==="preset.bitexact")p={enabled:true,tvParityGainDb:0,dialogBoostDb:0,extraDialog:false,limiterEnabled:false,nightMode:false,earcDspMode:"bit-exact"};\n' +
        '    else if(id==="preset.off")p={enabled:false};\n' +
        '    if(p)postConfig(p,"Preset applied.");\n' +
        '  }\n' +
        '  var dirtyIds=["cfgEnabled","cfgExtraDialog","cfgHttpRoute","cfgOutputMode","cfgGuard","cfgNight","cfgGain","cfgDialog","cfgLimiter","cfgEarc","cfgFr","cfgVod","cfgRingMb","cfgBufSec","cfgWrt"];\n' +
        '  for(var i=0;i<dirtyIds.length;i++){\n' +
        '    $(dirtyIds[i]).addEventListener("change",function(){dirty=true;});\n' +
        '  }\n' +
        '  $("cfgGain").addEventListener("input",function(){dirty=true;$("valGain").textContent=this.value;});\n' +
        '  $("cfgDialog").addEventListener("input",function(){dirty=true;$("valDialog").textContent=this.value;});\n' +
        '  $("btnPresetCinema").addEventListener("click",function(){applyPreset("preset.cinema");});\n' +
        '  $("btnPresetDialog").addEventListener("click",function(){applyPreset("preset.dialog");});\n' +
        '  $("btnPresetNight").addEventListener("click",function(){applyPreset("preset.night");});\n' +
        '  $("btnPresetBitExact").addEventListener("click",function(){applyPreset("preset.bitexact");});\n' +
        '  $("btnPresetOff").addEventListener("click",function(){applyPreset("preset.off");});\n' +
        '  $("btnRefresh").addEventListener("click",function(){dirty=false;refresh(false,false);});\n' +
        '  $("btnSave").addEventListener("click",function(){\n' +
        '    var ringMb=Number($("cfgRingMb").value);\n' +
        '    var payload={\n' +
        '      enabled:$("cfgEnabled").checked,\n' +
        '      extraDialog:$("cfgExtraDialog").checked,\n' +
        '      routeHttpToMuse:$("cfgHttpRoute").checked,\n' +
        '      outputMode:$("cfgOutputMode").value,\n' +
        '      tvDspGuardMode:$("cfgGuard").value,\n' +
        '      nightMode:$("cfgNight").checked,\n' +
        '      tvParityGainDb:Number($("cfgGain").value),\n' +
        '      dialogBoostDb:Number($("cfgDialog").value),\n' +
        '      limiterEnabled:$("cfgLimiter").checked,\n' +
        '      earcDspMode:$("cfgEarc").value,\n' +
        '      fastRenderingMs:Number($("cfgFr").value),\n' +
        '      vodBufferTuning:$("cfgVod").checked,\n' +
        '      httpMaxRingBufferBytes:(isNaN(ringMb)?32:ringMb)*1048576,\n' +
        '      httpBufferingTimeSec:Number($("cfgBufSec").value),\n' +
        '      wrtDeviceProfile:$("cfgWrt").checked\n' +
        '    };\n' +
        '    postConfig(payload,"Settings applied.");\n' +
        '  });\n' +
        '  $("btnVerify").addEventListener("click",function(){\n' +
        '    setMsg("Verifying disk & r-xp integrity...");\n' +
        '    req("verify",{method:"POST"}).then(function(r){setMsg(r.message?("Verify: "+r.message):("Verify: ok="+r.ok+" diskFw="+r.firmwareDiskOk+" allRxpStock="+r.allRxpStock));}).catch(function(e){setMsg("Verify error: "+e.message);});\n' +
        '  });\n' +
        '  $("btnRestore").addEventListener("click",function(){\n' +
        '    setMsg("Restoring stock...");\n' +
        '    req("restore",{method:"POST"}).then(function(r){dirty=false;setMsg("Restored: "+(r.message||r.ok));return refresh(true,false);}).catch(function(e){setMsg("Restore error: "+e.message);});\n' +
        '  });\n' +
        '  if(typeof setInterval==="function"){pollTimer=setInterval(function(){refresh(true,true);},3000);}\n' +
        '  refresh(false,false);\n' +
        '})();\n' +
        '</script>\n' +
        '</body>\n' +
        '</html>\n';
}

module.exports = {
    renderPage: renderPage
};
