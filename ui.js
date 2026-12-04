'use strict';

var PAGE = '<!doctype html><meta charset="utf-8"><meta name="color-scheme" content="light dark">' +
    '<meta name="viewport" content="width=device-width,initial-scale=1">' +
    '<style>body{font:15px system-ui;margin:16px;max-width:48rem}h2{margin:0 0 4px}' +
    '.sub{opacity:.75;margin-bottom:14px}.row{display:flex;gap:8px;flex-wrap:wrap;margin:12px 0;align-items:center}' +
    '.presets{display:flex;gap:6px;flex-wrap:wrap;margin:12px 0;align-items:center}' +
    '.pbtn{border:1px solid rgba(128,128,128,.45);border-radius:6px;background:transparent;color:inherit;cursor:pointer;padding:6px 12px}' +
    '.pbtn.on{background:#1f6feb;border-color:#1f6feb;color:#fff;font-weight:600}' +
    '.pbtn.boost{margin-left:6px;border-style:dashed}' +
    '.pbtn.boost.on{background:#d97706;border-color:#d97706;border-style:solid;color:#fff;font-weight:600}' +
    'label.sw{display:flex;gap:10px;align-items:flex-start;margin:12px 0}' +
    'label.sw input{margin-top:3px;width:18px;height:18px}' +
    'button,select,input[type=number],input[type=text]{font:inherit;padding:6px 12px}' +
    '.danger{background:#c0392b;color:#fff;border:0;border-radius:4px}' +
    '.primary{background:#1f6feb;color:#fff;border:0;border-radius:4px;cursor:pointer}' +
    'table{border-collapse:collapse;width:100%;margin:10px 0}' +
    'td{padding:5px 10px 5px 0;vertical-align:top;border-bottom:1px solid rgba(128,128,128,.2)}' +
    'td:first-child{opacity:.7;white-space:nowrap;width:165px}#msg{min-height:1.4em;margin:8px 0}' +
    '.err{color:#c0392b}pre{font:12px monospace;background:rgba(128,128,128,.12);padding:8px;overflow:auto;max-height:160px}' +
    '.dbg-box{margin-top:18px;padding:12px;border:1px solid rgba(128,128,128,.35);border-radius:8px}' +
    '.dbg-box h3{margin:0 0 6px;font-size:16px;display:flex;gap:8px;align-items:center;flex-wrap:wrap}' +
    '.dbg-badge{font-size:12px;padding:2px 8px;border-radius:10px;background:rgba(128,128,128,.2)}' +
    '.dbg-badge.on{background:#1f6feb;color:#fff}' +
    '.dbg-steps{font-size:13px;opacity:.85;margin:6px 0 10px;line-height:1.45}' +
    '.anom{font-size:12px;padding:4px 8px;margin:4px 0;border-radius:4px;background:rgba(128,128,128,.14)}' +
    '.anom.CRIT{background:rgba(192,57,43,.2);border-left:3px solid #c0392b}' +
    '.anom.WARN{background:rgba(217,119,6,.2);border-left:3px solid #d97706}' +
    '.anom.INFO{background:rgba(31,111,235,.15);border-left:3px solid #1f6feb}' +
    '#dbgOut{width:100%;box-sizing:border-box;min-height:200px;font:12px monospace;margin-top:8px;padding:8px;background:rgba(128,128,128,.08);color:inherit;border:1px solid rgba(128,128,128,.3);border-radius:4px}</style>' +
    '<body><h2>Lossless Audio Bridge</h2>' +
    '<div class="sub">Sanctioned Tizen 9 lossless decoder (DTS-HD MA, DTS:X, Dolby TrueHD, hi-res FLAC/PCM &rarr; DEC1 MCH PCM) for NuvioTVSmart.</div>' +
    '<label class="sw"><input type="checkbox" id="enabled"><span><b>Enable Lossless Audio Bridge (port 8103)</b><br>' +
    'When off, port 8103 stays closed and Nuvio falls back cleanly.</span></label>' +
    '<label class="sw"><input type="checkbox" id="smartCardMode"><span><b>Smart Card Mode (TV Sound when idle)</b><br>' +
    'When on, the Control Center card shows TV Sound controls on TV speakers while idle, auto-hides on external audio (eARC/ARC/Optical/BT) while idle, and switches to Audio Bridge presets during lossless playback. When off, the card hides while idle.<span id="smartCardNote"></span></span></label>' +
    '<div class="presets" id="presetBar">' +
    '<button type="button" class="pbtn" id="p_standard" data-preset="standard" aria-pressed="false">Standard</button>' +
    '<button type="button" class="pbtn" id="p_cinema" data-preset="cinema" aria-pressed="false">Cinema</button>' +
    '<button type="button" class="pbtn" id="p_night" data-preset="night" aria-pressed="false">Night</button>' +
    '<button type="button" class="pbtn" id="p_bitexact" data-preset="bit-exact" aria-pressed="false">Bit-Exact</button>' +
    '<button type="button" class="pbtn boost" id="p_dialog_extra" aria-pressed="false">Extra Dialog +3 dB: Off</button>' +
    '</div>' +
    '<div class="row">' +
    '<label>Output Mode <select id="outputMode"><option value="auto-mch">Auto MCH (5.1 / 7.1)</option><option value="stereo-downmix">Stereo Downmix</option></select></label>' +
    '<label>PCM Gain <input type="range" id="gainTrimDb" min="-10" max="10" step="1" value="0" style="width:160px;vertical-align:middle"> <b id="gainTrimVal">0 dB (Standard)</b></label>' +
    '</div>' +
    '<div class="row">' +
    '<label>Dialog Boost <select id="dialogBoostDb"><option value="0">0 dB (Off)</option><option value="3">+3 dB</option><option value="6">+6 dB</option><option value="9">+9 dB</option></select></label>' +
    '<label>Night Mode <select id="nightMode"><option value="off">Off</option><option value="light">Light (Cinema DRC)</option><option value="strong">Strong (Late Night)</option></select></label>' +
    '<label>eARC DSP <select id="earcDspMode"><option value="bit-exact">Auto Bit-Exact</option><option value="keep-dsp">Keep Dialog/Night</option><option value="off">Always Apply DSP</option></select></label>' +
    '<label>TV DSP Guard <select id="tvDspGuard"><option value="full">Full (Standard + No AI/AutoVol)</option><option value="keep-tone">Keep Tone (No AI/AutoVol)</option><option value="off">Off (Leave TV DSP)</option></select></label>' +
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
    '<tr><td>Cinema DSP</td><td id="s_dsp">-</td></tr>' +
    '<tr><td>Sync / Buffer</td><td id="s_sy">-</td></tr>' +
    '<tr><td>ALSA Mixer</td><td id="s_al">-</td></tr>' +
    '<tr><td>Last Error</td><td id="s_er">-</td></tr>' +
    '</table>' +
    '<pre id="logs"></pre>' +
    '<div class="dbg-box">' +
    '<h3>Full Debug &amp; Log Export (eARC / Diagnostics) <span id="debugBadge" class="dbg-badge">OFF (Blackbox only)</span></h3>' +
    '<label class="sw"><input type="checkbox" id="debugMode"><span><b>Enable Full Debug Mode (auto-off after 4h)</b><br>' +
    'Records full sync timeline, persistent JSONL traces, and in-playback eARC/ALSA/dmesg snapshots.</span></label>' +
    '<div class="dbg-steps"><b>How to share eARC/audio logs:</b> 1) Enable Full Debug &rarr; 2) Play the problematic track for 10-20s (optional: click <b>Capture Live Snapshot</b> while audio is playing) &rarr; 3) Fill Soundbar/AVR &amp; Symptom below &rarr; 4) Click <b>Export Debug Report</b> and copy the text or open the Download URL in a new tab.<br>' +
    '<i>Privacy: private Debrid URLs, tokens, headers, LAN IPs, and MAC addresses are automatically redacted.</i></div>' +
    '<div class="row">' +
    '<label style="flex:1;min-width:210px">Soundbar / AVR / TV Setup <input type="text" id="dbgSetup" maxlength="120" placeholder="e.g. Samsung Q990D via eARC / Denon AVR" style="width:100%;box-sizing:border-box;margin-top:4px"></label>' +
    '<label style="flex:1;min-width:210px">What happened? <input type="text" id="dbgSymptom" maxlength="200" placeholder="e.g. No sound on TrueHD 7.1 / Stereo 2.0 only / Lip-sync lag" style="width:100%;box-sizing:border-box;margin-top:4px"></label>' +
    '</div>' +
    '<div class="row">' +
    '<button type="button" id="dbgSnap">Capture Live Snapshot</button>' +
    '<button type="button" id="dbgExport" class="primary">Export Debug Report</button>' +
    '<button type="button" id="dbgCopy">Copy Report</button>' +
    '<button type="button" id="dbgSelect">Select All</button>' +
    '<button type="button" id="dbgCopyUrl">Copy Download URL</button>' +
    '<button type="button" id="dbgClear">Clear Debug Logs</button>' +
    '</div>' +
    '<div id="dbgAnomalies"></div>' +
    '<div id="dbgMeta" class="sub" style="margin:6px 0"></div>' +
    '<div class="row" style="margin:6px 0"><label style="width:100%">Direct Download URL (open in new tab or curl): <input type="text" id="dbgUrl" readonly style="width:100%;box-sizing:border-box;margin-top:4px;font:12px monospace"></label></div>' +
    '<textarea id="dbgOut" readonly placeholder="Click Export Debug Report to generate the AI-ready diagnostic report..."></textarea>' +
    '</div>' +
    '<script>' +
    'function $(i){return document.getElementById(i)}' +
    'function say(t,bad){var m=$("msg");m.textContent=t||"";m.className=bad?"err":""}' +
    'var busy=false,dspDirty=false,formDirty=false,isExtSession=false;' +
    'var PRESETS={' +
    'standard:{el:"p_standard",name:"Standard",baseDialogDb:0,nightMode:"off",bitExact:false},' +
    'cinema:{el:"p_cinema",name:"Cinema",baseDialogDb:3,nightMode:"light",bitExact:false},' +
    'night:{el:"p_night",name:"Night",baseDialogDb:3,nightMode:"strong",bitExact:false},' +
    '"bit-exact":{el:"p_bitexact",name:"Bit-Exact",baseDialogDb:0,nightMode:"off",bitExact:true}' +
    '};' +
    'function baseDialogForNm(nm){return (nm==="light"||nm==="strong")?3:0;}' +
    'function isExtBitExactUi(gt,dlg,nm,em){return em==="bit-exact"||(gt===-10&&dlg===0&&nm==="off")||(em==="keep-dsp"&&nm==="off"&&dlg===0);}' +
    'function fmtGain(v,dlg,nm,cg){var n=Math.max(-10,Math.min(10,Math.round(Number(v)||0)));if(n===0)return "0 dB (Standard)";if(n===-10){var pure=(Number(dlg||0)===0&&(!nm||nm==="off")&&!(Number(cg||0)>0.05));return pure?"-10 dB (Bit-Exact)":"-10 dB (0 dB gain)";}return (n>0?"+":"")+n+" dB";}' +
    'function activePresetKey(gt,dlg,nm,em){if(isExtSession){if(isExtBitExactUi(gt,dlg,nm,em))return "bit-exact";if(em!=="keep-dsp")return "";if(nm==="light"&&(dlg===3||dlg===6))return "cinema";if(nm==="strong"&&(dlg===3||dlg===6))return "night";return "";}if(gt===-10&&dlg===0&&nm==="off")return "bit-exact";if(gt<0)return "";if(nm==="off"&&(dlg===0||dlg===3))return "standard";if(nm==="light"&&(dlg===3||dlg===6))return "cinema";if(nm==="strong"&&(dlg===3||dlg===6))return "night";return "";}' +
    'function syncPresets(gt,dlg,nm,em){var curEm=em||$("earcDspMode").value||"bit-exact";var ps=$("p_standard");if(ps&&ps.style)ps.style.display=isExtSession?"none":"";var act=activePresetKey(gt,dlg,nm,curEm);var keys=["standard","cinema","night","bit-exact"];for(var i=0;i<keys.length;i++){var k=keys[i];var b=$(PRESETS[k].el);if(!b)continue;var on=(k===act);b.className=on?"pbtn on":"pbtn";b.setAttribute("aria-pressed",on?"true":"false");}var bb=$("p_dialog_extra");if(bb){var dOn=isExtSession?(!isExtBitExactUi(gt,dlg,nm,curEm)&&dlg>baseDialogForNm(nm)):(!(gt===-10&&dlg===0&&nm==="off")&&dlg>baseDialogForNm(nm));bb.className=dOn?"pbtn boost on":"pbtn boost";bb.setAttribute("aria-pressed",dOn?"true":"false");bb.textContent=dOn?"Extra Dialog +3 dB: On":"Extra Dialog +3 dB: Off";}}' +
    'function refreshGainUi(){var g=Number($("gainTrimDb").value||0);var dlg=Number($("dialogBoostDb").value||0);var nm=$("nightMode").value||"off";var em=$("earcDspMode").value||"bit-exact";$("gainTrimVal").textContent=fmtGain(g,dlg,nm);syncPresets(g,dlg,nm,em);}' +
    'function postCfg(patch,msg,clearForm){dspDirty=true;say(msg||"Applying...");fetch("config",{method:"POST",headers:{"Content-Type":"text/plain"},body:JSON.stringify(patch)}).then(function(r){return r.json()}).then(function(d){dspDirty=false;if(clearForm&&d.ok)formDirty=false;say(d.ok?(msg||"Saved."):(d.error||"Failed"),!d.ok);if(d.status)show(d.status);else poll();},function(){dspDirty=false;say("Update failed",true);poll();});}' +
    '$("avOffsetMs").oninput=function(){formDirty=true;};' +
    '["avOffsetMs","idleTimeoutSec"].forEach(function(id){$(id).onchange=function(){formDirty=true;}});' +
    '$("smartCardMode").onchange=function(){var sm=Boolean($("smartCardMode").checked);postCfg({smartCardMode:sm},sm?"Smart Card Mode: ON (TV Sound when idle)":"Smart Card Mode: OFF (hide when idle)");};' +
    '$("outputMode").onchange=function(){var om=$("outputMode").value||"auto-mch";postCfg({outputMode:om},"Output Mode: "+(om==="stereo-downmix"?"Stereo Downmix":"Auto MCH (5.1 / 7.1)"));};' +
    '$("gainTrimDb").oninput=function(){dspDirty=true;refreshGainUi();};' +
    '$("gainTrimDb").onchange=function(){var g=Number($("gainTrimDb").value||0);var dlg=Number($("dialogBoostDb").value||0);var nm=$("nightMode").value||"off";refreshGainUi();postCfg({gainTrimDb:g},"PCM Gain: "+fmtGain(g,dlg,nm));};' +
    '$("dialogBoostDb").onchange=function(){var db=Number($("dialogBoostDb").value||0);refreshGainUi();postCfg({dialogBoostDb:db},"Dialog Boost: +"+db+" dB");};' +
    '$("nightMode").onchange=function(){var nm=$("nightMode").value||"off";refreshGainUi();postCfg({nightMode:nm},"Night Mode: "+nm);};' +
    '$("earcDspMode").onchange=function(){var em=$("earcDspMode").value||"bit-exact";refreshGainUi();postCfg({earcDspMode:em},"eARC DSP: "+em);};' +
    '$("tvDspGuard").onchange=function(){var tg=$("tvDspGuard").value||"full";postCfg({tvDspGuard:tg},"TV DSP Guard: "+tg);};' +
    '(function(){var keys=["standard","cinema","night","bit-exact"];for(var i=0;i<keys.length;i++){(function(k){var p=PRESETS[k];$(p.el).onclick=function(){var curG=Number($("gainTrimDb").value||0);var curDlg=Number($("dialogBoostDb").value||0);var curNm=$("nightMode").value||"off";var curEm=$("earcDspMode").value||"bit-exact";if(isExtSession){if(p.bitExact||k==="standard"){postCfg({earcDspMode:"bit-exact",dialogBoostDb:0,nightMode:"off"},"Preset: Bit-Exact");return;}if(k==="cinema"||k==="night"){var keepExtExtra=!isExtBitExactUi(curG,curDlg,curNm,curEm)&&curDlg>baseDialogForNm(curNm);var nextExtDlg=p.baseDialogDb+(keepExtExtra?3:0);postCfg({earcDspMode:"keep-dsp",dialogBoostDb:nextExtDlg,nightMode:p.nightMode},"Preset: "+p.name+(keepExtExtra?" (Extra Dialog +3 dB)":""));return;}}if(p.bitExact){postCfg({gainTrimDb:-10,dialogBoostDb:0,nightMode:"off"},"Preset: Bit-Exact");return;}var curKey=activePresetKey(curG,curDlg,curNm,curEm);var keepExtra=Boolean(curKey&&curKey!=="bit-exact"&&curDlg>PRESETS[curKey].baseDialogDb);var nextG=curG>=0?curG:0;var nextDlg=p.baseDialogDb+(keepExtra?3:0);postCfg({gainTrimDb:nextG,dialogBoostDb:nextDlg,nightMode:p.nightMode},"Preset: "+p.name+(keepExtra?" (Extra Dialog +3 dB)":""));};})(keys[i]);}})();' +
    '$("p_dialog_extra").onclick=function(){var curG=Number($("gainTrimDb").value||0);var curDlg=Number($("dialogBoostDb").value||0);var curNm=$("nightMode").value||"off";var curEm=$("earcDspMode").value||"bit-exact";if(isExtSession){if(isExtBitExactUi(curG,curDlg,curNm,curEm)){postCfg({earcDspMode:"keep-dsp",dialogBoostDb:3,nightMode:"off"},"Extra Dialog +3 dB: On");return;}if(curNm==="off"){if(curDlg>0){postCfg({earcDspMode:"bit-exact",dialogBoostDb:0,nightMode:"off"},"Extra Dialog +3 dB: Off");}else{postCfg({earcDspMode:"keep-dsp",dialogBoostDb:3,nightMode:"off"},"Extra Dialog +3 dB: On");}return;}var extBase=baseDialogForNm(curNm);var nextExtDlg=curDlg>extBase?extBase:(extBase+3);postCfg({earcDspMode:"keep-dsp",dialogBoostDb:nextExtDlg},nextExtDlg>extBase?"Extra Dialog +3 dB: On":"Extra Dialog +3 dB: Off");return;}if(curG===-10&&curDlg===0&&curNm==="off"){postCfg({gainTrimDb:0,dialogBoostDb:3,nightMode:"off"},"Extra Dialog +3 dB: On");return;}var base=baseDialogForNm(curNm);var nextDlg=curDlg>base?base:(base+3);postCfg({dialogBoostDb:nextDlg},nextDlg>base?"Extra Dialog +3 dB: On":"Extra Dialog +3 dB: Off");};' +
    'function show(d){' +
    'var ses=d.activeSession;var tr=ses&&ses.track;' +
    'isExtSession=Boolean(ses&&(ses.earcActive||ses.arcActive||ses.externalAudioActive||(typeof ses.speakerSelection==="number"&&ses.speakerSelection>0)));' +
    'if(!busy){$("enabled").checked=d.enabled!==false;}' +
    'if(d.config){if(!dspDirty){var gt=Number(d.config.gainTrimDb||0);var dlg=Number(d.config.dialogBoostDb||0);var nm=d.config.nightMode||"off";var em=d.config.earcDspMode||"bit-exact";$("outputMode").value=d.config.outputMode||"auto-mch";$("gainTrimDb").value=String(gt);$("dialogBoostDb").value=String(dlg);$("nightMode").value=nm;$("earcDspMode").value=em;$("tvDspGuard").value=d.config.tvDspGuard||"full";$("smartCardMode").checked=d.config.smartCardMode!==false;$("gainTrimVal").textContent=fmtGain(gt,dlg,nm);syncPresets(gt,dlg,nm,em);}if(!formDirty){$("avOffsetMs").value=String(d.config.avOffsetMs||0);$("idleTimeoutSec").value=String(d.config.idleTimeoutSec||60);}var scn=$("smartCardNote");if(scn){scn.textContent=(d.supportsCardVisibility===false&&d.config.smartCardMode===false)?" (Note: update Vetro to auto-hide when idle)":"";}var dm=Boolean(d.config.debugMode);$("debugMode").checked=dm;var db=$("debugBadge");if(dm){var mins=Math.max(1,Math.round(Number(d.config.debugRemainingSec||0)/60));db.className="dbg-badge on";db.textContent="ON - Recording ("+mins+"m left)";}else{db.className="dbg-badge";db.textContent="OFF (Blackbox only)";}}' +
    '$("s_en").textContent=d.enabled===false?"disabled":"enabled";' +
    '$("s_ep").textContent=d.listening?("http://"+d.host+":"+d.port+" ("+d.mode+")"):"stopped";' +
    'var pr=d.platformReport;$("s_pl").textContent=pr?(pr.supported?"SUPPORTED (DEC1 + libav* ok)":"UNSUPPORTED: "+(pr.error||(pr.missingSymbols||[]).join(", "))):"pending";' +
    '$("s_dm").textContent=d.daemonRunning?"RUNNING (warm)":"idle (0 MB RAM)";' +
    '$("s_tr").textContent=tr?(tr.codecName+" "+(tr.sampleRate||0)+" Hz "+tr.channels+"ch ["+(ses.state||"")+"]"):"none";' +
    'var of=ses&&ses.outputFormat;$("s_of").textContent=of?(of.sampleRate+" Hz / "+of.bitDepth+"-bit / "+of.channels+"ch ("+of.mode+")"):"-";' +
    'var extTag=ses?(ses.earcActive?" [eARC]":(ses.arcActive?" [ARC]":(isExtSession?" [External]":""))):"";' +
    '$("s_dsp").textContent=ses?(ses.bitExactActive?("Bit-Exact (0 dB)"+(ses.earcActive?" [eARC auto]":extTag)):("eff +"+(ses.effectiveGainDb||0)+" dB | dialog +"+(ses.effectiveDialogBoostDb||0)+" dB | night="+(ses.effectiveNightMode||"off")+extTag))+(ses.tvDspGuardEngaged?(" | TV guard="+((ses.tvDspGuard)||"full")+" (active)"):""):(d.config?("cfg: gain "+fmtGain(d.config.gainTrimDb,d.config.dialogBoostDb,d.config.nightMode)+" | dialog +"+(d.config.dialogBoostDb||0)+" dB | night="+(d.config.nightMode||"off")+" | eARC="+(d.config.earcDspMode||"bit-exact")+" | TV guard="+(d.config.tvDspGuard||"full")):"-");' +
    '$("s_sy").textContent=ses?("drift "+ses.driftMs+" ms | buf "+ses.bufferedMs+" ms | ur "+ses.underruns+" | gain "+fmtGain(ses.gainTrimDb||0,ses.dialogBoostDb,ses.nightMode,ses.gainDb)+(ses.gainDb>0?(" + boost "+ses.gainDb+" dB"):"")+(ses.httpBufKB!=null?(" | net "+(ses.httpBufKB/1024).toFixed(1)+" MB"):"")):"-";' +
    'var al=d.lastAlsa;$("s_al").textContent=al?("source="+al.sourceSelect+" mute="+al.mainOutMute+(al.earcEnabled!=null?(" | eARC="+al.earcEnabled+" arc="+(al.arcEnabled||"?")+" fmt="+(al.spdifFormat||"?")+" pt="+(al.passThrough||"?")):"")+(al.tvDspGuardEngaged?" | TV-DSP=guarded":"")):"-";' +
    '$("s_er").textContent=d.lastError||"none";' +
    '$("logs").textContent=(d.logs||[]).join("\\n");' +
    '}' +
    'function poll(){fetch("status").then(function(r){if(r&&(r.status===401||r.status===403)){var e=new Error("SESSION_EXPIRED");e.expired=true;throw e;}return r.json()}).then(show).catch(function(e){say(e&&e.expired?"Session expired after Shard update/restart - refresh Vetro Dashboard (F5).":"Status failed",true)})}' +
    '$("enabled").onchange=function(){busy=true;var on=$("enabled").checked;say(on?"Starting...":"Stopping...");' +
    'fetch("toggle",{method:"POST",headers:{"Content-Type":"text/plain"},body:JSON.stringify({enabled:on})})' +
    '.then(function(r){return r.json()}).then(function(d){busy=false;say(d.ok?(on?"Enabled.":"Disabled."):(d.error||"Failed"),!d.ok);if(d.status)show(d.status);else poll();},function(){busy=false;say("Request failed",true);poll();})};' +
    '$("saveCfg").onclick=function(){postCfg({outputMode:$("outputMode").value,gainTrimDb:Number($("gainTrimDb").value||0),dialogBoostDb:Number($("dialogBoostDb").value||0),nightMode:$("nightMode").value||"off",earcDspMode:$("earcDspMode").value||"bit-exact",tvDspGuard:$("tvDspGuard").value||"full",smartCardMode:Boolean($("smartCardMode").checked),avOffsetMs:Number($("avOffsetMs").value||0),idleTimeoutSec:Number($("idleTimeoutSec").value||60)},"Saved.",true);};' +
    '$("platCheck").onclick=function(){say("Checking platform...");' +
    'fetch("platform-check",{method:"POST",headers:{"Content-Type":"text/plain"},body:"{}"})' +
    '.then(function(r){return r.json()}).then(function(d){say(d.supported?"Platform supported.":"Platform check failed",!d.supported);if(d.status)show(d.status);else poll();},function(){say("Check failed",true);})};' +
    '$("restoreAlsa").onclick=function(){say("Restoring TV ALSA...");' +
    'fetch("restore-alsa",{method:"POST",headers:{"Content-Type":"text/plain"},body:"{}"})' +
    '.then(function(r){return r.json()}).then(function(d){say(d.ok?"TV Audio ALSA restored.":"Restore failed",!d.ok);if(d.status)show(d.status);else poll();},function(){say("Restore failed",true);})};' +
    '$("refresh").onclick=function(){say("");poll()};' +
    'function computeDownloadUrl(){try{var h=(typeof location!=="undefined"&&location&&location.href)?String(location.href):"";if(h&&h.indexOf("/api/")>=0){return h.replace(/\\/api\\/.*$/,"/api/debug/download");}}catch(e){}return "debug/download";}' +
    'function tryCopyEl(el,okMsg){if(!el)return false;try{if(typeof el.focus==="function")el.focus();if(typeof el.select==="function")el.select();if(typeof el.setSelectionRange==="function")el.setSelectionRange(0,(el.value||"").length);var ok=typeof document.execCommand==="function"&&document.execCommand("copy");if(ok){say(okMsg||"Copied to clipboard.");return true;}}catch(e){}if(typeof navigator!=="undefined"&&navigator&&navigator.clipboard&&typeof navigator.clipboard.writeText==="function"){navigator.clipboard.writeText(el.value||"").then(function(){say(okMsg||"Copied to clipboard.");},function(){say("Select text and copy manually.",false);});return true;}return false;}' +
    'function renderAnomalies(list){var box=$("dbgAnomalies");if(!box)return;if(!list||!list.length){box.textContent="No automated anomalies detected.";return;}var parts=[];for(var i=0;i<list.length;i++){var a=list[i];parts.push("["+(a.severity||"INFO")+"] "+(a.code||"")+": "+(a.message||""));}box.textContent=parts.join(" | ");}' +
    '$("dbgUrl").value=computeDownloadUrl();' +
    '$("debugMode").onchange=function(){var on=Boolean($("debugMode").checked);say(on?"Enabling Full Debug...":"Disabling Full Debug...");fetch("debug/mode",{method:"POST",headers:{"Content-Type":"text/plain"},body:JSON.stringify({enabled:on})}).then(function(r){return r.json()}).then(function(d){say(d.ok?(on?"Full Debug ON (auto-off in 4h).":"Full Debug OFF."):(d.error||"Failed"),!d.ok);if(d.status)show(d.status);else poll();},function(){say("Debug toggle failed",true);poll();});};' +
    '$("dbgSnap").onclick=function(){say("Capturing live hardware snapshot...");fetch("debug/snapshot",{method:"POST",headers:{"Content-Type":"text/plain"},body:JSON.stringify({label:"MANUAL_LIVE"})}).then(function(r){return r.json()}).then(function(d){say(d.ok?"Live snapshot captured.":"Snapshot failed",!d.ok);if(d.status)show(d.status);},function(){say("Snapshot failed",true);});};' +
    '$("dbgExport").onclick=function(){say("Generating AI-ready debug report...");fetch("debug/export",{method:"POST",headers:{"Content-Type":"text/plain"},body:JSON.stringify({setup:$("dbgSetup").value||"",symptom:$("dbgSymptom").value||""})}).then(function(r){return r.json()}).then(function(d){if(!d||!d.ok){say((d&&d.error)||"Export failed",true);return;}$("dbgOut").value=d.reportText||"";$("dbgUrl").value=computeDownloadUrl();renderAnomalies(d.anomalies||[]);$("dbgMeta").textContent="File: "+(d.filename||"audio-bridge-debug.txt")+" | Size: "+Math.round((d.bytes||0)/1024*10)/10+" KB | Anomalies: "+((d.anomalies||[]).length)+" | sha256: "+(d.sha256||"");if(d.status)show(d.status);if(!tryCopyEl($("dbgOut"),"Report exported & copied to clipboard!"))say("Report exported below. Click Copy Report or open Download URL.",false);},function(){say("Export failed",true);});};' +
    '$("dbgCopy").onclick=function(){if(!$("dbgOut").value){say("Click Export Debug Report first.",true);return;}if(!tryCopyEl($("dbgOut"),"Report copied to clipboard!"))say("Select All and copy manually.",false);};' +
    '$("dbgSelect").onclick=function(){var el=$("dbgOut");if(el){if(typeof el.focus==="function")el.focus();if(typeof el.select==="function")el.select();if(typeof el.setSelectionRange==="function")el.setSelectionRange(0,(el.value||"").length);say("Selected full report.");}};' +
    '$("dbgCopyUrl").onclick=function(){$("dbgUrl").value=computeDownloadUrl();if(!tryCopyEl($("dbgUrl"),"Download URL copied! Open it in a new browser tab or curl."))say("Copy the Download URL field manually.",false);};' +
    '$("dbgClear").onclick=function(){say("Clearing debug logs...");fetch("debug/clear",{method:"POST",headers:{"Content-Type":"text/plain"},body:"{}"}).then(function(r){return r.json()}).then(function(d){$("dbgOut").value="";$("dbgAnomalies").textContent="";$("dbgMeta").textContent="";say(d.ok?"Debug logs cleared.":"Clear failed",!d.ok);if(d.status)show(d.status);},function(){say("Clear failed",true);});};' +
    'poll();setInterval(poll,3000);' +
    '</script></body>';

module.exports = {
    PAGE: PAGE
};
