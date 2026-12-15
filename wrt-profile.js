'use strict';

var crypto = require('crypto');

var STOCK_RUNTIME_PATH = '/usr/share/wrt/app/src/runtime.js';
var STAGE_RUNTIME_PATH = '/tmp/vetro-audio-bridge-runtime.js';
var STOCK_RUNTIME_SHA256 = '02a1f586354562a78d6bd11f2e608cea4bd7f0f03b94a8c919a83fc8fd9abceb';

// Anchor strings verified unique (count === 1) in stock Tizen 9 WRT 28.1.0 runtime.js
var ANCHOR_BW_CREATED = 'i.app.on("browser-window-created",((e,t)=>{';
var ANCHOR_WC_CREATED = 'i.app.on("web-contents-created",((e,t)=>{';
var ANCHOR_READY_SHOW = 'this.mainWindow.once("ready-to-show",(()=>{this.inQuit||(console.log("mainWindow ready-to-show"),this.readyToShow=!0,this.showTimer&&clearTimeout(this.showTimer),this.splashShown?this.hideSplashScreen("first-paint"):this.show())}))';
var ANCHOR_DID_FINISH = 'this.mainWindow.webContents.on("did-finish-load",(()=>{console.log(`webContents did-finish-load, window length is ${this.windowList.length}`),this.loadFinished=!0';
var ANCHOR_INSPECTOR  = 'this.debugPort=t,e.reply(n)';

// Injected inside renderer pre-<head><script> via CDP Page.addScriptToEvaluateOnNewDocument.
// Runs in isolated page world with nodeIntegration: false (typeof require === 'undefined').
function buildInjectedDocumentScript() {
    return '(function(){' +
        'try{' +
        'if(window.__VETRO_AUDIO_BRIDGE_PROFILE__)return;' +
        'var CODEC_RE=/(?:^|[^a-z0-9])(truehd|true-hd|mlp|dts|dtsc|dtse|dtsh|dtsl|dts-hd|dtsx|x-dts|vnd\\.dts)(?:$|[^a-z0-9])/i;' +
        'var origCpt=HTMLMediaElement&&HTMLMediaElement.prototype&&HTMLMediaElement.prototype.canPlayType;' +
        'if(typeof origCpt==="function"){' +
        'HTMLMediaElement.prototype.canPlayType=function(m){' +
        'var r=origCpt.apply(this,arguments);' +
        'if(r)return r;' +
        'if(typeof m==="string"&&CODEC_RE.test(m))return "probably";' +
        'return r;' +
        '};' +
        '}' +
        'var mc=navigator&&navigator.mediaCapabilities;' +
        'if(mc&&typeof mc.decodingInfo==="function"){' +
        'var origDi=mc.decodingInfo.bind(mc);' +
        'mc.decodingInfo=function(cfg){' +
        'return origDi(cfg).then(function(res){' +
        'try{' +
        'if(res&&!res.supported&&cfg&&cfg.type==="file"&&cfg.audio&&typeof cfg.audio.contentType==="string"&&CODEC_RE.test(cfg.audio.contentType)){' +
        'if(!cfg.video)return {supported:true,smooth:true,powerEfficient:true};' +
        'return origDi({type:cfg.type,video:cfg.video}).then(function(vr){return vr&&vr.supported?vr:res;},function(){return res;});' +
        '}' +
        '}catch(_){}' +
        'return res;' +
        '});' +
        '};' +
        '}' +
        'Object.defineProperty(window,"__VETRO_AUDIO_BRIDGE_PROFILE__",{value:Object.freeze({v:1,layer:"0A"}),configurable:false,writable:false});' +
        '}catch(_){}' +
        '})();';
}

function sha256Text(text) {
    return crypto.createHash('sha256').update(String(text || ''), 'utf8').digest('hex');
}

function replaceOnce(src, anchor, replacement, label) {
    var idx = src.indexOf(anchor);
    if (idx < 0) throw new Error('WRT anchor missing: ' + label);
    if (src.indexOf(anchor, idx + anchor.length) >= 0) {
        throw new Error('WRT anchor not unique: ' + label);
    }
    return src.slice(0, idx) + replacement + src.slice(idx + anchor.length);
}

