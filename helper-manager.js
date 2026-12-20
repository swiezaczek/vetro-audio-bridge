'use strict';

var crypto = require('crypto');
var fs = require('fs');
var os = require('os');
var path = require('path');
var ppWhitelist = require('./pp-whitelist.js');

var Z85_CHARS = '0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ.-:+=^!/*?&<>()[]{}@%$#';
var Z85_DEC = null;

function decodeZ85(str) {
    if (!Z85_DEC) {
        Z85_DEC = new Array(128);
        for (var zi = 0; zi < 128; zi++) Z85_DEC[zi] = -1;
        for (var zj = 0; zj < Z85_CHARS.length; zj++) Z85_DEC[Z85_CHARS.charCodeAt(zj)] = zj;
    }
    var clean = String(str || '').replace(/\s+/g, '');
    var len = clean.length;
    var rem = len % 5;
    if (rem === 1) throw new Error('Invalid Z85 length: ' + len);
    var full = (len - rem) / 5;
    var outLen = full * 4 + (rem > 0 ? rem - 1 : 0);
    var out = typeof Buffer.allocUnsafe === 'function' ? Buffer.allocUnsafe(outLen) : new Buffer(outLen);
    var si = 0;
    var di = 0;
    for (var g = 0; g < full; g++) {
        var v = 0;
        for (var k = 0; k < 5; k++) {
            var code = clean.charCodeAt(si++);
            var d = code < 128 ? Z85_DEC[code] : -1;
            if (d < 0) throw new Error('Invalid Z85 char at ' + (si - 1));
            v = v * 85 + d;
        }
        if (v > 4294967295) throw new Error('Z85 32-bit overflow');
        out[di++] = (v >>> 24) & 255;
        out[di++] = (v >>> 16) & 255;
        out[di++] = (v >>> 8) & 255;
        out[di++] = v & 255;
    }
    if (rem > 0) {
        var tv = 0;
        for (var rk = 0; rk < rem; rk++) {
            var rc = clean.charCodeAt(si++);
            var rd = rc < 128 ? Z85_DEC[rc] : -1;
            if (rd < 0) throw new Error('Invalid Z85 tail char at ' + (si - 1));
            tv = tv * 85 + rd;
        }
        var tailBytes = rem - 1;
        if (tv >= Math.pow(256, tailBytes)) throw new Error('Z85 tail overflow');
        for (var tb = tailBytes - 1; tb >= 0; tb--) {
            out[di + tb] = tv & 255;
            tv = Math.floor(tv / 256);
        }
    }
    return out;
}

var WORK_DIR = '/tmp/vetro-audio-bridge';
var DLL_PATH = WORK_DIR + '/audio-bridge.dll';
var DLL_SHA_PATH = WORK_DIR + '/.dll.sha';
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
// [H3]/[N7]: Runs amixer -c 0 controls ONCE into PID-scoped /tmp/vab.$$ (eliminates 2x redundant controls scans) and compacts shell syntax for >170 B headroom under 1,997 B CI limit.
function buildRestoreTvDspSnippet() {
    return 'set -- x $(vconftool get file/private/sound/feature/SpeakerSelection);case $5 in 0) ' +
        'p=/tmp/v.$$;m(){ amixer -c 0 $*;};m controls>$p;' +
        'c(){ s=$(grep -m1 $1 $p);case $s in n*) m $2 ${s%%,*} $3;;esac;};' +
        'c dnse.3d.sound.enable.$ cset off;' +
        'a=org.tizen.tv.avoc;f(){ busctl --timeout=1 call $a /org/tizen/tv/avoc $a.AvOutputControl $*;};' +
        'g(){ set -- x $(f $*);[ x$4 = x0 ]&&echo $3;};' +
        't=0;h(){ d=$(g Get$1 u 1);l=$(g Get$1 u 0);};' +
        'h SoundMode;case x$d in x$l);;x[0-9]|x[0-9][0-9]) f SetSoundMode uu $d 0;t=1;sleep 0.35||sleep 1;;esac;' +
        'h AutoVolume;case $t$d in 0$l);;?[012]) f SetAutoVolume uu $d 0;;esac;' +
        'i=$(g GetAiAudioSceneBased);set -- x $(c dnse.scene.info.$ cget|grep :.values=);' +
        'case $i$t:$3 in 01:*|11:*|10:*=0*|10:|00:*=[1-9]*) f SetAiAudioSceneBased ii $i 0;;esac;' +
        'for b in 0 1 2 3 4 5 6;do de=$(g Get7bandEqualizer uu $b 1);le=$(g Get7bandEqualizer uu $b 0);' +
        'case x$de in x$le);;x[0-9]|x[0-9][0-9]|x100) f Set7bandEqualizer iii $b $de 0;;esac;done;' +
        'c dnse.ai.sound.$ cset 0,0,0,0,0,0,0,0;rm -f $p;;esac';
}

