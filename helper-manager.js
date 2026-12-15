'use strict';

var fs = require('fs');
var path = require('path');
var ppWhitelist = require('./pp-whitelist.js');

var WORK_DIR = '/tmp/vetro-audio-bridge';
var DLL_PATH = WORK_DIR + '/audio-bridge.dll';
var RUNTIME_CFG_PATH = WORK_DIR + '/audio-bridge.runtimeconfig.json';
var HELPER_CFG_PATH = WORK_DIR + '/config.json';
var STATUS_PATH = WORK_DIR + '/status.json';
var LAST_VERIFY_PATH = '/tmp/vetro-audio-bridge-last-verify.json';
var PARENT_PID_PATH = WORK_DIR + '/parent.pid';
var DEFAULT_PARENT_GRACE_SEC = 45;
var UNIT_NAME = 'vetro-audio-bridge';
var LEGACY_UNIT_NAME = 'vetro-native-audio';
var DOTNET_BIN = '/usr/bin/dotnet';

function toBuf(str, enc) {
    if (typeof Buffer.from === 'function') {
        try { return Buffer.from(str, enc); } catch (e) {}
    }
    return new Buffer(str, enc);
}

var RUNTIME_CONFIG_JSON = '{\n' +
    '  "runtimeOptions": {\n' +
    '    "tfm": "netcoreapp3.1",\n' +
    '    "rollForward": "Major",\n' +
    '    "framework": {\n' +
    '      "name": "Microsoft.NETCore.App",\n' +
    '      "version": "3.1.0"\n' +
    '    },\n' +
    '    "configProperties": {\n' +
    '      "System.Globalization.Invariant": true,\n' +
    '      "System.GC.Concurrent": false,\n' +
    '      "System.GC.ConserveMemory": 9,\n' +
    '      "System.Runtime.TieredCompilation": false,\n' +
    '      "System.Reflection.Metadata.MetadataUpdater.IsSupported": false,\n' +
    '      "System.Resources.UseSystemResourceKeys": true\n' +
    '    }\n' +
    '  }\n' +
    '}\n';

function readParentStartTicks(pid) {
    try {
        var stat = fs.readFileSync('/proc/' + pid + '/stat', 'utf8');
        var rp = stat.lastIndexOf(')');
        if (rp < 0) return -1;
        var fields = stat.slice(rp + 2).replace(/^\s+/, '').split(/\s+/);
        if (fields.length > 19) {
            var v = parseInt(fields[19], 10);
            if (!isNaN(v) && v > 0) return v;
        }
    } catch (e) {}
    return -1;
}

function parseJsonLine(stdout) {
    var lines = String(stdout || '').split(/\r?\n/);
    for (var i = lines.length - 1; i >= 0; i--) {
        var line = lines[i].replace(/^\s+|\s+$/g, '');
        if (line.charAt(0) === '{' && line.charAt(line.length - 1) === '}') {
            try { return JSON.parse(line); } catch (e) {}
        }
    }
    return null;
}

// Backslash-free POSIX single-quoting (safe under SamsungTvRootAgent which doubles backslashes)
function shellQuote(s) {
    return "'" + String(s || '').replace(/'/g, "'\"'\"'") + "'";
}