function patchRuntimeSource(stockText) {
    var actualSha = sha256Text(stockText);
    if (actualSha !== STOCK_RUNTIME_SHA256) {
        throw new Error('WRT runtime.js SHA-256 mismatch (OTA fail-closed): got=' + actualSha.slice(0, 16) + ' exp=' + STOCK_RUNTIME_SHA256.slice(0, 16));
    }

    var docScriptJson = JSON.stringify(buildInjectedDocumentScript());
    var out = stockText;

    // 1. Forward BrowserWindow.loadURL -> webContents.loadURL so our gate intercepts main & child windows uniformly
    out = replaceOnce(
        out,
        ANCHOR_BW_CREATED,
        ANCHOR_BW_CREATED + 'try{t.loadURL=function(...a){return t.webContents.loadURL(...a);};}catch(_v0){}',
        'browser-window-created'
    );

    // 2. Attach CDP Page.addScriptToEvaluateOnNewDocument in web-contents-created:
    //    - Main window: about:blank warm-up with _vabWarmingBlank + clearHistory() after real navigation
    //      + deferred ready-to-show flush on real dom-ready/did-finish-load/did-fail-load (Chromium only emits ready-to-show once!)
    //    - Child windows (window.open): non-blocking immediate CDP attach (skipping devtools)
    //    - DevTools coexistence: skip/detach if launchInspectorIfNeeded activated debugPort or external debugger attaches
    var wcHook =
        'try{' +
        'if(!(t.getType&&t.getType()==="devtools")){' +
        'const _selfApp=this;' +
        'let _cdpDone=false,_cdpPromise=null;' +
        'if(t.debugger&&typeof t.debugger.on==="function"){t.debugger.on("detach",()=>{_cdpDone=true;});}' +
        'const _ensureCdp=()=>{if(_cdpPromise)return _cdpPromise;' +
        'if(_selfApp._vabInspectorActive||t._vabInspectorActive){_cdpDone=true;_cdpPromise=Promise.resolve("inspector");return _cdpPromise;}' +
        'try{if(!t.debugger.isAttached())t.debugger.attach("1.3");' +
        '_cdpPromise=t.debugger.sendCommand("Page.enable").then(()=>t.debugger.sendCommand("Page.addScriptToEvaluateOnNewDocument",{source:' + docScriptJson + '})).then(()=>{_cdpDone=true;return "ok";}).catch(()=>{_cdpDone=true;return "err";});' +
        '}catch(_ce){_cdpDone=true;_cdpPromise=Promise.resolve("attach-err");}return _cdpPromise;};' +
        'const _flushDeferredShow=()=>{if(_selfApp&&_selfApp._vabDeferredReady&&!_selfApp._vabShownOnce&&_selfApp.mainWindow&&_selfApp.mainWindow.webContents===t){_selfApp._vabDeferredReady=false;try{_selfApp.mainWindow.emit("ready-to-show");}catch(_se){}}};' +
        'const _origLoad=t.loadURL.bind(t);let _warmed=false;' +
        't.loadURL=function(...args){' +
        'const u=String(args[0]||"");' +
        'if(!_warmed&&u&&u!=="about:blank"&&!_selfApp._vabInspectorActive&&!t._vabInspectorActive){' +
        '_warmed=true;t._vabWarmingBlank=true;t._vabNeedsClearHistory=true;' +
        'try{Promise.resolve(_origLoad("about:blank")).catch(function(){});}catch(_be){}' +
        'const _p=_ensureCdp();' +
        'const _to=new Promise((res)=>setTimeout(()=>res("timeout"),1500));' +
        'return Promise.race([_p,_to]).then(()=>_origLoad(...args));' +
        '}return _origLoad(...args);};' +
        't.on("did-navigate",((_ev,_url)=>{' +
        'if(String(_url||"")!=="about:blank"){' +
        't._vabWarmingBlank=false;' +
        'if(t._vabNeedsClearHistory){t._vabNeedsClearHistory=false;try{if(typeof t.clearHistory==="function")t.clearHistory();}catch(_he){}}' +
        '}' +
        '}));' +
        't.on("dom-ready",(()=>{if(!t._vabWarmingBlank&&String(t.getURL?t.getURL():"")!=="about:blank"){_flushDeferredShow();}}));' +
        't.on("did-fail-load",((_ev,_code,_desc,_url)=>{' +
        'if(String(_url||"")!=="about:blank"){t._vabWarmingBlank=false;_flushDeferredShow();}' +
        '}));' +
        'if(_selfApp.mainWindow&&_selfApp.mainWindow.webContents&&t!==_selfApp.mainWindow.webContents){_ensureCdp();}' +
        '}' +
        '}catch(_v1){}';

    out = replaceOnce(out, ANCHOR_WC_CREATED, ANCHOR_WC_CREATED + wcHook, 'web-contents-created');

    // 3. Gate ready-to-show while _vabWarmingBlank is true, recording _vabDeferredReady so real page shows immediately
    var readyShowPatched =
        'this.mainWindow.on("ready-to-show",(()=>{if(this._vabShownOnce)return;if(this.mainWindow&&this.mainWindow.webContents&&this.mainWindow.webContents._vabWarmingBlank){this._vabDeferredReady=!0;return;}this._vabShownOnce=!0,this._vabDeferredReady=!1,this.inQuit||(console.log("mainWindow ready-to-show"),this.readyToShow=!0,this.showTimer&&clearTimeout(this.showTimer),this.splashShown?this.hideSplashScreen("first-paint"):this.show())}))';
    out = replaceOnce(out, ANCHOR_READY_SHOW, readyShowPatched, 'ready-to-show');

    // 4. Gate did-finish-load while _vabWarmingBlank or URL === "about:blank"
    var didFinishPatched =
        'this.mainWindow.webContents.on("did-finish-load",(()=>{if(this.mainWindow&&this.mainWindow.webContents&&(this.mainWindow.webContents._vabWarmingBlank||"about:blank"===this.mainWindow.webContents.getURL()))return;if(this._vabDeferredReady&&!this._vabShownOnce){this._vabDeferredReady=!1;try{this.mainWindow.emit("ready-to-show");}catch(_se){}}console.log(`webContents did-finish-load, window length is ${this.windowList.length}`),this.loadFinished=!0';
    out = replaceOnce(out, ANCHOR_DID_FINISH, didFinishPatched, 'did-finish-load');

    // 5. DevTools / Inspector coexistence inside launchInspectorIfNeeded (detach debugger on all windows)
    var inspectorPatched =
        'this.debugPort=t,this._vabInspectorActive=!0,(this.windowList||[]).forEach((_w)=>{try{_w&&_w.webContents&&(_w.webContents._vabInspectorActive=!0,_w.webContents.debugger&&_w.webContents.debugger.isAttached()&&_w.webContents.debugger.detach());}catch(_de){}}),this.mainWindow&&this.mainWindow.webContents&&(this.mainWindow.webContents._vabInspectorActive=!0,this.mainWindow.webContents.debugger&&this.mainWindow.webContents.debugger.isAttached()&&this.mainWindow.webContents.debugger.detach()),e.reply(n)';
    out = replaceOnce(out, ANCHOR_INSPECTOR, inspectorPatched, 'launchInspectorIfNeeded');

    return {
        source: out,
        stockSha256: actualSha,
        patchedSha256: sha256Text(out),
        bytes: Buffer.byteLength(out, 'utf8')
    };
}

