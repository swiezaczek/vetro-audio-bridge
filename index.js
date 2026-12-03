'use strict';

var fs = require('fs');
var os = require('os');
var address = require('./address.js');
var daemonLib = require('./daemon.js');
var httpApi = require('./http-api.js');
var ui = require('./ui.js');

var VERSION = '0.1.0';
var MAX_BODY = 4096;

module.exports = function (ctx) {
    ctx = ctx || {};

    function readConfig() {
        var raw = null;
        try {
            if (ctx.config && typeof ctx.config.get === 'function') raw = ctx.config.get();
        } catch (e) { raw = null; }
        return raw && typeof raw === 'object' ? raw : {};
    }

    function writeConfig(patch) {
        var cur = readConfig();
        var next = {};
        var keys = Object.keys(cur);
        for (var i = 0; i < keys.length; i++) next[keys[i]] = cur[keys[i]];
        var pKeys = Object.keys(patch || {});
        for (var j = 0; j < pKeys.length; j++) next[pKeys[j]] = patch[pKeys[j]];
        if (ctx.config && typeof ctx.config.set === 'function') {
            try { ctx.config.set(next); } catch (e) { log('config save failed: ' + (e && e.message || e)); }
        }
        return next;
    }

    function readText(file) {
        try { return fs.readFileSync(file, 'utf8'); } catch (e) { return ''; }
    }

    var cfg = readConfig();
    var port = typeof cfg.port === 'number' && cfg.port % 1 === 0 && cfg.port >= 1024 && cfg.port < 65536
        ? cfg.port : httpApi.DEFAULT_PORT;
    var enabled = cfg.enabled !== false;
    var mode = address.chooseMode(cfg.proxy, address.tizenMajor(readText('/etc/tizen-release')));
    var bindHost = mode === 'lan' ? '0.0.0.0' : '127.0.0.1';
    var logs = [];
    var running = false;
    var lastError = null;
    var queue = Promise.resolve();
    var retryDelays = Array.isArray(ctx.platformRetryDelays)
        ? ctx.platformRetryDelays
        : [3000, 5000, 10000, 15000, 30000, 60000];
    var platformRetryTimer = null;
    var platformRetryAttempt = 0;

    function clearPlatformRetry() {
        if (platformRetryTimer) {
            clearTimeout(platformRetryTimer);
            platformRetryTimer = null;
        }
        platformRetryAttempt = 0;
    }

    function schedulePlatformRetry() {
        if (!running || typeof daemon.needsPlatformRetry !== 'function' || !daemon.needsPlatformRetry()) return;
        if (platformRetryTimer) return;
        if (platformRetryAttempt >= retryDelays.length + 4) return;
        var delayMs = retryDelays[Math.min(platformRetryAttempt, retryDelays.length - 1)];
        platformRetryAttempt++;
        platformRetryTimer = setTimeout(function () {
            platformRetryTimer = null;
            if (!running) return;
            daemon.platformCheck().catch(function () {}).then(function () {
                if (running && daemon.needsPlatformRetry()) {
                    schedulePlatformRetry();
                } else {
                    clearPlatformRetry();
                }
            });
        }, delayMs);
        if (platformRetryTimer && platformRetryTimer.unref) platformRetryTimer.unref();
    }

    function displayHost() {
        return mode === 'lan' ? (address.lanAddress(os.networkInterfaces()) || '127.0.0.1') : '127.0.0.1';
    }

    function noop() {}
    function serial(fn) {
        var p = queue.then(fn, fn);
        queue = p.then(noop, noop);
        return p;
    }

    function log(msg) {
        logs.push(new Date().toISOString().slice(11, 19) + ' ' + msg);
        if (logs.length > 80) logs.shift();
    }

    function normalizedConfig() {
        var c = readConfig();
        var outMode = c.outputMode === 'stereo-downmix' ? 'stereo-downmix' : 'auto-mch';
        var avOffset = typeof c.avOffsetMs === 'number' && isFinite(c.avOffsetMs)
            ? Math.max(-1000, Math.min(1000, Math.round(c.avOffsetMs))) : 0;
        var gainTrim = typeof c.gainTrimDb === 'number' && isFinite(c.gainTrimDb)
            ? Math.max(-10, Math.min(10, Math.round(c.gainTrimDb))) : 0;
        var idleSec = typeof c.idleTimeoutSec === 'number' && isFinite(c.idleTimeoutSec)
            ? Math.max(10, Math.min(3600, Math.round(c.idleTimeoutSec))) : 60;
        return {
            enabled: c.enabled !== false,
            outputMode: outMode,
            avOffsetMs: avOffset,
            gainTrimDb: gainTrim,
            idleTimeoutSec: idleSec,
            port: port
        };
    }

    var daemon = daemonLib.createDaemonManager({
        ctx: ctx,
        log: log,
        getConfig: normalizedConfig
    });

    var server = httpApi.createHttpServer({
        version: VERSION,
        host: bindHost,
        displayHost: displayHost,
        mode: mode,
        port: port,
        getConfig: normalizedConfig,
        daemon: daemon,
        log: log
    });

    function json(res, code, body) {
        if (res.headersSent) return;
        res.writeHead(code, { 'content-type': 'application/json', 'cache-control': 'no-store' });
        res.end(JSON.stringify(body));
    }

    function readJson(req, cb) {
        var chunks = [];
        var size = 0;
        var done = false;
        function finish(err, val) {
            if (done) return;
            done = true;
            cb(err, val);
        }
        req.on('data', function (c) {
            size += c.length;
            if (size > MAX_BODY) {
                try { req.destroy(); } catch (e) {}
                finish(new Error('Request too large'));
                return;
            }
            chunks.push(c);
        });
        req.on('end', function () {
            var raw = chunks.length ? Buffer.concat(chunks).toString('utf8') : '{}';
            try {
                var parsed = JSON.parse(raw || '{}');
                if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) {
                    finish(new Error('Invalid JSON object'));
                    return;
                }
                finish(null, parsed);
            } catch (e) {
                finish(new Error('Invalid JSON'));
            }
        });
        req.on('error', function (err) { finish(err || new Error('Read error')); });
    }

    function snapshot() {
        var s = server.stats();
        var d = daemon.getState();
        s.running = running;
        s.enabled = enabled;
        s.mode = mode;
        s.version = VERSION;
        s.config = normalizedConfig();
        s.daemonRunning = d.daemonRunning;
        s.platformReport = d.platformReport;
        s.activeSession = d.activeSession;
        s.lastAlsa = d.lastAlsa;
        s.lastError = lastError || d.lastError;
        s.logs = logs.slice(-25);
        return s;
    }

    function setEnabledLive(nextEnabled) {
        return serial(function () {
            enabled = !!nextEnabled;
            writeConfig({ enabled: enabled });
            if (!running) {
                lastError = null;
                return Promise.resolve({ ok: true, status: snapshot() });
            }
            if (enabled) {
                lastError = null;
                return server.listen().then(function () {
                    return { ok: true, status: snapshot() };
                }, function (err) {
                    lastError = err && err.message ? err.message : String(err);
                    return { ok: false, error: lastError, status: snapshot() };
                });
            }
            lastError = null;
            return server.close().then(function () {
                return daemon.stop();
            }).then(function () {
                return { ok: true, status: snapshot() };
            });
        });
    }

    return {
        start: function () {
            running = true;
            lastError = null;
            cfg = readConfig();
            enabled = cfg.enabled !== false;
            return serial(function () {
                if (!running) return Promise.resolve();
                var listenP = enabled
                    ? server.listen().catch(function (err) {
                        lastError = err && err.message ? err.message : String(err);
                        log('listen failed: ' + lastError);
                    })
                    : Promise.resolve();
                return listenP.then(function () {
                    if (!running) return Promise.resolve();
                    // One-shot platform check on start (process exits immediately -> 0 MB RAM idle)
                    return daemon.platformCheck().catch(function () {}).then(function () {
                        if (running && typeof daemon.needsPlatformRetry === 'function' && daemon.needsPlatformRetry()) {
                            schedulePlatformRetry();
                        } else {
                            clearPlatformRetry();
                        }
                    });
                });
            });
        },

        stop: function () {
            running = false;
            clearPlatformRetry();
            return serial(function () {
                return server.close().then(function () {
                    return daemon.stop();
                });
            });
        },

        status: function () {
            return snapshot();
        },

        card: function () {
            var st = daemon.getState();
            var cfgNow = normalizedConfig();
            var ses = st.activeSession;
            var statusVal = !enabled ? 'Disabled' : (ses && ses.track ? ('Active: ' + ses.track.codecName) : 'Ready (idle)');
            var outVal = cfgNow.outputMode === 'stereo-downmix' ? 'Stereo Downmix' : 'Auto MCH 5.1/7.1';
            var trim = cfgNow.gainTrimDb || 0;
            var gainVal = trim === 0
                ? '0 dB (Standard)'
                : (trim === -10 ? '-10 dB (Bit-Exact)' : ((trim > 0 ? '+' : '') + trim + ' dB'));
            var pr = st.platformReport;
            return {
                rows: [
                    { id: 'toggle', label: 'Lossless Audio Bridge', value: statusVal, ticked: enabled },
                    { id: 'output-mode', label: 'Output Mode', value: outVal, ticked: false },
                    { id: 'pcm-gain', label: 'PCM Gain', value: gainVal, ticked: trim !== 0 },
                    { id: 'restore-alsa', label: 'Restore TV Audio', value: 'Reset ALSA', ticked: false }
                ],
                note: pr && !pr.supported ? 'TV platform unsupported' : ('Port ' + port + ' | ' + mode),
                choosable: true
            };
        },

        cardSelect: function (rowId) {
            if (rowId === 'toggle') {
                return setEnabledLive(!enabled).then(function () { return {}; });
            }
            if (rowId === 'output-mode') {
                var cur = normalizedConfig();
                var nextMode = cur.outputMode === 'stereo-downmix' ? 'auto-mch' : 'stereo-downmix';
                writeConfig({ outputMode: nextMode });
                var d = daemon.getState();
                if (d.daemonRunning && d.activeSession) {
                    return daemon.request('POST', '/internal/session/config', {
                        sessionId: d.activeSession.sessionId,
                        outputMode: nextMode
                    }, 3000).catch(function () {}).then(function () { return {}; });
                }
                return Promise.resolve({});
            }
            if (rowId === 'pcm-gain') {
                var curCfg = normalizedConfig();
                var presets = [0, 3, 6, -10, -6, -3];
                var curTrim = curCfg.gainTrimDb || 0;
                var idx = presets.indexOf(curTrim);
                var nextTrim = idx >= 0 ? presets[(idx + 1) % presets.length] : 0;
                writeConfig({ gainTrimDb: nextTrim });
                var gd = daemon.getState();
                if (gd.daemonRunning && gd.activeSession) {
                    return daemon.request('POST', '/internal/session/config', {
                        sessionId: gd.activeSession.sessionId,
                        gainTrimDb: nextTrim
                    }, 3000).catch(function () {}).then(function () { return {}; });
                }
                return Promise.resolve({});
            }
            if (rowId === 'restore-alsa') {
                return daemon.restoreAlsa().then(function () { return {}; });
            }
            return Promise.resolve({});
        },

        route: function (req, res, sub) {
            if ((sub === 'ui' || sub === '' || sub === '/') && req.method === 'GET') {
                res.writeHead(200, { 'content-type': 'text/html; charset=utf-8', 'cache-control': 'no-store' });
                res.end(ui.PAGE);
                return true;
            }
            if (sub === 'status' && req.method === 'GET') {
                if (running && typeof daemon.needsPlatformRetry === 'function' && daemon.needsPlatformRetry() &&
                    typeof daemon.maybeRetryPlatformCheck === 'function') {
                    daemon.maybeRetryPlatformCheck(10000).catch(function () {});
                }
                Promise.all([
                    daemon.refreshLiveTelemetry(),
                    daemon.readAlsaStatus()
                ]).then(function () {
                    json(res, 200, snapshot());
                }, function () {
                    json(res, 200, snapshot());
                });
                return true;
            }
            if (sub === 'toggle' && req.method === 'POST') {
                readJson(req, function (err, body) {
                    if (err || typeof body.enabled !== 'boolean') {
                        json(res, 400, { ok: false, error: err ? err.message : 'Send {"enabled": true|false}' });
                        return;
                    }
                    setEnabledLive(body.enabled).then(function (r) {
                        json(res, r.ok ? 200 : 500, r);
                    });
                });
                return true;
            }
            if (sub === 'config' && req.method === 'POST') {
                readJson(req, function (err, body) {
                    if (err) {
                        json(res, 400, { ok: false, error: err.message });
                        return;
                    }
                    var patch = {};
                    if (body.outputMode === 'auto-mch' || body.outputMode === 'stereo-downmix') patch.outputMode = body.outputMode;
                    if (typeof body.avOffsetMs === 'number' && isFinite(body.avOffsetMs)) patch.avOffsetMs = Math.max(-1000, Math.min(1000, Math.round(body.avOffsetMs)));
                    if (typeof body.gainTrimDb === 'number' && isFinite(body.gainTrimDb)) patch.gainTrimDb = Math.max(-10, Math.min(10, Math.round(body.gainTrimDb)));
                    if (typeof body.idleTimeoutSec === 'number' && isFinite(body.idleTimeoutSec)) patch.idleTimeoutSec = Math.max(10, Math.min(3600, Math.round(body.idleTimeoutSec)));
                    writeConfig(patch);
                    var st = daemon.getState();
                    var fwd = (st.daemonRunning && st.activeSession)
                        ? daemon.request('POST', '/internal/session/config', {
                            sessionId: st.activeSession.sessionId,
                            outputMode: patch.outputMode,
                            avOffsetMs: patch.avOffsetMs,
                            gainTrimDb: patch.gainTrimDb
                        }, 3000).catch(function () {})
                        : Promise.resolve();
                    fwd.then(function () {
                        json(res, 200, { ok: true, status: snapshot() });
                    });
                });
                return true;
            }
            if (sub === 'platform-check' && req.method === 'POST') {
                daemon.platformCheck().then(function (rep) {
                    json(res, 200, { ok: Boolean(rep && rep.supported), supported: Boolean(rep && rep.supported), report: rep, status: snapshot() });
                }, function (e) {
                    json(res, 500, { ok: false, error: e && e.message ? e.message : String(e) });
                });
                return true;
            }
            if (sub === 'restore-alsa' && req.method === 'POST') {
                daemon.restoreAlsa().then(function (al) {
                    json(res, 200, { ok: true, alsa: al, status: snapshot() });
                }, function (e) {
                    json(res, 500, { ok: false, error: e && e.message ? e.message : String(e) });
                });
                return true;
            }
            return false;
        }
    };
};
