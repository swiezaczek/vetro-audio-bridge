'use strict';

var fs = require('fs');
var path = require('path');
var ppWhitelist = require('./pp-whitelist.js');

var WORK_DIR = '/tmp/vetro-audio-bridge';
var DLL_PATH = WORK_DIR + '/audio-bridge.dll';
var RUNTIME_CFG_PATH = WORK_DIR + '/audio-bridge.runtimeconfig.json';
var HELPER_CFG_PATH = WORK_DIR + '/config.json';
var STATUS_PATH = WORK_DIR + '/status.json';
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
    '    "tfm": "net6.0",\n' +
    '    "framework": {\n' +
    '      "name": "Microsoft.NETCore.App",\n' +
    '      "version": "6.0.0"\n' +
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
            httpBufferingTimeSec: cfg.httpBufferingTimeSec
        });
        var b64 = toBuf(json, 'utf8').toString('base64');
        var cmd = 'set -e; mkdir -p ' + WORK_DIR + '; printf %s ' + shellQuote(b64) +
            ' | base64 -d > ' + HELPER_CFG_PATH + '.tmp && mv -f ' + HELPER_CFG_PATH + '.tmp ' + HELPER_CFG_PATH;
        return execChecked(cmd, 5000, 'writeHelperConfig');
    }

    // Quote-free & backslash-free POSIX snippet safe inside systemd ExecStopPost=/bin/sh -c "..."
    function buildRestoreTvDspSnippet() {
        return 'set -- x $(vconftool get file/private/sound/feature/SpeakerSelection 2>/dev/null); case $5 in 0) ' +
            'f(){ busctl --timeout=1 call org.tizen.tv.avoc /org/tizen/tv/avoc org.tizen.tv.avoc.AvOutputControl $1 $2 $3 $4; }; ' +
            'g(){ set -- x $(f $1 $2 $3); [ ${4:-x} = 0 ] && echo $3 || echo x; }; ' +
            'dm=$(g GetSoundMode u 1); lm=$(g GetSoundMode u 0); ' +
            'case $dm in [0-9]|[0-9][0-9]) [ $dm != $lm ] && f SetSoundMode uu $dm 0 || true ;; esac; ' +
            'da=$(g GetAutoVolume u 1); la=$(g GetAutoVolume u 0); ' +
            'case $da in 0|1|2) [ $da != $la ] && f SetAutoVolume uu $da 0 || true ;; esac; ' +
            'dai=$(g GetAiAudioSceneBased); ' +
            'case $dai in 1) ds=$(amixer -c 0 controls | grep -m 1 name=.dnse.scene.info.$ | cut -d, -f1); sc=x; ' +
            'case ${ds:-x} in numid=[0-9]*) set -- x $(amixer -c 0 cget $ds | grep :.values= | tail -n 1); sc=${3:-x} ;; esac; ' +
            'case $sc in values=0|values=0,*|x) sleep 0.15; f SetAiAudioSceneBased ii 1 0 || true ;; esac ;; esac ;; esac';
    }

    function stopUnitOnly() {
        var cmd = 'systemctl stop --no-block ' + UNIT_NAME + '.service >/dev/null 2>&1 || true; ' +
            'st=inactive; i=0; while [ $i -lt 45 ]; do ' +
            'st=$(systemctl is-active ' + UNIT_NAME + '.service 2>/dev/null); ' +
            '[ -n "$st" ] || st=inactive; ' +
            'case "$st" in inactive*|failed*|unknown*) break ;; esac; ' +
            'sleep 0.2; i=$((i+1)); done; ' +
            'systemctl reset-failed ' + UNIT_NAME + '.service >/dev/null 2>&1 || true; ' +
            'echo "UNIT_STOPPED=$st"';
        return execChecked(cmd, 12000, 'stopUnitOnly');
    }

    function startWatcher(cfg) {
        return extractBinary().then(function () {
            return writeHelperConfig(cfg);
        }).then(function () {
            return stopUnitOnly();
        }).then(function () {
            var ppid = process.pid;
            var pstart = readParentStartTicks(ppid);
            // UEP-safe signed /bin/sh -c ExecStopPost safety net (zero unsigned .sh files!)
            // Unmounts pp-whitelist RAM bind-mount and runs --restore-only (with shell AVOC DB fallback) so a sudden crash leaves zero dangling mounts or TV DSP overrides.
            var stopPostCmd = '/bin/sh -c "' + ppWhitelist.buildExecStopPostSnippet() +
                '; rc=1; [ -f ' + DLL_PATH + ' ] && DOTNET_EnableDiagnostics=0 ' + DOTNET_BIN + ' ' + DLL_PATH +
                ' --restore-only >/dev/null 2>&1 && rc=0; [ $rc = 0 ] || { ' + buildRestoreTvDspSnippet() + '; }; true"';
            var args = [
                'systemd-run',
                '--unit=' + UNIT_NAME,
                '--collect',
                '-p', 'Restart=no',
                '-p', 'TimeoutStopSec=8s',
                '-p', 'Environment=DOTNET_EnableDiagnostics=0',
                '-p', 'StandardOutput=null',
                '-p', 'StandardError=null',
                '-p', 'ExecStopPost=' + stopPostCmd,
                DOTNET_BIN, DLL_PATH,
                '--watch',
                '--parent-pid', String(ppid),
                '--parent-start', String(pstart),
                '--config', HELPER_CFG_PATH,
                '--status', STATUS_PATH
            ];
            var cmdParts = [];
            for (var i = 0; i < args.length; i++) {
                cmdParts.push(shellQuote(args[i]));
            }
            var cmd = 'rm -f ' + STATUS_PATH + '; ' + cmdParts.join(' ');
            return execChecked(cmd, 12000, 'startWatcher').then(function (r) {
                log('watcher started: ' + UNIT_NAME);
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
            var cmd = 'if [ -f ' + DLL_PATH + ' ]; then DOTNET_EnableDiagnostics=0 ' + DOTNET_BIN + ' ' + DLL_PATH + ' --restore-only; else ' + buildRestoreTvDspSnippet() + '; echo \'{"ok":true,"message":"helper-not-staged"}\'; fi';
            return execFn(cmd, 10000).then(function (r) {
                return parseJsonLine(r && r.stdout) || { ok: false, raw: String((r && r.stdout) || '') };
            });
        });
    }

    function verifyStock() {
        return ensureExec().then(function () {
            var cmd = 'if [ -f ' + DLL_PATH + ' ]; then DOTNET_EnableDiagnostics=0 ' + DOTNET_BIN + ' ' + DLL_PATH + ' --verify-stock; else echo \'{"ok":false,"message":"helper-not-staged"}\'; fi';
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
        return stopUnitOnly().catch(function () {}).then(function () {
            return restoreNow().catch(function () { return { ok: false }; });
        }).then(function (restoreRes) {
            return execFn('rm -rf ' + WORK_DIR, 4000).catch(function () {}).then(function () {
                return restoreRes;
            });
        });
    }

    return {
        WORK_DIR: WORK_DIR,
        DLL_PATH: DLL_PATH,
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
    UNIT_NAME: UNIT_NAME,
    LEGACY_UNIT_NAME: LEGACY_UNIT_NAME,
    parseJsonLine: parseJsonLine,
    readParentStartTicks: readParentStartTicks,
    createHelperManager: createHelperManager
};