// Respawn ONLY the idle wrt-loader pool process ("/usr/bin/wrt-loader 0") without killing active foreground WebApps.
// Zero backslashes so SamsungTvRootAgent (which doubles backslashes) never corrupts NUL decoding.
// [N1]: Uses pidof /usr/bin/wrt-loader || pidof wrt-loader (1-5 PIDs) with safe /proc/[0-9]* fallback when pidof is absent or misses (eliminates ~200-280 tr spawns).
var RESPAWN_IDLE_WRT_SNIPPET =
    '_rw(){ _p=$1; [ "$_p" = "$$" ] && return 0; [ -r "/proc/$_p/cmdline" ] || return 0; cl=$(tr "[:cntrl:]" " " < "/proc/$_p/cmdline" 2>/dev/null || true); set -- $cl; ' +
    'if [ "$1" = "/usr/bin/wrt-loader" ] && [ "$2" = "0" ] && [ $# -eq 2 ]; then kill -TERM "$_p" >/dev/null 2>&1 || true; fi; }; ' +
    '_pids=$(pidof /usr/bin/wrt-loader 2>/dev/null || pidof wrt-loader 2>/dev/null || true); ' +
    'if [ -n "$_pids" ]; then for _pid in $_pids; do _rw "$_pid"; done; ' +
    'else for _d in /proc/[0-9]*; do _rw "${_d#/proc/}"; done; fi; ';

function buildStatusCommand(opts) {
    var skipShaIfUnmounted = Boolean(opts && opts.skipShaIfUnmounted);
    if (skipShaIfUnmounted) {
        return 'MOUNTED=$(grep -c " ' + STOCK_RUNTIME_PATH + ' " /proc/1/mountinfo 2>/dev/null || true); ' +
            'SHA=""; if [ "${MOUNTED:-0}" -gt 0 ]; then SHA=$(nsenter -t 1 -m -- sha256sum ' + STOCK_RUNTIME_PATH + ' 2>/dev/null | cut -d" " -f1); fi; ' +
            'echo "MOUNTED=${MOUNTED:-0}"; echo "SHA=$SHA"';
    }
    return 'MOUNTED=$(grep -c " ' + STOCK_RUNTIME_PATH + ' " /proc/1/mountinfo 2>/dev/null || true); ' +
        'SHA=$(nsenter -t 1 -m -- sha256sum ' + STOCK_RUNTIME_PATH + ' 2>/dev/null | cut -d" " -f1); ' +
        'echo "MOUNTED=${MOUNTED:-0}"; echo "SHA=$SHA"';
}

