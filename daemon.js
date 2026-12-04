'use strict';

var fs = require('fs');
var path = require('path');
var http = require('http');
var crypto = require('crypto');
var alsa = require('./alsa.js');
var debugExport = require('./debug-export.js');

var UNIT_NAME = 'vetro-audio-bridge';
var DEFAULT_IPC_PORT = 18103;
var WATCHDOG_MS = 15000;

function quote(value) {
    return "'" + String(value || '').replace(/'/g, "'\\''") + "'";
}

function parseProcStatStartTicks(statText) {
    var txt = String(statText || '');
    var closeParen = txt.lastIndexOf(')');
    if (closeParen < 0) return '0';
    var rest = txt.slice(closeParen + 1).replace(/^\s+/, '').split(/\s+/);
    var ticks = rest.length > 19 ? rest[19] : '';
    return /^\d+$/.test(ticks) ? ticks : '0';
}

function readProcStartTicks(pid) {
    try {
        if (!pid || pid <= 0) return '0';
        return parseProcStatStartTicks(fs.readFileSync('/proc/' + pid + '/stat', 'utf8'));
    } catch (e) {
        return '0';
    }
}

function shellScriptCmd(script) {
    var bytes = Buffer.from ? Buffer.from(script) : new Buffer(script);
    return 'echo ' + bytes.toString('base64') + ' | base64 -d | sh';
}

function createDaemonManager(opts) {
    opts = opts || {};
    var ctx = opts.ctx || {};
    var log = opts.log || function () {};
    var onDebugEvent = typeof opts.onDebugEvent === 'function' ? opts.onDebugEvent : function () {};
    var onSessionStateChange = typeof opts.onSessionStateChange === 'function' ? opts.onSessionStateChange : null;
    var getConfig = opts.getConfig || function () { return {}; };
    var ipcPort = typeof opts.ipcPort === 'number' ? opts.ipcPort : DEFAULT_IPC_PORT;
    var watchdogMs = typeof opts.watchdogMs === 'number' && opts.watchdogMs >= 50 ? opts.watchdogMs : WATCHDOG_MS;
    var watchdogCheckMs = typeof opts.watchdogCheckMs === 'number' && opts.watchdogCheckMs >= 10 ? opts.watchdogCheckMs : 2000;
    var assetPath = opts.assetPath || path.join(__dirname, 'audio-bridge.dll.gz.b64');
    var workDir = ctx.dir || opts.workDir || null;

    var platformReport = null;
    var platformCheckPromise = null;
    var lastPlatformCheckAt = 0;
    var daemonRunning = false;
    var activeSession = null;
    var watchdogTimer = null;
    var lastSyncAt = 0;
    var startingPromise = null;
    var lastError = null;
    var lastAlsa = null;
    var lastAlsaReadAt = 0;
    var lastAlsaSource = null;

    var TRANSIENT_PLATFORM_ERR_RE = /no root agent|not connected|timed out|timeout|econnrefused|epipe|broken pipe|busy/i;

    function isTransientPlatformError(rep) {
        if (!rep) return true;
        if (rep.supported) return false;
        if (rep.dec1MixerPresent === false) return false;
        if (Array.isArray(rep.missingSymbols) && rep.missingSymbols.length > 0) return false;
        return typeof rep.error === 'string' && TRANSIENT_PLATFORM_ERR_RE.test(rep.error);
    }

    function runtimeDir() {
        if (!workDir) throw new Error('Plugin work directory unavailable');
        var rt = path.join(workDir, 'runtime');
        if (!fs.existsSync(rt)) fs.mkdirSync(rt, 448); // 0700
        var info = fs.lstatSync(rt);
        if (info.isSymbolicLink() || !info.isDirectory()) {
            throw new Error('Unsafe runtime directory');
        }
        return rt;
    }

    function restoreAlsaExecStopPostArg() {
        // Signed /bin/sh -c must be the executable because Samsung UEP blocks unsigned script files.
        // Guard on resolved 'MULTIMEDIA DEC1' index so clean idle exit never mutes native AVPlay (DEC0).
        return quote('/bin/sh -c "d=$(amixer -c 0 cget \'name=main out source select\' 2>/dev/null | grep \'MULTIMEDIA DEC1\' | cut -d# -f2 | cut -d\' \' -f1); if amixer -c 0 cget \'name=main out source select\' 2>/dev/null | grep -q values=${d:-11}$; then amixer -c 0 cset \'name=main out mute\' on >/dev/null 2>&1 || true; amixer -c 0 cset \'name=main out source disconnect\' 0 >/dev/null 2>&1 || true; ' + alsa.restoreTvDspSnippet() + '; fi"');
    }

    function ensureBinaryPrepared() {
        if (!workDir) throw new Error('Plugin work directory unavailable');
        if (!fs.existsSync(workDir)) fs.mkdirSync(workDir, 448);
        var encoded = fs.readFileSync(assetPath, 'utf8').replace(/\s+/g, '');
        var sha = crypto.createHash('sha256').update(encoded, 'utf8').digest('hex');
        var dllPath = path.join(workDir, 'audio-bridge.dll');
        var stampPath = path.join(workDir, 'audio-bridge.sha256');
        var currentStamp = '';
        try { currentStamp = fs.readFileSync(stampPath, 'utf8').replace(/\s+/g, ''); } catch (e) { currentStamp = ''; }

        if (currentStamp === sha && fs.existsSync(dllPath)) {
            return { dllPath: dllPath, sha: sha, unpacked: false };
        }

        // Write .gz.b64 directly via Vetro's Node fs (no shell arg length issue) and decompress cleanly
        var gzBuf = Buffer.from ? Buffer.from(encoded, 'base64') : new Buffer(encoded, 'base64');
        var zlib = require('zlib');
        var dllBuf = zlib.gunzipSync(gzBuf);
        var tmpPath = dllPath + '.new';
        fs.writeFileSync(tmpPath, dllBuf, { mode: 384 }); // 0600
        fs.renameSync(tmpPath, dllPath);
        fs.writeFileSync(stampPath, sha + '\n', { mode: 384 });
        return { dllPath: dllPath, sha: sha, unpacked: true };
    }

    function execCmd(cmd, timeoutMs) {
        if (!ctx || typeof ctx.execute !== 'function') {
            return Promise.reject(new Error('exec permission not available'));
        }
        return ctx.execute(cmd, timeoutMs || 10000);
    }

    function internalRequest(method, reqPath, bodyObj, timeoutMs) {
        return new Promise(function (resolve, reject) {
            var payload = bodyObj != null ? JSON.stringify(bodyObj) : '';
            var headers = { 'Connection': 'close' };
            if (payload) {
                headers['Content-Type'] = 'application/json';
                headers['Content-Length'] = Buffer.byteLength(payload, 'utf8');
            }
            var reqOpts = {
                hostname: '127.0.0.1',
                port: ipcPort,
                path: reqPath,
                method: method || 'GET',
                headers: headers
            };
            var req = http.request(reqOpts, function (res) {
                var chunks = [];
                res.on('data', function (c) { chunks.push(c); });
                res.on('end', function () {
                    var raw = chunks.length ? Buffer.concat(chunks).toString('utf8') : '{}';
                    var parsed = null;
                    try { parsed = JSON.parse(raw); } catch (e) { parsed = { ok: false, raw: raw }; }
                    resolve({ status: res.statusCode || 500, body: parsed });
                });
                res.on('error', reject);
            });
            req.setTimeout(timeoutMs || 10000, function () {
                try { req.destroy(); } catch (e) {}
                reject(new Error('Daemon IPC timeout'));
            });
            req.on('error', reject);
            if (payload) req.write(payload);
            req.end();
        });
    }

    function waitForHealth(deadlineMs) {
        return new Promise(function (resolve, reject) {
            function attempt() {
                internalRequest('GET', '/internal/health', null, 1000).then(function (r) {
                    if (r.status === 200 && r.body && r.body.ok) {
                        daemonRunning = true;
                        resolve(r.body);
                        return;
                    }
                    retry();
                }, function () {
                    retry();
                });
            }
            function retry() {
                if (Date.now() >= deadlineMs) {
                    reject(new Error('AudioBridge daemon did not become ready in time'));
                    return;
                }
                setTimeout(attempt, 120);
            }
            attempt();
        });
    }

    function platformCheck() {
        if (platformCheckPromise) return platformCheckPromise;
        lastPlatformCheckAt = Date.now();
        var prep;
        try {
            prep = ensureBinaryPrepared();
        } catch (err) {
            lastError = err && err.message ? err.message : String(err);
            platformReport = { ok: false, supported: false, error: lastError };
            return Promise.resolve(platformReport);
        }
        var cmd = shellScriptCmd(
            'set -e\n' +
            'export DOTNET_EnableDiagnostics=0\n' +
            '/usr/bin/dotnet ' + quote(prep.dllPath) + ' --self-test >/dev/null\n' +
            '/usr/bin/dotnet ' + quote(prep.dllPath) + ' --check-platform || true\n'
        );
        platformCheckPromise = execCmd(cmd, 12000).then(function (r) {
            var parsed = null;
            var lines = String(r.stdout || '').split(/\r?\n/);
            for (var i = lines.length - 1; i >= 0; i--) {
                var line = lines[i].replace(/^\s+|\s+$/g, '');
                if (line.charAt(0) === '{') {
                    try { parsed = JSON.parse(line); break; } catch (e) { parsed = null; }
                }
            }
            if (!parsed || typeof parsed !== 'object') {
                parsed = { ok: false, supported: false, error: r.stderr || ('exit ' + r.exit_code) };
            }
            platformReport = parsed;
            lastError = parsed.supported ? null : (parsed.error || 'Platform check unsupported');
            platformCheckPromise = null;
            return parsed;
        }, function (err) {
            lastError = err && err.message ? err.message : String(err);
            platformReport = { ok: false, supported: false, error: lastError };
            platformCheckPromise = null;
            return platformReport;
        });
        return platformCheckPromise;
    }

    function maybeRetryPlatformCheck(minIntervalMs) {
        var gap = typeof minIntervalMs === 'number' ? minIntervalMs : 10000;
        if (!isTransientPlatformError(platformReport) || platformCheckPromise || (Date.now() - lastPlatformCheckAt) < gap) {
            return Promise.resolve(platformReport);
        }
        return platformCheck();
    }

    function ensureRunning() {
        return internalRequest('GET', '/internal/health', null, 800).then(function (r) {
            if (r.status === 200 && r.body && r.body.ok) {
                daemonRunning = true;
                return r.body;
            }
            return launchDaemon();
        }, function () {
            return launchDaemon();
        });
    }

    function launchDaemon() {
        if (startingPromise) return startingPromise;
        startingPromise = Promise.resolve().then(function () {
            var prep = ensureBinaryPrepared();
            var rt = runtimeDir();
            var execStopPost = restoreAlsaExecStopPostArg();
            var cfg = getConfig();
            var idleTimeout = typeof cfg.idleTimeoutSec === 'number' && cfg.idleTimeoutSec >= 10
                ? Math.floor(cfg.idleTimeoutSec) : 60;
            var useDebug = Boolean(cfg.debugMode && (!cfg.debugUntilMs || Date.now() < cfg.debugUntilMs));
            var parentPid = process.pid > 0 ? process.pid : 0;
            var parentStartTicks = parentPid > 0 ? readProcStartTicks(parentPid) : '0';

            var cmd = shellScriptCmd(
                'set -e\n' +
                'if ! systemctl is-active --quiet ' + UNIT_NAME + '.service; then\n' +
                'systemctl stop ' + UNIT_NAME + '.service >/dev/null 2>&1 || true\n' +
                'systemctl reset-failed ' + UNIT_NAME + '.service >/dev/null 2>&1 || true\n' +
                'systemd-run --unit=' + UNIT_NAME + ' --collect ' +
                '-p Nice=-5 ' +
                '-p Environment=DOTNET_EnableDiagnostics=0 ' +
                '-p Environment=DOTNET_ThreadPool_UnfairSemaphoreSpinLimit=0 ' +
                '-p Restart=no ' +
                '-p TimeoutStopSec=2s ' +
                '-p ExecStopPost=' + execStopPost + ' ' +
                '-p StandardOutput=null -p StandardError=null ' +
                '/usr/bin/dotnet ' + quote(prep.dllPath) + ' --daemon --port ' + ipcPort +
                ' --idle-timeout ' + idleTimeout + ' --state-dir ' + quote(rt) +
                (parentPid > 0 ? ' --parent-pid ' + parentPid : '') +
                (parentStartTicks && parentStartTicks !== '0' ? ' --parent-start-ticks ' + parentStartTicks : '') +
                (useDebug ? ' --debug' : '') + ' >/dev/null 2>&1\n' +
                'fi\n'
            );
            return execCmd(cmd, 10000).then(function (res) {
                if (res && (res.exit_code || res.timed_out)) {
                    throw new Error(res.stderr || 'systemd-run failed for ' + UNIT_NAME);
                }
                return waitForHealth(Date.now() + 6000);
            });
        }).then(function (health) {
            startingPromise = null;
            lastError = null;
            onDebugEvent('daemon', 'started', { ipcPort: ipcPort, debug: Boolean(getConfig().debugMode) });
            return health;
        }, function (err) {
            startingPromise = null;
            daemonRunning = false;
            lastError = err && err.message ? err.message : String(err);
            log('daemon start error: ' + lastError);
            onDebugEvent('daemon', 'launch_error', { error: lastError });
            try {
                var rtErr = getRuntimeDir();
                if (rtErr) {
                    fs.writeFileSync(path.join(rtErr, 'last-launch-error.txt'),
                        new Date().toISOString() + ' ' + debugExport.redactText(lastError) + '\n',
                        { encoding: 'utf8', mode: 384 });
                }
            } catch (e) {}
            throw err;
        });
        return startingPromise;
    }

    function setActiveSession(next) {
        var prev = activeSession;
        var prevHas = Boolean(prev);
        activeSession = next || null;
        var nextHas = Boolean(activeSession);
        if (prevHas !== nextHas && onSessionStateChange) {
            try { onSessionStateChange(nextHas, activeSession, prev); } catch (e) {}
        }
    }

    function clearWatchdog() {
        if (watchdogTimer) {
            clearInterval(watchdogTimer);
            watchdogTimer = null;
        }
    }

    function armWatchdog(sessionSnapshot) {
        setActiveSession(sessionSnapshot || activeSession);
        lastSyncAt = Date.now();
        if (watchdogTimer) return;
        watchdogTimer = setInterval(function () {
            if (!activeSession) {
                clearWatchdog();
                return;
            }
            if ((Date.now() - lastSyncAt) > watchdogMs) {
                onDebugEvent('watchdog', 'watchdog_expired', {
                    watchdogMs: watchdogMs,
                    lastSyncAgeMs: Date.now() - lastSyncAt,
                    sessionId: activeSession ? activeSession.sessionId : null
                });
                log('Node watchdog expired (>' + Math.round(watchdogMs / 1000) + 's without /session/sync); restoring ALSA if DEC1 active');
                restoreAlsaIfDec1();
            }
        }, watchdogCheckMs);
        if (watchdogTimer.unref) watchdogTimer.unref();
    }

    function touchWatchdog(sessionSnapshot) {
        if (sessionSnapshot) setActiveSession(sessionSnapshot);
        lastSyncAt = Date.now();
    }

    function clearSessionState() {
        setActiveSession(null);
        clearWatchdog();
    }

    function restoreAlsa() {
        clearSessionState();
        var stopInternal = daemonRunning
            ? internalRequest('POST', '/internal/restore-alsa', {}, 2000).catch(function () {})
            : Promise.resolve();
        return stopInternal.then(function () {
            return execCmd(alsa.restoreCommand(), 5000).catch(function () {});
        }).then(function () {
            return readAlsaStatus();
        });
    }

    function restoreAlsaIfDec1() {
        clearSessionState();
        var stopInternal = daemonRunning
            ? internalRequest('POST', '/internal/session/stop', {}, 2000).catch(function () {})
            : Promise.resolve();
        return stopInternal.then(function () {
            return execCmd(alsa.restoreIfDec1Command(), 5000).catch(function () {});
        }).then(function () {
            return readAlsaStatus();
        });
    }

    function stop() {
        clearSessionState();
        var shutdownP = daemonRunning
            ? internalRequest('POST', '/internal/shutdown', {}, 1500).catch(function () {})
            : Promise.resolve();
        daemonRunning = false;
        return shutdownP.then(function () {
            return execCmd(
                'systemctl stop ' + UNIT_NAME + '.service >/dev/null 2>&1 || true; ' + alsa.restoreIfDec1Command(),
                8000
            ).catch(function () {});
        });
    }

    function requestIfRunning(method, reqPath, bodyObj, timeoutMs) {
        return internalRequest(method, reqPath, bodyObj, timeoutMs).then(function (r) {
            daemonRunning = true;
            return r;
        }, function (err) {
            if (err && (err.code === 'ECONNREFUSED' || err.code === 'ECONNRESET' || err.code === 'ENOENT')) {
                daemonRunning = false;
                clearSessionState();
                return { status: 404, body: { ok: false, error: 'No active daemon session' } };
            }
            throw err;
        });
    }

    function stopSession(bodyObj, timeoutMs) {
        return internalRequest('POST', '/internal/session/stop', bodyObj || {}, timeoutMs || 6000).then(function (r) {
            daemonRunning = true;
            if (!r.body || !r.body.ignored) {
                clearSessionState();
            }
            return r;
        }, function (err) {
            if (err && (err.code === 'ECONNREFUSED' || err.code === 'ECONNRESET' || err.code === 'ENOENT')) {
                daemonRunning = false;
                clearSessionState();
                return execCmd(alsa.restoreIfDec1Command(), 5000).catch(function () {}).then(function () {
                    return { status: 200, body: { ok: true, alsaRestored: true, daemonWasStopped: true } };
                });
            }
            clearSessionState();
            return restoreAlsa().catch(function () {}).then(function () {
                throw err;
            });
        });
    }

    function readAlsaStatus(opts) {
        var maxAgeMs = opts && typeof opts.maxAgeMs === 'number' ? opts.maxAgeMs : 0;
        if (maxAgeMs > 0 && lastAlsa && (Date.now() - lastAlsaReadAt) < maxAgeMs) {
            return Promise.resolve(lastAlsa);
        }
        return execCmd(alsa.readStatusCommand(), 4000).then(function (r) {
            lastAlsa = alsa.parseStatus(r && r.stdout);
            lastAlsaReadAt = Date.now();
            lastAlsaSource = 'exec';
            return lastAlsa;
        }, function () {
            return lastAlsa;
        });
    }

    function refreshLiveTelemetry() {
        if (!daemonRunning) return Promise.resolve(null);
        return internalRequest('GET', '/internal/health', null, 1200).then(function (r) {
            if (r.status === 200 && r.body && r.body.ok) {
                daemonRunning = true;
                if (r.body.alsa) {
                    lastAlsa = r.body.alsa;
                    lastAlsaReadAt = Date.now();
                    lastAlsaSource = 'daemon-cache';
                }
                if (r.body.activeSession) {
                    setActiveSession(r.body.activeSession);
                } else {
                    clearSessionState();
                }
                return r.body;
            }
            daemonRunning = false;
            clearSessionState();
            return null;
        }, function () {
            daemonRunning = false;
            clearSessionState();
            return null;
        });
    }

    function getRuntimeDir() {
        try { return runtimeDir(); } catch (e) { return null; }
    }

    function setDebugMode(enabled) {
        if (!daemonRunning) {
            return Promise.resolve({ ok: true, forwarded: false, debugEnabled: !!enabled });
        }
        return requestIfRunning('POST', '/internal/debug', { enabled: !!enabled }, 2500).then(function (r) {
            if (r && r.status === 200 && r.body && r.body.ok) {
                return { ok: true, forwarded: true, debugEnabled: Boolean(r.body.debugEnabled) };
            }
            return { ok: true, forwarded: false, debugEnabled: !!enabled };
        }, function () {
            return { ok: true, forwarded: false, debugEnabled: !!enabled };
        });
    }

    function parseJsonlText(txt, maxLines) {
        if (!txt) return [];
        var rawLines = String(txt).split(/\r?\n/);
        var out = [];
        var start = Math.max(0, rawLines.length - (maxLines || 300));
        for (var i = start; i < rawLines.length; i++) {
            var line = rawLines[i].replace(/^\s+|\s+$/g, '');
            if (!line) continue;
            try { out.push(JSON.parse(line)); } catch (e) { out.push(line); }
        }
        return out;
    }

    function getDaemonDebugSnapshot() {
        var rt = getRuntimeDir();
        var liveP = daemonRunning
            ? requestIfRunning('GET', '/internal/debug/snapshot', null, 3000).then(function (r) {
                return (r && r.status === 200 && r.body && r.body.ok) ? r.body : null;
            }, function () { return null; })
            : Promise.resolve(null);

        return liveP.then(function (live) {
            var diskLastSession = rt ? debugExport.readJsonFileSafe(path.join(rt, 'last-session-debug.json')) : null;
            var prevEvTxt = rt ? debugExport.readTextFileCapped(path.join(rt, 'daemon-events.jsonl.prev'), 32768) : '';
            var curEvTxt = rt ? debugExport.readTextFileCapped(path.join(rt, 'daemon-events.jsonl'), 65536) : '';
            var diskEvents = parseJsonlText(prevEvTxt + '\n' + curEvTxt, 350);
            var crashLog = rt ? debugExport.readTextFileCapped(path.join(rt, 'daemon-crash.log'), 16384) : '';
            var launchError = rt ? debugExport.readTextFileCapped(path.join(rt, 'last-launch-error.txt'), 4096) : '';
            return {
                live: live,
                diskLastSession: diskLastSession,
                diskEvents: diskEvents,
                crashLog: crashLog,
                launchError: launchError
            };
        });
    }

    function captureLiveSnapshot(label) {
        var tag = label || 'MANUAL_LIVE';
        var tryLive = daemonRunning
            ? requestIfRunning('POST', '/internal/debug/mark', { label: tag }, 5000).then(function (r) {
                if (r && r.status === 200 && r.body && r.body.ok && r.body.snapshot) {
                    return r.body.snapshot;
                }
                return null;
            }, function () { return null; })
            : Promise.resolve(null);

        return tryLive.then(function (snap) {
            if (snap) return snap;
            var idleCmd = shellScriptCmd(
                'date -u +%Y-%m-%dT%H:%M:%SZ 2>/dev/null || true\n' +
                'cat /proc/uptime 2>/dev/null || true\n' +
                alsa.readStatusCommand() + '\n' +
                'echo "===DMESG==="\n' +
                'dmesg 2>/dev/null | grep -iE "ADBG|AV_SYNC|Codec\\[|UnderFlw|FirstFeed|MCH PCM|dev\\[7\\]|comprC2D|DEC1|earc|spdif|hdmi|arc" | tail -n 60 || true\n'
            );
            return execCmd(idleCmd, 6000).then(function (r) {
                var out = String((r && r.stdout) || '');
                var parts = out.split('===DMESG===');
                return {
                    tag: tag,
                    tsUtc: new Date().toISOString(),
                    daemonRunning: false,
                    alsaAndUptime: debugExport.redactText(parts[0] || ''),
                    dmesgTail: debugExport.redactText(parts[1] || '')
                };
            }, function (err) {
                return {
                    tag: tag,
                    tsUtc: new Date().toISOString(),
                    daemonRunning: false,
                    error: debugExport.redactText(err && err.message ? err.message : String(err))
                };
            });
        });
    }

    function collectSystemDiagnostics() {
        var cmd = shellScriptCmd(debugExport.buildSystemSnapshotCommand());
        return execCmd(cmd, 10000).then(function (r) {
            var stdout = String((r && r.stdout) || '');
            var stderr = String((r && r.stderr) || '');
            var errMsg = '';
            if (r && r.timed_out) errMsg = 'System snapshot timed out';
            else if (r && r.exit_code && !stdout) errMsg = 'exit_code=' + r.exit_code + ' ' + stderr;
            return {
                ok: !errMsg,
                error: errMsg || null,
                parsed: debugExport.parseSystemSnapshot(stdout)
            };
        }, function (err) {
            return {
                ok: false,
                error: debugExport.redactText(err && err.message ? err.message : String(err)),
                parsed: {}
            };
        });
    }

    function clearDebugLogs() {
        var rt = getRuntimeDir();
        if (rt) debugExport.clearRuntimeDebugFiles(rt);
        return true;
    }

    return {
        platformCheck: platformCheck,
        needsPlatformRetry: function () {
            return isTransientPlatformError(platformReport);
        },
        maybeRetryPlatformCheck: maybeRetryPlatformCheck,
        ensureRunning: ensureRunning,
        request: function (method, reqPath, bodyObj, timeoutMs) {
            return ensureRunning().then(function () {
                return internalRequest(method, reqPath, bodyObj, timeoutMs);
            });
        },
        requestIfRunning: requestIfRunning,
        stopSession: stopSession,
        armWatchdog: armWatchdog,
        touchWatchdog: touchWatchdog,
        clearSessionState: clearSessionState,
        restoreAlsa: restoreAlsa,
        stop: stop,
        readAlsaStatus: readAlsaStatus,
        refreshLiveTelemetry: refreshLiveTelemetry,
        getRuntimeDir: getRuntimeDir,
        setDebugMode: setDebugMode,
        getDaemonDebugSnapshot: getDaemonDebugSnapshot,
        captureLiveSnapshot: captureLiveSnapshot,
        collectSystemDiagnostics: collectSystemDiagnostics,
        clearDebugLogs: clearDebugLogs,
        getState: function () {
            return {
                daemonRunning: daemonRunning,
                platformReport: platformReport,
                activeSession: activeSession,
                lastAlsa: lastAlsa,
                lastAlsaReadAt: lastAlsaReadAt,
                lastAlsaSource: lastAlsaSource,
                lastError: lastError
            };
        }
    };
}

module.exports = {
    createDaemonManager: createDaemonManager,
    parseProcStatStartTicks: parseProcStatStartTicks,
    UNIT_NAME: UNIT_NAME,
    DEFAULT_IPC_PORT: DEFAULT_IPC_PORT
};