// Quote-free & backslash-free POSIX snippet safe inside systemd ExecStopPost=/bin/sh -c "..."
// Bug Fix #4: f() and g() use $* (not $1..$4 / $1..$3) so 4-arg Get7bandEqualizer uu $b 1 and 5-arg Set7bandEqualizer iii $b $de 0 work cleanly.
// Hard Safety Interlock: ALWAYS forces dnse 3d sound enable = off BEFORE restoring SoundMode / AI=1 (AI=1 + 3D=on cancels surrounds by -38..-50 dB!).
// NEVER calls Reset7bandEqualizer (hardcodes save_type=1 -> flash write to .avoc.db!).
function buildRestoreTvDspSnippet() {
    return 'm(){ amixer -c 0 $*;};' +
        'c(){ s=$(m controls|grep -m1 $1);case $s in n*) m cset ${s%%,*} $2;;esac;};' +
        'set -- x $(vconftool get file/private/sound/feature/SpeakerSelection 2>/dev/null);case $5 in 0) ' +
        'c dnse.3d.sound.enable.$ off;' +
        'a=org.tizen.tv.avoc;f(){ busctl --timeout=1 call $a /org/tizen/tv/avoc $a.AvOutputControl $*;};' +
        'g(){ set -- x $(f $*);[ x$4 = x0 ]&&echo $3||echo x;};' +
        't=0;k=SoundMode;d=$(g Get$k u 1);l=$(g Get$k u 0);' +
        'case $d in [0-9]|[0-9][0-9]) [ $d != $l ]&&{ f Set$k uu $d 0;t=1;};;esac;' +
        '[ $t = 1 ]&&(sleep 0.35 2>/dev/null||sleep 1);' +
        'k=AutoVolume;d=$(g Get$k u 1);l=$(g Get$k u 0);' +
        'case $d in 0|1|2) [ $t$d != 0$l ]&&f Set$k uu $d 0;;esac;' +
        'ai=$(g GetAiAudioSceneBased);' +
        'case $ai in 0|1) s=$(m controls|grep -m1 dnse.scene.info.$);sc=x;' +
        'case $s in n*) set -- x $(m cget ${s%%,*}|grep :.values=);sc=${3:-x};;esac;' +
        'case $ai$t:$sc in 11:*|10:*=0*|10:x|01:*|00:*=[1-9]*) f SetAiAudioSceneBased ii $ai 0;;esac;;esac;' +
        'for b in 0 1 2 3 4 5 6;do de=$(g Get7bandEqualizer uu $b 1);le=$(g Get7bandEqualizer uu $b 0);' +
        'case $de in [0-9]|[0-9][0-9]|100) [ $de != $le ]&&f Set7bandEqualizer iii $b $de 0;;esac;done;' +
        'c dnse.ai.sound.$ 0,0,0,0,0,0,0,0;;esac';
}

