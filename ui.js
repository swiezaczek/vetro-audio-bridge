'use strict';

var PAGE = '<!doctype html><meta charset="utf-8"><meta name="color-scheme" content="light dark">' +
    '<meta name="viewport" content="width=device-width,initial-scale=1">' +
    '<style>body{font:15px system-ui;margin:16px;max-width:48rem}h2{margin:0 0 4px}' +
    '.sub{opacity:.75;margin-bottom:14px}.row{display:flex;gap:8px;flex-wrap:wrap;margin:12px 0;align-items:center}' +
    'label.sw{display:flex;gap:10px;align-items:flex-start;margin:12px 0}' +
    'label.sw input{margin-top:3px;width:18px;height:18px}' +
    'button,select,input[type=number]{font:inherit;padding:6px 12px}' +
    '.danger{background:#c0392b;color:#fff;border:0;border-radius:4px}' +
    'table{border-collapse:collapse;width:100%;margin:10px 0}' +
    'td{padding:5px 10px 5px 0;vertical-align:top;border-bottom:1px solid rgba(128,128,128,.2)}' +
    'td:first-child{opacity:.7;white-space:nowrap;width:165px}#msg{min-height:1.4em;margin:8px 0}' +
    '.err{color:#c0392b}pre{font:12px monospace;background:rgba(128,128,128,.12);padding:8px;overflow:auto;max-height:160px}</style>' +
    '<body><h2>Lossless Audio Bridge</h2>' +
    '<div class="sub">Sanctioned Tizen 9 lossless decoder (DTS-HD MA, DTS:X, Dolby TrueHD, hi-res FLAC/PCM &rarr; DEC1 MCH PCM) for NuvioTVSmart.</div>' +
    '<label class="sw"><input type="checkbox" id="enabled"><span><b>Enable Lossless Audio Bridge (port 8103)</b><br>' +
    'When off, port 8103 stays closed and Nuvio falls back cleanly.</span></label>' +
    '<div class="row">' +
    '<label>Output Mode <select id="outputMode"><option value="auto-mch">Auto MCH (5.1 / 7.1)</option><option value="stereo-downmix">Stereo Downmix</option></select></label>' +
    '<label>PCM Gain <input type="range" id="gainTrimDb" min="-10" max="10" step="1" value="0" style="width:160px;vertical-align:middle"> <b id="gainTrimVal">0 dB (Standard)</b></label>' +
    '<label>A/V Offset (ms) <input type="number" id="avOffsetMs" min="-300" max="300" step="10" style="width:82px"></label>' +
    '<label>Idle TTL (s) <select id="idleTimeoutSec"><option value="15">15s</option><option value="60">60s</option><option value="180">180s</option></select></label>' +
    '<button id="saveCfg">Save</button>' +
    '</div>' +
    '<div class="row">' +
    '<button id="refresh">Refresh</button>' +
    '<button id="platCheck">Platform Check</button>' +
    '<button id="restoreAlsa" class="danger">Restore TV Audio (ALSA)</button>' +
    '</div>' +
    '<div id="msg"></div>' +
    '<table>' +
    '<tr><td>Enabled</td><td id="s_en">-</td></tr>' +
    '<tr><td>Endpoint</td><td id="s_ep">-</td></tr>' +
    '<tr><td>Platform Support</td><td id="s_pl">-</td></tr>' +
    '<tr><td>Daemon (.NET 6)</td><td id="s_dm">-</td></tr>' +
    '<tr><td>Active Stream</td><td id="s_tr">-</td></tr>' +
    '<tr><td>Output Format</td><td id="s_of">-</td></tr>' +
    '<tr><td>Sync / Buffer</td><td id="s_sy">-</td></tr>' +
    '<tr><td>ALSA Mixer</td><td id="s_al">-</td></tr>' +
    '<tr><td>Last Error</td><td id="s_er">-</td></tr>' +
    '</table>' +
    '<pre id="logs"></pre>' +
    '<script>' +
    'function $(i){return document.getElementById(i)}' +
    'function say(t,bad){var m=$("msg");m.textContent=t||"";m.className=bad?"err":""}' +
    'var busy=false,cfgDirty=false;' +
    'function fmtGain(v){var n=Math.max(-10,Math.min(10,Math.round(Number(v)||0)));if(n===0)return "0 dB (Standard)";if(n===-10)return "-10 dB (Bit-Exact)";return (n>0?"+":"")+n+" dB";}' +
    '["outputMode","avOffsetMs","idleTimeoutSec"].forEach(function(id){$(id).onchange=function(){cfgDirty=true;}});' +
    '$("gainTrimDb").oninput=function(){cfgDirty=true;$("gainTrimVal").textContent=fmtGain($("gainTrimDb").value);};' +
    '$("gainTrimDb").onchange=function(){var g=Number($("gainTrimDb").value||0);$("gainTrimVal").textContent=fmtGain(g);say("Applying PCM Gain "+fmtGain(g)+"...");' +
    'fetch("config",{method:"POST",headers:{"Content-Type":"text/plain"},body:JSON.stringify({gainTrimDb:g})})' +
    '.then(function(r){return r.json()}).then(function(d){cfgDirty=false;say(d.ok?("PCM Gain: "+fmtGain(g)):(d.error||"Failed"),!d.ok);if(d.status)show(d.status);else poll();},function(){say("Gain update failed",true);})};' +
    'function show(d){' +
    'if(!busy){$("enabled").checked=d.enabled!==false;}' +
    'if(!cfgDirty&&d.config){var gt=Number(d.config.gainTrimDb||0);$("outputMode").value=d.config.outputMode||"auto-mch";$("gainTrimDb").value=String(gt);$("gainTrimVal").textContent=fmtGain(gt);$("avOffsetMs").value=String(d.config.avOffsetMs||0);$("idleTimeoutSec").value=String(d.config.idleTimeoutSec||60);}' +
    '$("s_en").textContent=d.enabled===false?"disabled":"enabled";' +
    '$("s_ep").textContent=d.listening?("http://"+d.host+":"+d.port+" ("+d.mode+")"):"stopped";' +
    'var pr=d.platformReport;$("s_pl").textContent=pr?(pr.supported?"SUPPORTED (DEC1 + libav* ok)":"UNSUPPORTED: "+(pr.error||(pr.missingSymbols||[]).join(", "))):"pending";' +
    '$("s_dm").textContent=d.daemonRunning?"RUNNING (warm)":"idle (0 MB RAM)";' +
    'var ses=d.activeSession;var tr=ses&&ses.track;' +
    '$("s_tr").textContent=tr?(tr.codecName+" "+(tr.sampleRate||0)+" Hz "+tr.channels+"ch ["+(ses.state||"")+"]"):"none";' +
    'var of=ses&&ses.outputFormat;$("s_of").textContent=of?(of.sampleRate+" Hz / "+of.bitDepth+"-bit / "+of.channels+"ch ("+of.mode+")"):"-";' +
    '$("s_sy").textContent=ses?("drift "+ses.driftMs+" ms | buf "+ses.bufferedMs+" ms | ur "+ses.underruns+" | gain "+fmtGain(ses.gainTrimDb||0)+(ses.gainDb>0?(" + boost "+ses.gainDb+" dB"):"")+(ses.httpBufKB!=null?(" | net "+(ses.httpBufKB/1024).toFixed(1)+" MB"):"")):"-";' +
    'var al=d.lastAlsa;$("s_al").textContent=al?("source="+al.sourceSelect+" mute="+al.mainOutMute):"-";' +
    '$("s_er").textContent=d.lastError||"none";' +
    '$("logs").textContent=(d.logs||[]).join("\\n");' +
    '}' +
    'function poll(){fetch("status").then(function(r){return r.json()}).then(show).catch(function(){say("Status failed",true)})}' +
    '$("enabled").onchange=function(){busy=true;var on=$("enabled").checked;say(on?"Starting...":"Stopping...");' +
    'fetch("toggle",{method:"POST",headers:{"Content-Type":"text/plain"},body:JSON.stringify({enabled:on})})' +
    '.then(function(r){return r.json()}).then(function(d){busy=false;say(d.ok?(on?"Enabled.":"Disabled."):(d.error||"Failed"),!d.ok);if(d.status)show(d.status);else poll();},function(){busy=false;say("Request failed",true);poll();})};' +
    '$("saveCfg").onclick=function(){say("Saving config...");' +
    'fetch("config",{method:"POST",headers:{"Content-Type":"text/plain"},body:JSON.stringify({outputMode:$("outputMode").value,gainTrimDb:Number($("gainTrimDb").value||0),avOffsetMs:Number($("avOffsetMs").value||0),idleTimeoutSec:Number($("idleTimeoutSec").value||60)})})' +
    '.then(function(r){return r.json()}).then(function(d){cfgDirty=false;say(d.ok?"Saved.":(d.error||"Failed"),!d.ok);if(d.status)show(d.status);else poll();},function(){say("Save failed",true);})};' +
    '$("platCheck").onclick=function(){say("Checking platform...");' +
    'fetch("platform-check",{method:"POST",headers:{"Content-Type":"text/plain"},body:"{}"})' +
    '.then(function(r){return r.json()}).then(function(d){say(d.supported?"Platform supported.":"Platform check failed",!d.supported);if(d.status)show(d.status);else poll();},function(){say("Check failed",true);})};' +
    '$("restoreAlsa").onclick=function(){say("Restoring TV ALSA...");' +
    'fetch("restore-alsa",{method:"POST",headers:{"Content-Type":"text/plain"},body:"{}"})' +
    '.then(function(r){return r.json()}).then(function(d){say(d.ok?"TV Audio ALSA restored.":"Restore failed",!d.ok);if(d.status)show(d.status);else poll();},function(){say("Restore failed",true);})};' +
    '$("refresh").onclick=function(){say("");poll()};' +
    'poll();setInterval(poll,3000);' +
    '</script></body>';

module.exports = {
    PAGE: PAGE
};