function parseStoppedUnitState(out) {
    var m = /UNIT_STOPPED=([^\s\r\n]+)/.exec(String(out || ''));
    return m ? m[1] : '';
}

function parseStoppedLoadState(out) {
    var m = /LOAD_STATE=([^\s\r\n]*)/.exec(String(out || ''));
    return m ? m[1] : '';
}

function isUnitStopped(unitState) {
    return !unitState || unitState.indexOf('inactive') === 0 || unitState.indexOf('unknown') === 0;
}

function isUnitCleared(unitState, loadState) {
    var stateOk = isUnitStopped(unitState);
    var loadOk = !loadState || loadState.indexOf('loaded') !== 0;
    return stateOk && loadOk;
}

// [SG1]: Atomic single-fork `systemctl show -p ActiveState -p LoadState` helper `q()`, instant 1-fork exit when
// already inactive+not-found, gc<=3 (<=0.6s) sticky-GC cap, and zero trailing double-checks when already cleared.
function buildStopUnitCommand() {
    var unit = UNIT_NAME + '.service';
    return 'u=' + unit + '; ' +
        'q(){ st=inactive; ls=not-found; for kv in $(systemctl show -p ActiveState -p LoadState $u 2>/dev/null); do ' +
        'case "$kv" in ActiveState=*) st=${kv#ActiveState=} ;; LoadState=*) ls=${kv#LoadState=} ;; esac; done; ' +
        '[ -n "$st" ] || st=inactive; }; ' +
        'q; ' +
        'if [ "$st" != "inactive" ] || [ "$ls" != "not-found" ]; then ' +
        'systemctl reset-failed $u >/dev/null 2>&1 || true; ' +
        'case "$st" in active*|activating*|reloading*) systemctl stop --no-block $u >/dev/null 2>&1 || true ;; esac; ' +
        'i=0; gc=0; while [ $i -lt 30 ]; do ' +
        'q; ' +
        'case "$st" in ' +
        'failed*) gc=0; systemctl reset-failed $u >/dev/null 2>&1 || true ;; ' +
        'inactive*|unknown*) ' +
        'case "$ls" in not-found|\'\') break ;; esac; ' +
        'systemctl reset-failed $u >/dev/null 2>&1 || true; ' +
        'gc=$((gc+1)); [ $gc -ge 3 ] && break ;; ' +
        '*) gc=0 ;; ' +
        'esac; ' +
        '(sleep 0.2 2>/dev/null || sleep 1); i=$((i+1)); done; ' +
        'case "$st:$ls" in inactive:not-found|inactive:|unknown:not-found|unknown:) ;; ' +
        '*) systemctl reset-failed $u >/dev/null 2>&1 || true; q ;; esac; ' +
        'fi; ' +
        'cs=0; case "$st" in inactive*|failed*|unknown*) if [ -f /tmp/vab.ok ]; then cs=1; rm -f /tmp/vab.ok; fi ;; esac; ' +
        'echo "UNIT_STOPPED=$st LOAD_STATE=$ls CLEAN_STOP=$cs"';
}