function createHelperManager(opts) {
    opts = opts || {};
    var pluginDir = opts.pluginDir || __dirname;
    var execFn = opts.execute;
    var log = typeof opts.log === 'function' ? opts.log : function () {};

    function ensureExec() {
        if (typeof execFn !== 'function') {
            return Promise.reject(new Error('exec permission unavailable'));
        }
        return Promise.resolve();
    }

    function execChecked(cmd, timeoutMs, label) {
        return ensureExec().then(function () {
            return execFn(cmd, timeoutMs);
        }).then(function (r) {
            if (r && r.timed_out) {
                throw new Error((label || 'exec') + ' timed out');
            }
            if (r && typeof r.exit_code === 'number' && r.exit_code !== 0) {
                var detail = String(r.stderr || r.stdout || '').replace(/\s+/g, ' ').trim();
                throw new Error((label || 'exec') + ' failed (rc=' + r.exit_code + ')' + (detail ? ': ' + detail.slice(0, 160) : ''));
            }
            return r;
        });
    }

    function extractBinary() {
        return ensureExec().then(function () {
            // Decode directly from the on-disk asset in pluginDir -> /tmp (RAM tmpfs)
            // Keeps the root command tiny (~320 B instead of >100 KB argv!) with zero flash writes.
            var b64Path = path.join(pluginDir, 'audio-bridge.dll.gz.b64');
            if (!fs.existsSync(b64Path)) {
                throw new Error('Missing helper asset: ' + b64Path);
            }
            var rtB64 = toBuf(RUNTIME_CONFIG_JSON, 'utf8').toString('base64');
            var cmd = 'set -e; mkdir -p ' + WORK_DIR + '; chmod 0755 ' + WORK_DIR + '; ' +
                'chsmack -a "_" ' + WORK_DIR + ' >/dev/null 2>&1 || true; ' +
                'printf %s ' + shellQuote(rtB64) + ' | base64 -d > ' + RUNTIME_CFG_PATH + '.tmp; ' +
                'chsmack -a "_" ' + RUNTIME_CFG_PATH + '.tmp >/dev/null 2>&1 || true; ' +
                'mv -f ' + RUNTIME_CFG_PATH + '.tmp ' + RUNTIME_CFG_PATH + '; ' +
                'base64 -d < ' + shellQuote(b64Path) + ' | gzip -dc > ' + DLL_PATH + '.tmp; ' +
                'chmod 0644 ' + DLL_PATH + '.tmp; ' +
                'chsmack -a "_" ' + DLL_PATH + '.tmp >/dev/null 2>&1 || true; ' +
                'mv -f ' + DLL_PATH + '.tmp ' + DLL_PATH + '; ' +
                'echo "EXTRACTED_BYTES=$(wc -c < ' + DLL_PATH + ')"';
            return execChecked(cmd, 15000, 'extractBinary').then(function (r) {
                log('helper extracted: ' + String((r && r.stdout) || '').replace(/\s+/g, ' ').trim());
                return true;
            });
        });
    }

    function writeHelperConfig(cfg) {
        var json = JSON.stringify({
            enabled: cfg.enabled !== false,
            soundMode: cfg.soundMode,
            cinemaStyle: cfg.cinemaStyle,
            tvParityGainDb: cfg.tvParityGainDb,
            dialogBoostDb: cfg.dialogBoostDb,
            extraDialog: cfg.extraDialog === true,
            limiterEnabled: cfg.limiterEnabled !== false,
            nightMode: cfg.nightMode === true,
            earcDspMode: cfg.earcDspMode,
            outputMode: cfg.outputMode,
            tvDspGuardMode: cfg.tvDspGuardMode,
            fastRenderingMs: cfg.fastRenderingMs,
            vodBufferTuning: cfg.vodBufferTuning !== false,
            httpMaxRingBufferBytes: cfg.httpMaxRingBufferBytes,
            httpBufferingTimeSec: cfg.httpBufferingTimeSec,
            ac3DialogBoost: cfg.ac3DialogBoost !== false,
            eac3DialogBoost: cfg.eac3DialogBoost === true,
            hdmiPassthrough: cfg.hdmiPassthrough === true,
            hdmiPassthroughEdid: cfg.hdmiPassthroughEdid !== false
        });
        var b64 = toBuf(json, 'utf8').toString('base64');
        var ppid = process.pid;
        var pstart = readParentStartTicks(ppid);
        var pstartInit = pstart > 0
            ? ('ps=' + String(pstart) + '; ')
            : ('ps=$(awk -F") " \'{split($2,a);print a[20]}\' /proc/' + ppid + '/stat 2>/dev/null); ps=${ps:--1}; ');
        var cmd = 'set -e; mkdir -p ' + WORK_DIR + '; chmod 0755 ' + WORK_DIR + '; ' +
            'chsmack -a "_" ' + WORK_DIR + ' >/dev/null 2>&1 || true; ' +
            pstartInit +
            'printf "%s %s" ' + String(ppid) + ' "$ps" > ' + PARENT_PID_PATH + '; ' +
            'printf %s ' + shellQuote(b64) +
            ' | base64 -d > ' + HELPER_CFG_PATH + '.tmp && chmod 0644 ' + HELPER_CFG_PATH + '.tmp && (chsmack -a _ ' + HELPER_CFG_PATH + '.tmp 2>/dev/null || true) && mv -f ' + HELPER_CFG_PATH + '.tmp ' + HELPER_CFG_PATH;
        return execChecked(cmd, 5000, 'writeHelperConfig');
    }

    function stopUnitOnly() {
        var cmd = 'systemctl stop --no-block ' + UNIT_NAME + '.service >/dev/null 2>&1 || true; ' +
            'st=inactive; i=0; while [ $i -lt 45 ]; do ' +
            'st=$(systemctl is-active ' + UNIT_NAME + '.service 2>/dev/null); ' +
            '[ -n "$st" ] || st=inactive; ' +
            'case "$st" in inactive*|failed*|unknown*) break ;; esac; ' +
            '(sleep 0.2 2>/dev/null || sleep 1); i=$((i+1)); done; ' +
            'systemctl reset-failed ' + UNIT_NAME + '.service >/dev/null 2>&1 || true; ' +
            'cs=0; if [ -f /tmp/vab.ok ]; then cs=1; rm -f /tmp/vab.ok; fi; ' +
            'echo "UNIT_STOPPED=$st CLEAN_STOP=$cs"';
        return execChecked(cmd, 12000, 'stopUnitOnly').then(function (r) {
            var out = String((r && r.stdout) || '');
            r.cleanStopped = /CLEAN_STOP=1/.test(out);
            return r;
        });
    }

    function startWatcher(cfg, startOpts) {
        startOpts = startOpts || {};
        var graceSec = Math.max(DEFAULT_PARENT_GRACE_SEC, parseInt(startOpts.parentGraceSec, 10) || DEFAULT_PARENT_GRACE_SEC);
        return extractBinary().then(function () {
            return writeHelperConfig(cfg);
        }).then(function () {
            return stopUnitOnly();
        }).then(function () {
            var ppid = process.pid;
            var pstart = readParentStartTicks(ppid);
            // UEP-safe signed /bin/sh -c ExecStopPost safety net (zero unsigned .sh files!)
            // Unmounts pp-whitelist RAM bind-mount and runs --restore-only (with shell AVOC DB fallback) ONLY if the watcher did not exit cleanly via clean-stopped sentinel.
            var stopPostCmd = '/bin/sh -c "' + ppWhitelist.buildExecStopPostSnippet(startOpts.ppWhitelistPath) +
                ';[ -f /tmp/vab.ok ]||{ d=' + DLL_PATH + ';([ -f $d ]&&' + DOTNET_BIN +
                ' $d --restore-only)||{ ' + buildRestoreTvDspSnippet() + ';rmmod vab_edid;};};true"';
            var args = [
                'systemd-run',
                '--unit=' + UNIT_NAME,
                '-p', 'Restart=no',
                '-p', 'TimeoutStopSec=8s',
                '-p', 'Environment=DOTNET_EnableDiagnostics=0 COMPlus_EnableDiagnostics=0',
                '-p', 'StandardOutput=null',
                '-p', 'StandardError=null',
                '-p', 'ExecStopPost=' + stopPostCmd,
                DOTNET_BIN, DLL_PATH,
                '--watch',
                '--parent-pid', String(ppid),
                '--parent-start', String(pstart)
            ];
            if (graceSec !== DEFAULT_PARENT_GRACE_SEC) {
                args.push('--parent-grace-sec', String(graceSec));
            }
            var cmdParts = [];
            for (var i = 0; i < args.length; i++) {
                var a = String(args[i]);
                cmdParts.push(/^[A-Za-z0-9_./:=+-]+$/.test(a) ? a : shellQuote(a));
            }
            var cmd = 'rm -f ' + STATUS_PATH + '; ' + cmdParts.join(' ');
            return execChecked(cmd, 12000, 'startWatcher').then(function (r) {
                log('watcher started: ' + UNIT_NAME + ' (parentGrace=' + graceSec + 's)');
                return r;
            });
        });
    }

    function readStatus() {
        return ensureExec().then(function () {
            var cmd = 'u=$(systemctl is-active ' + UNIT_NAME + '.service 2>/dev/null); echo "UNIT=${u:-inactive}"; ' +
                'n=$(systemctl is-active ' + LEGACY_UNIT_NAME + '.service 2>/dev/null); echo "NATIVE=${n:-inactive}"; ' +
                'if [ -f ' + STATUS_PATH + ' ]; then cat ' + STATUS_PATH + '; fi';
            return execFn(cmd, 4000).then(function (r) {
                var out = String((r && r.stdout) || '');
                var mUnit = /UNIT=([^\r\n]+)/.exec(out);
                var unitState = mUnit ? mUnit[1].replace(/^\s+|\s+$/g, '') : 'unknown';
                var mNative = /NATIVE=([^\r\n]+)/.exec(out);
                var nativeState = mNative ? mNative[1].replace(/^\s+|\s+$/g, '') : 'inactive';
                var parsed = parseJsonLine(out);
                return {
                    unitState: unitState,
                    nativeAudioState: nativeState,
                    nativeAudioConflict: nativeState === 'active' || nativeState === 'activating',
                    helper: parsed
                };
            });
        });
    }

    function restoreNow() {
        return ensureExec().then(function () {
            var cmd = 'if [ -f ' + DLL_PATH + ' ]; then DOTNET_EnableDiagnostics=0 COMPlus_EnableDiagnostics=0 ' + DOTNET_BIN + ' ' + DLL_PATH + ' --restore-only; else ' + buildRestoreTvDspSnippet() + '; rmmod vab_edid >/dev/null 2>&1 || true; echo \'{"ok":true,"message":"helper-not-staged"}\'; fi';
            return execFn(cmd, 10000).then(function (r) {
                return parseJsonLine(r && r.stdout) || { ok: false, raw: String((r && r.stdout) || '') };
            });
        });
    }

    function verifyStock() {
        return ensureExec().then(function () {
            var cmd = 'if [ -f ' + DLL_PATH + ' ]; then DOTNET_EnableDiagnostics=0 COMPlus_EnableDiagnostics=0 ' + DOTNET_BIN + ' ' + DLL_PATH + ' --verify-stock; else echo \'{"ok":false,"message":"helper-not-staged"}\'; fi';
            return execFn(cmd, 10000).then(function (r) {
                var parsed = parseJsonLine(r && r.stdout);
                if (parsed && parsed.message === 'helper-not-staged') {
                    return extractBinary().then(function () {
                        return execFn('DOTNET_EnableDiagnostics=0 ' + DOTNET_BIN + ' ' + DLL_PATH + ' --verify-stock', 10000);
                    }).then(function (r2) {
                        return parseJsonLine(r2 && r2.stdout) || { ok: false, raw: String((r2 && r2.stdout) || '') };
                    });
                }
                return parsed || { ok: false, raw: String((r && r.stdout) || '') };
            });
        });
    }

    function stopAndCleanup() {
        var stopStartedMs = Date.now();
        return stopUnitOnly().catch(function () { return { cleanStopped: false }; }).then(function (stopRes) {
            if (stopRes && stopRes.cleanStopped) {
                return { ok: true, message: 'clean-stopped-by-watcher' };
            }
            return restoreNow().catch(function () { return { ok: false }; });
        }).then(function (restoreRes) {
            if (typeof execFn !== 'function') {
                return restoreRes;
            }
            var cleanCmd = 'rm -rf ' + WORK_DIR + ' /tmp/vab.ok; ' +
                'if [ -f ' + LAST_VERIFY_PATH + ' ]; then cat ' + LAST_VERIFY_PATH + '; fi';
            return execFn(cleanCmd, 4000).catch(function () { return null; }).then(function (cr) {
                var parsedVerify = parseJsonLine(cr && cr.stdout);
                if (parsedVerify && typeof parsedVerify.allRxpStock === 'boolean' &&
                    (parsedVerify.source === 'watcher-stop' || parsedVerify.source === 'restore-only')) {
                    var tsMs = parsedVerify.timestamp ? Date.parse(parsedVerify.timestamp) : NaN;
                    if (!isNaN(tsMs) && tsMs >= stopStartedMs - 5000) {
                        restoreRes.verify = parsedVerify;
                        log('post-stop verify (' + parsedVerify.source + '): ok=' + parsedVerify.ok +
                            ' diskFw=' + parsedVerify.firmwareDiskOk + ' allRxpStock=' + parsedVerify.allRxpStock +
                            ' pid=' + (parsedVerify.musePid || 0));
                    }
                }
                return restoreRes;
            });
        });
    }

    return {
        WORK_DIR: WORK_DIR,
        DLL_PATH: DLL_PATH,
        STATUS_PATH: STATUS_PATH,
        LAST_VERIFY_PATH: LAST_VERIFY_PATH,
        PARENT_PID_PATH: PARENT_PID_PATH,
        DEFAULT_PARENT_GRACE_SEC: DEFAULT_PARENT_GRACE_SEC,
        UNIT_NAME: UNIT_NAME,
        LEGACY_UNIT_NAME: LEGACY_UNIT_NAME,
        extractBinary: extractBinary,
        writeHelperConfig: writeHelperConfig,
        stopUnitOnly: stopUnitOnly,
        startWatcher: startWatcher,
        readStatus: readStatus,
        restoreNow: restoreNow,
        verifyStock: verifyStock,
        stopAndCleanup: stopAndCleanup
    };
}

module.exports = {
    WORK_DIR: WORK_DIR,
    STATUS_PATH: STATUS_PATH,
    LAST_VERIFY_PATH: LAST_VERIFY_PATH,
    UNIT_NAME: UNIT_NAME,
    LEGACY_UNIT_NAME: LEGACY_UNIT_NAME,
    RUNTIME_CONFIG_JSON: RUNTIME_CONFIG_JSON,
    parseJsonLine: parseJsonLine,
    readParentStartTicks: readParentStartTicks,
    buildRestoreTvDspSnippet: buildRestoreTvDspSnippet,
    createHelperManager: createHelperManager
};