function parseStatusOutput(stdout) {
    var text = String(stdout || '');
    var mMounted = /MOUNTED=(\d+)/.exec(text);
    var mSha = /SHA=([0-9a-fA-F]{64})/.exec(text);
    var mounted = mMounted ? parseInt(mMounted[1], 10) > 0 : false;
    var sha = mSha ? mSha[1].toLowerCase() : '';
    return {
        mounted: mounted,
        currentSha256: sha,
        isStock: !mounted && sha === STOCK_RUNTIME_SHA256
    };
}

// Backslash-free POSIX single-quoting (safe under SamsungTvRootAgent which doubles backslashes)
function shellQuote(s) {
    return "'" + String(s || '').replace(/'/g, "'\"'\"'") + "'";
}

function buildInstallFromFileCommand(stagedInputPath) {
    // Copy from Node-writable input file into /tmp (outside /home/owner, avoiding User::Home transmutation),
    // label SMACK "_", bind-mount in PID 1 mount namespace, remove temp input, respawn idle wrt-loader pool only.
    var qIn = shellQuote(stagedInputPath);
    return 'set -e; ' +
        'if grep -q " ' + STOCK_RUNTIME_PATH + ' " /proc/1/mountinfo 2>/dev/null; then ' +
        'nsenter -t 1 -m -- umount ' + STOCK_RUNTIME_PATH + ' >/dev/null 2>&1 || true; fi; ' +
        'CUR_SHA=$(nsenter -t 1 -m -- sha256sum ' + STOCK_RUNTIME_PATH + ' 2>/dev/null | cut -d" " -f1); ' +
        'if [ "$CUR_SHA" != "' + STOCK_RUNTIME_SHA256 + '" ]; then rm -f ' + qIn + '; echo "OTA_MISMATCH:$CUR_SHA"; exit 42; fi; ' +
        'cp ' + qIn + ' ' + STAGE_RUNTIME_PATH + '.tmp; ' +
        'rm -f ' + qIn + '; ' +
        'chmod 0644 ' + STAGE_RUNTIME_PATH + '.tmp; ' +
        'chsmack -a "_" ' + STAGE_RUNTIME_PATH + '.tmp >/dev/null 2>&1 || true; ' +
        'mv -f ' + STAGE_RUNTIME_PATH + '.tmp ' + STAGE_RUNTIME_PATH + '; ' +
        'nsenter -t 1 -m -- mount --bind ' + STAGE_RUNTIME_PATH + ' ' + STOCK_RUNTIME_PATH + '; ' +
        RESPAWN_IDLE_WRT_SNIPPET +
        'echo "WRT_MOUNTED=OK"';
}

function buildUninstallCommand(opts) {
    var skipSha = Boolean(opts && opts.skipSha);
    var tail = skipSha
        ? ('MOUNTED=$(grep -c " ' + STOCK_RUNTIME_PATH + ' " /proc/1/mountinfo 2>/dev/null || true); ' +
           'echo "MOUNTED=${MOUNTED:-0}"')
        : ('MOUNTED=$(grep -c " ' + STOCK_RUNTIME_PATH + ' " /proc/1/mountinfo 2>/dev/null || true); ' +
           'SHA=$(nsenter -t 1 -m -- sha256sum ' + STOCK_RUNTIME_PATH + ' 2>/dev/null | cut -d" " -f1); ' +
           'echo "MOUNTED=${MOUNTED:-0}"; echo "SHA=$SHA"');
    // [N1]: Respawn idle wrt-loader ONLY when runtime.js was actually bind-mounted and unmounted.
    return 'if grep -q " ' + STOCK_RUNTIME_PATH + ' " /proc/1/mountinfo 2>/dev/null; then ' +
        'nsenter -t 1 -m -- umount ' + STOCK_RUNTIME_PATH + ' >/dev/null 2>&1 || true; ' +
        RESPAWN_IDLE_WRT_SNIPPET +
        'fi; ' +
        'rm -f ' + STAGE_RUNTIME_PATH + ' ' + STAGE_RUNTIME_PATH + '.tmp; ' +
        tail;
}

module.exports = {
    STOCK_RUNTIME_PATH: STOCK_RUNTIME_PATH,
    STAGE_RUNTIME_PATH: STAGE_RUNTIME_PATH,
    STOCK_RUNTIME_SHA256: STOCK_RUNTIME_SHA256,
    buildInjectedDocumentScript: buildInjectedDocumentScript,
    patchRuntimeSource: patchRuntimeSource,
    buildStatusCommand: buildStatusCommand,
    parseStatusOutput: parseStatusOutput,
    buildInstallFromFileCommand: buildInstallFromFileCommand,
    buildUninstallCommand: buildUninstallCommand
};