function buildStopCleanupCommand() {
    return 'st=$(systemctl is-active ' + UNIT_NAME + '.service 2>/dev/null); ' +
        'case "$st" in active*|activating*|deactivating*) ;; *) rm -rf ' + WORK_DIR + ' /tmp/vab.ok ;; esac; ' +
        'if [ -f ' + LAST_VERIFY_PATH + ' ]; then cat ' + LAST_VERIFY_PATH + '; fi';
}

function parseSpeakerVolumeLine(stdout) {
    var m = /SPK_VOL=([0-9]+)/.exec(String(stdout || ''));
    if (!m) return null;
    var n = parseInt(m[1], 10);
    return (!isNaN(n) && isFinite(n) && n >= 0 && n <= 100) ? n : null;
}

function buildNightVolumeGuardCommand(profile, minVol) {
    var safeProfile = profile === 'gentle' ? 'gentle' : 'full';
    var floor = (typeof minVol === 'number' && isFinite(minVol) && Math.floor(minVol) > 0)
        ? Math.min(100, Math.floor(minVol))
        : 0;
    var minArg = floor > 0 ? (' --min-vol ' + String(floor)) : '';
    var volFastCheck = floor > 0
        ? ('v=$(amixer -c 0 cget "name=speaker out gain" 2>/dev/null | awk -F= \'/values=/{v=$2} END{sub(/,.*/,x,v); gsub(/[^0-9]/,x,v); print v}\'); ' +
           'case "$v" in ""|*[!0-9]*) ;; *) if [ "$v" -le ' + String(floor) + ' ]; then ' +
           'echo \'{"ok":true,"adjusted":false,"from":\'"$v"\',"to":\'"$v"\',"delta":0,"profile":"' + safeProfile + '","minVol":' + String(floor) + ',"reason":"not-raised"}\'; exit 0; fi ;; esac; ')
        : '';
    return 'set -- x $(vconftool get file/private/sound/feature/SpeakerSelection 2>/dev/null); ' +
        'case "$5" in 0|""|*[!0-9]*) ' +
        volFastCheck +
        'if [ -f ' + DLL_PATH + ' ]; then ' +
        'DOTNET_EnableDiagnostics=0 COMPlus_EnableDiagnostics=0 ' + DOTNET_BIN + ' ' + DLL_PATH + ' --night-vol-guard --profile ' + safeProfile + minArg + '; ' +
        'else echo \'{"ok":false,"adjusted":false,"profile":"' + safeProfile + '","reason":"helper-not-staged"}\'; fi ;; ' +
        '*) echo \'{"ok":true,"adjusted":false,"profile":"' + safeProfile + '","reason":"external-output"}\' ;; esac';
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

    var cachedAssetKey = '';
    var cachedAssetSha = '';
    var stageSeq = 0;

    function resolveHelperAsset() {
        var z85Path = path.join(pluginDir, 'audio-bridge.dll.gz.z85');
        if (fs.existsSync(z85Path)) return { path: z85Path, format: 'z85' };
        var b64Path = path.join(pluginDir, 'audio-bridge.dll.gz.b64');
        if (fs.existsSync(b64Path)) return { path: b64Path, format: 'b64' };
        throw new Error('Missing helper asset: ' + z85Path);
    }

    function computeAssetSha(assetPath) {
        var st = fs.statSync(assetPath);
        var mtime = st.mtime ? st.mtime.getTime() : 0;
        var key = assetPath + '|' + st.size + '|' + mtime;
        if (key === cachedAssetKey && cachedAssetSha) {
            return cachedAssetSha;
        }
        var h = crypto.createHash('sha256');
        h.update(fs.readFileSync(assetPath));
        h.update(toBuf(RUNTIME_CONFIG_JSON, 'utf8'));
        cachedAssetSha = h.digest('hex').slice(0, 32);
        cachedAssetKey = key;
        return cachedAssetSha;
    }

    function isExtractedCacheHit(assetSha) {
        try {
            if (!fs.existsSync(DLL_PATH) || !fs.existsSync(RUNTIME_CFG_PATH) || !fs.existsSync(DLL_SHA_PATH)) return false;
            return String(fs.readFileSync(DLL_SHA_PATH, 'utf8')).replace(/^\s+|\s+$/g, '') === assetSha;
        } catch (e) {
            return false;
        }
    }

    function writeStageGzTemp(gzBuf) {
        var name = '.vab-dll-' + process.pid + '-' + Date.now() + '-' + (++stageSeq) + '.gz';
        var tmpPath = path.join(os.tmpdir(), name);
        try {
            fs.writeFileSync(tmpPath, gzBuf, { mode: 384 });
            return tmpPath;
        } catch (e) {
            var fallback = path.join(pluginDir, name);
            fs.writeFileSync(fallback, gzBuf, { mode: 384 });
            return fallback;
        }
    }

    function cleanupStageTemp(stagePath) {
        if (!stagePath) return;
        try { if (fs.existsSync(stagePath)) fs.unlinkSync(stagePath); } catch (e) {}
    }

    var RUNTIME_CONFIG_MIN_JSON = JSON.stringify(JSON.parse(RUNTIME_CONFIG_JSON));

    function buildJsonWriteExpr(json, destVar) {
        if (json.indexOf("'") < 0 && json.indexOf('\\') < 0) {
            return 'printf %s ' + shellQuote(json) + ' > ' + destVar;
        }
        return 'printf %s ' + shellQuote(toBuf(json, 'utf8').toString('base64')) + ' | base64 -d > ' + destVar;
    }

    function prepareExtractPlan(forceStage) {
        // Decode Z85 (primary) in Node into an atomic temp .gz file (os.tmpdir() with pluginDir fallback)
        // so root-agent decompresses with signed `gzip -dc` (100% UEP-safe, zero unsigned scripts, 0 B ExecStopPost delta).
        // [N6]: Skip Z85 decode + gzip decompression when WORK_DIR/.dll.sha already matches asset+runtimeconfig SHA.
        var asset = resolveHelperAsset();
        var assetSha = computeAssetSha(asset.path);
        var instFn = 'w(){ chmod 0644 $1;chsmack -a _ $1 2>/dev/null||true;mv -f $1 $2;}; ';
        if (asset.format === 'z85') {
            if (!forceStage && isExtractedCacheHit(assetSha)) {
                return {
                    stagePath: '',
                    canRetryStage: true,
                    snippet: 'b=$d/audio-bridge.dll; r=$d/audio-bridge.runtimeconfig.json; h=' + DLL_SHA_PATH + '; s=' + assetSha + '; ' +
                        'if [ -f $b ] && [ -f $r ] && [ "$(cat $h 2>/dev/null)" = "$s" ]; then ' +
                        'echo EXTRACTED_CACHED=1; else echo VAB_CACHE_MISS; exit 43; fi'
                };
            }
            var gzBuf = decodeZ85(fs.readFileSync(asset.path, 'utf8'));
            var stagePath = writeStageGzTemp(gzBuf);
            return {
                stagePath: stagePath,
                canRetryStage: false,
                snippet: 'b=$d/audio-bridge.dll; r=$d/audio-bridge.runtimeconfig.json; h=' + DLL_SHA_PATH + '; s=' + assetSha + '; p=' + shellQuote(stagePath) + '; ' +
                    'if [ -f $b ] && [ -f $r ] && [ "$(cat $h 2>/dev/null)" = "$s" ]; then ' +
                    'rm -f "$p"; echo EXTRACTED_CACHED=1; ' +
                    'else ' + instFn +
                    buildJsonWriteExpr(RUNTIME_CONFIG_MIN_JSON, '$r.tmp') + '; w $r.tmp $r; ' +
                    'gzip -dc < "$p" > $b.tmp; rm -f "$p"; w $b.tmp $b; ' +
                    'printf %s "$s" > $h.tmp; w $h.tmp $h; ' +
                    'echo "EXTRACTED_BYTES=$(wc -c < $b)"; ' +
                    'fi'
            };
        }
        return {
            stagePath: '',
            canRetryStage: false,
            snippet: 'b=$d/audio-bridge.dll; r=$d/audio-bridge.runtimeconfig.json; h=' + DLL_SHA_PATH + '; s=' + assetSha + '; ' +
                'if [ -f $b ] && [ -f $r ] && [ "$(cat $h 2>/dev/null)" = "$s" ]; then ' +
                'echo EXTRACTED_CACHED=1; ' +
                'else ' + instFn +
                buildJsonWriteExpr(RUNTIME_CONFIG_MIN_JSON, '$r.tmp') + '; w $r.tmp $r; ' +
                'base64 -d < ' + shellQuote(asset.path) + ' | gzip -dc > $b.tmp; w $b.tmp $b; ' +
                'printf %s "$s" > $h.tmp; w $h.tmp $h; ' +
                'echo "EXTRACTED_BYTES=$(wc -c < $b)"; ' +
                'fi'
        };
    }

    function buildWriteConfigSnippet(cfg) {
        var json = JSON.stringify({
            enabled: cfg.enabled !== false,
            soundMode: cfg.soundMode,
            cinemaStyle: cfg.cinemaStyle,
            nightStyle: cfg.nightStyle,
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
        var ppid = process.pid;
        var pstart = readParentStartTicks(ppid);
        var pstartInit = pstart > 0
            ? ('ps=' + String(pstart) + '; ')
            : ('ps=$(awk -F") " \'{split($2,a);print a[20]}\' /proc/' + ppid + '/stat 2>/dev/null); ps=${ps:--1}; ');
        return pstartInit +
            'printf "%s %s" ' + String(ppid) + ' "$ps" > ' + PARENT_PID_PATH + '; ' +
            'c=$d/config.json.tmp; ' +
            buildJsonWriteExpr(json, '$c') +
            ' && chmod 0644 $c && (chsmack -a _ $c 2>/dev/null || true) && mv -f $c $d/config.json';
    }

    function extractBinary(forceStage) {
        return ensureExec().then(function () {
            var plan = prepareExtractPlan(Boolean(forceStage));
            var cmd = 'set -e; d=' + WORK_DIR + '; mkdir -p $d; chmod 0755 $d; ' +
                'chsmack -a _ $d 2>/dev/null || true; ' +
                plan.snippet;
            return execChecked(cmd, 15000, 'extractBinary').then(function (r) {
                cleanupStageTemp(plan.stagePath);
                log('helper extracted: ' + String((r && r.stdout) || '').replace(/\s+/g, ' ').trim());
                return true;
            }, function (err) {
                cleanupStageTemp(plan.stagePath);
                if (plan.canRetryStage && /VAB_CACHE_MISS|rc=43/.test(String(err && err.message || err))) {
                    return extractBinary(true);
                }
                throw err;
            });
        });
    }

    function writeHelperConfig(cfg, opts) {
        var captureVol = Boolean(opts && opts.captureSpeakerVolume);
        var cmd = 'set -e; d=' + WORK_DIR + '; mkdir -p $d; chmod 0755 $d; ' +
            'chsmack -a _ $d 2>/dev/null || true; ' +
            buildWriteConfigSnippet(cfg);
        if (captureVol) {
            cmd += '; v=$(amixer -c 0 cget "name=speaker out gain" 2>/dev/null | awk -F= \'/values=/{v=$2} END{sub(/,.*/,x,v); gsub(/[^0-9]/,x,v); print v}\'); echo "SPK_VOL=$v"';
        }
        return execChecked(cmd, 5000, 'writeHelperConfig').then(function (r) {
            if (captureVol && r && typeof r === 'object') {
                r.speakerVolume = parseSpeakerVolumeLine(r.stdout);
            }
            return r;
        });
    }

    function extractAndWriteConfig(cfg, forceStage) {
        return ensureExec().then(function () {
            // [N6]: Batch extractBinary (.dll.sha cached) + writeHelperConfig into 1 FIFO when within safe command budget.
            var plan = prepareExtractPlan(Boolean(forceStage));
            var combined = 'set -e; d=' + WORK_DIR + '; mkdir -p $d; chmod 0755 $d; ' +
                'chsmack -a _ $d 2>/dev/null || true; ' +
                plan.snippet + '; ' +
                buildWriteConfigSnippet(cfg);
            if (Buffer.byteLength(combined, 'utf8') < 1950) {
                return execChecked(combined, 15000, 'extractAndWriteConfig').then(function (r) {
                    cleanupStageTemp(plan.stagePath);
                    log('helper prepared: ' + String((r && r.stdout) || '').replace(/\s+/g, ' ').trim());
                    return r;
                }, function (err) {
                    cleanupStageTemp(plan.stagePath);
                    if (plan.canRetryStage && /VAB_CACHE_MISS|rc=43/.test(String(err && err.message || err))) {
                        return extractAndWriteConfig(cfg, true);
                    }
                    throw err;
                });
            }
            cleanupStageTemp(plan.stagePath);
            return extractBinary(forceStage).then(function () {
                return writeHelperConfig(cfg);
            });
        });
    }

    function stopUnitOnly() {
        var cmd = buildStopUnitCommand();
        // [SG1]: Cap timeout at 7500 ms so stopUnitOnly stays cleanly inside STOP_BUDGET_MS (9000 ms).
        return execChecked(cmd, 7500, 'stopUnitOnly').then(function (r) {
            var out = String((r && r.stdout) || '');
            r.cleanStopped = /CLEAN_STOP=1/.test(out);
            r.unitState = parseStoppedUnitState(out);
            r.loadState = parseStoppedLoadState(out);
            r.unitCleared = isUnitCleared(r.unitState, r.loadState);
            return r;
        });
    }

    function startWatcher(cfg, startOpts) {
        startOpts = startOpts || {};
        var graceSec = Math.max(DEFAULT_PARENT_GRACE_SEC, parseInt(startOpts.parentGraceSec, 10) || DEFAULT_PARENT_GRACE_SEC);
        return stopUnitOnly().catch(function (stopErr) {
            var sm = String(stopErr && stopErr.message || stopErr);
            if (!/timed out/i.test(sm)) throw stopErr;
            log('startWatcher: first stopUnitOnly timed out — retrying stop/reset-failed');
            return { unitState: 'timeout', loadState: '', unitCleared: false };
        }).then(function (stopRes) {
            // [SG1]: Retry stopUnitOnly immediately ONLY when unit is still running/deactivating/failed/timed-out.
            // When unit is already inactive with sticky LoadState=loaded, try systemd-run directly and fall back to
            // a single reset-failed retry only if systemd-run actually reports UnitExists.
            if (stopRes && !isUnitStopped(stopRes.unitState)) {
                log('startWatcher: unit still ' + stopRes.unitState + (stopRes.loadState ? ' (load=' + stopRes.loadState + ')' : '') + ' after stopUnitOnly — retrying stop/reset-failed');
                return stopUnitOnly();
            }
            return stopRes;
        }).then(function () {
            // Stage DLL & config strictly AFTER stopUnitOnly() (and any retry) finishes so an async
            // stopCleanup (`rm -rf /tmp/vetro-audio-bridge`) from a rapid disable->install->enable
            // cannot delete the freshly extracted audio-bridge.dll right before systemd-run.
            return extractAndWriteConfig(cfg);
        }).then(function () {
            var ppid = process.pid;
            var pstart = readParentStartTicks(ppid);
            // UEP-safe signed /bin/sh -c ExecStopPost safety net (zero unsigned .sh files!)
            // Unmounts pp-whitelist RAM bind-mount and runs --restore-only (with shell AVOC DB fallback) ONLY if the watcher did not exit cleanly via clean-stopped sentinel.
            var stopPostCmd = '/bin/sh -c "' + ppWhitelist.buildExecStopPostSnippet(startOpts.ppWhitelistPath) +
                ';[ -f /tmp/vab.ok ]||{ d=' + DLL_PATH + ';[ -f $d ]&&' + DOTNET_BIN +
                ' $d --restore-only||{ ' + buildRestoreTvDspSnippet() + ';rm -f /dev/shm/vab_*;rmmod vab_edid vab_spatial;};};true"';
            var args = [
                'systemd-run',
                '--unit=' + UNIT_NAME,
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
            var cmd = 'rm -f ' + STATUS_PATH + ';' + cmdParts.join(' ');
            return execChecked(cmd, 12000, 'startWatcher').catch(function (err) {
                var msg = String(err && err.message || err);
                if (!/already exists|unitexists|file exists/i.test(msg)) throw err;
                log('startWatcher: transient unit still exists — running reset-failed & retrying once');
                return stopUnitOnly().then(function () {
                    return extractAndWriteConfig(cfg);
                }).then(function () {
                    return execChecked(cmd, 12000, 'startWatcher');
                });
            }).then(function (r) {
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
            var cmd = 'if [ -f ' + DLL_PATH + ' ]; then DOTNET_EnableDiagnostics=0 COMPlus_EnableDiagnostics=0 ' + DOTNET_BIN + ' ' + DLL_PATH + ' --restore-only; else ' + buildRestoreTvDspSnippet() + '; rm -f /dev/shm/vab_es_ring; rmmod vab_edid vab_spatial >/dev/null 2>&1 || true; echo \'{"ok":true,"message":"helper-not-staged"}\'; fi';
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

    function stepDownNightVolume(profile, minVol) {
        var safeProfile = profile === 'gentle' ? 'gentle' : 'full';
        if (typeof execFn !== 'function') {
            return Promise.resolve({ ok: false, adjusted: false, profile: safeProfile, reason: 'exec-unavailable' });
        }
        var cmd = buildNightVolumeGuardCommand(safeProfile, minVol);
        return execFn(cmd, 4000).then(function (r) {
            if (r && r.timed_out) {
                return { ok: false, adjusted: false, profile: safeProfile, reason: 'timeout' };
            }
            return parseJsonLine(r && r.stdout) || { ok: false, adjusted: false, profile: safeProfile, reason: 'unparseable-reply' };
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
            var cleanCmd = buildStopCleanupCommand();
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
        stepDownNightVolume: stepDownNightVolume,
        stopAndCleanup: stopAndCleanup
    };
}

module.exports = {
    WORK_DIR: WORK_DIR,
    DLL_PATH: DLL_PATH,
    DLL_SHA_PATH: DLL_SHA_PATH,
    STATUS_PATH: STATUS_PATH,
    LAST_VERIFY_PATH: LAST_VERIFY_PATH,
    UNIT_NAME: UNIT_NAME,
    LEGACY_UNIT_NAME: LEGACY_UNIT_NAME,
    RUNTIME_CONFIG_JSON: RUNTIME_CONFIG_JSON,
    parseJsonLine: parseJsonLine,
    parseSpeakerVolumeLine: parseSpeakerVolumeLine,
    readParentStartTicks: readParentStartTicks,
    buildRestoreTvDspSnippet: buildRestoreTvDspSnippet,
    buildStopUnitCommand: buildStopUnitCommand,
    buildStopCleanupCommand: buildStopCleanupCommand,
    buildNightVolumeGuardCommand: buildNightVolumeGuardCommand,
    decodeZ85: decodeZ85,
    createHelperManager: createHelperManager
};
