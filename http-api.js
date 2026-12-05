'use strict';

var http = require('http');
var os = require('os');
var address = require('./address.js');
var debugExport = require('./debug-export.js');

var DEFAULT_PORT = 8103;
var MAX_BODY = 128 * 1024;

function corsHeaders(extra) {
    var h = {
        'Access-Control-Allow-Origin': '*',
        'Access-Control-Allow-Methods': 'GET, POST, OPTIONS',
        'Access-Control-Allow-Headers': 'Content-Type',
        'Cache-Control': 'no-store'
    };
    if (extra) {
        var keys = Object.keys(extra);
        for (var i = 0; i < keys.length; i++) h[keys[i]] = extra[keys[i]];
    }
    return h;
}

function sendJson(res, status, obj) {
    if (res.headersSent) return;
    var body = JSON.stringify(obj);
    res.writeHead(status, corsHeaders({
        'Content-Type': 'application/json; charset=utf-8',
        'Content-Length': Buffer.byteLength(body, 'utf8'),
        'Connection': 'close'
    }));
    res.end(body);
}

function readJsonBody(req, cb) {
    var chunks = [];
    var total = 0;
    var done = false;
    function finish(err, val) {
        if (done) return;
        done = true;
        cb(err, val);
    }
    req.on('data', function (chunk) {
        total += chunk.length;
        if (total > MAX_BODY) {
            try { req.destroy(); } catch (e) {}
            finish(new Error('Request body too large'));
            return;
        }
        chunks.push(chunk);
    });
    req.on('end', function () {
        var raw = chunks.length ? Buffer.concat(chunks).toString('utf8') : '{}';
        if (!raw || !raw.replace(/\s+/g, '')) {
            finish(null, {});
            return;
        }
        try {
            var obj = JSON.parse(raw);
            if (!obj || typeof obj !== 'object' || Array.isArray(obj)) {
                finish(new Error('Expected JSON object'));
                return;
            }
            finish(null, obj);
        } catch (e) {
            finish(new Error('Invalid JSON'));
        }
    });
    req.on('error', function (err) {
        finish(err || new Error('Read error'));
    });
}

function createHttpServer(opts) {
    opts = opts || {};
    var host = opts.host || '127.0.0.1';
    var port = typeof opts.port === 'number' ? opts.port : DEFAULT_PORT;
    var version = opts.version || '0.2.0-beta.2';
    var mode = opts.mode || 'loopback';
    var displayHost = opts.displayHost || function () { return host; };
    var getConfig = opts.getConfig || function () { return {}; };
    var daemon = opts.daemon;
    var log = opts.log || function () {};
    var onDebugEvent = typeof opts.onDebugEvent === 'function' ? opts.onDebugEvent : function () {};
    var isDebugMode = typeof opts.isDebugMode === 'function' ? opts.isDebugMode : function () { return false; };
    var allowFn = opts.allow || function (remote) {
        return address.isLocal(remote, os.networkInterfaces());
    };
    var allowHostFn = opts.allowHost || function (hostHeader) {
        return address.isAllowedHost(hostHeader, port, os.networkInterfaces());
    };

    var server = null;
    var listening = false;
    var sockets = [];
    var errors = 0;
    var rejected403 = 0;
    var lastSyncLogAt = 0;
    var lastSyncUnderruns = -1;

    function safeHeaderKeys(hdrs) {
        if (!hdrs || typeof hdrs !== 'object' || Array.isArray(hdrs)) return [];
        return Object.keys(hdrs);
    }

    function emitApiTrace(routePath, method, status, startMs, reqBody, resBody) {
        try {
            var durMs = Math.max(0, Date.now() - startMs);
            if (routePath === '/session/sync') {
                var ur = resBody && typeof resBody.underruns === 'number' ? resBody.underruns : -1;
                var abnormal = status !== 200 || (resBody && (resBody.resynced || resBody.holding)) ||
                    (ur > 0 && ur !== lastSyncUnderruns);
                if (ur >= 0) lastSyncUnderruns = ur;
                var now = Date.now();
                if (!isDebugMode() && !abnormal && (now - lastSyncLogAt) < 10000) {
                    return;
                }
                lastSyncLogAt = now;
            }
            var data = {
                route: routePath,
                method: method,
                status: status,
                ms: durMs
            };
            if (reqBody && typeof reqBody === 'object') {
                if (reqBody.url) data.url = debugExport.redactUrl(reqBody.url);
                if (reqBody.headers) data.hdrKeys = safeHeaderKeys(reqBody.headers);
                if (reqBody.streamIndex !== undefined) data.streamIdx = reqBody.streamIndex;
                if (reqBody.audioOrdinal !== undefined) data.audioOrd = reqBody.audioOrdinal;
                if (reqBody.sessionId) data.sid = reqBody.sessionId;
                if (reqBody.outputMode) data.outMode = reqBody.outputMode;
                if (reqBody.paused !== undefined) data.paused = reqBody.paused;
                if (reqBody.targetMs !== undefined) data.targetMs = reqBody.targetMs;
            }
            if (resBody && typeof resBody === 'object') {
                if (resBody.ok !== undefined) data.ok = resBody.ok;
                if (resBody.error) data.err = debugExport.redactText(String(resBody.error)).slice(0, 140);
                if (resBody.sessionId && !data.sid) data.sid = resBody.sessionId;
                if (resBody.driftMs !== undefined) data.drift = resBody.driftMs;
                if (resBody.bufferedMs !== undefined) data.buf = resBody.bufferedMs;
                if (resBody.underruns !== undefined) data.ur = resBody.underruns;
                if (resBody.earcActive !== undefined) data.earc = resBody.earcActive;
                if (resBody.bitExactActive !== undefined) data.be = resBody.bitExactActive;
                if (resBody.ignored !== undefined) data.ignored = resBody.ignored;
            }
            onDebugEvent('api', routePath, data);
        } catch (e) {}
    }

    function handle(req, res) {
        var reqStartMs = Date.now();
        var remote = req.socket && req.socket.remoteAddress;
        if (!allowFn(remote)) {
            rejected403++;
            onDebugEvent('http403', 'remote_rejected', {
                reason: 'local tv only',
                rejected403: rejected403
            });
            sendJson(res, 403, { ok: false, error: 'local tv only' });
            return;
        }
        if (req.headers && req.headers.host && !allowHostFn(req.headers.host)) {
            rejected403++;
            onDebugEvent('http403', 'host_rejected', {
                reason: 'invalid host header',
                hostHeaderPresent: true,
                rejected403: rejected403
            });
            sendJson(res, 403, { ok: false, error: 'invalid host header' });
            return;
        }
        if (req.method === 'OPTIONS') {
            res.writeHead(204, corsHeaders({ 'Connection': 'close' }));
            res.end();
            return;
        }

        var rawUrl = String(req.url || '/');
        var q = rawUrl.indexOf('?');
        var routePath = q >= 0 ? rawUrl.slice(0, q) : rawUrl;

        // GET /health MUST NOT launch .NET daemon (0 MB RAM idle guarantee)
        if (routePath === '/health' && req.method === 'GET') {
            var st = daemon.getState();
            var pr = st.platformReport;
            var transientPending = typeof daemon.needsPlatformRetry === 'function' && daemon.needsPlatformRetry();
            if (transientPending && typeof daemon.maybeRetryPlatformCheck === 'function') {
                daemon.maybeRetryPlatformCheck(10000).catch(function () {});
            }
            var healthBody = {
                ok: true,
                enabled: true,
                listening: listening,
                version: version,
                mode: mode,
                bindHost: host,
                host: displayHost(),
                port: port,
                daemonRunning: st.daemonRunning,
                platformSupported: pr ? (transientPending ? null : Boolean(pr.supported)) : null,
                capabilities: pr || null,
                activeSession: st.activeSession,
                config: getConfig()
            };
            emitApiTrace(routePath, req.method, 200, reqStartMs, null, {
                ok: true,
                daemonRunning: st.daemonRunning,
                platformSupported: healthBody.platformSupported
            });
            sendJson(res, 200, healthBody);
            return;
        }

        if (req.method !== 'POST') {
            sendJson(res, 404, { ok: false, error: 'Not found' });
            return;
        }

        readJsonBody(req, function (err, body) {
            if (err) {
                emitApiTrace(routePath, req.method, 400, reqStartMs, null, { ok: false, error: err.message });
                sendJson(res, 400, { ok: false, error: err.message });
                return;
            }
            function reply(status, respObj) {
                emitApiTrace(routePath, req.method, status, reqStartMs, body, respObj);
                sendJson(res, status, respObj);
            }

            if (routePath === '/restore-alsa') {
                daemon.restoreAlsa().then(function (alsaStatus) {
                    reply(200, { ok: true, alsaRestored: true, alsa: alsaStatus });
                }, function (e) {
                    errors++;
                    reply(500, { ok: false, error: e && e.message ? e.message : String(e) });
                });
                return;
            }

            if (routePath === '/probe') {
                daemon.request('POST', '/internal/probe', body, 18000).then(function (r) {
                    reply(r.status, r.body);
                }, function (e) {
                    errors++;
                    reply(502, { ok: false, error: e && e.message ? e.message : String(e) });
                });
                return;
            }

            if (routePath === '/session/open') {
                var cfg = getConfig();
                var openPayload = {
                    url: body.url,
                    headers: body.headers,
                    streamIndex: body.streamIndex,
                    audioOrdinal: body.audioOrdinal,
                    startPositionMs: body.startPositionMs,
                    paused: body.paused,
                    gainDb: body.gainDb,
                    gainTrimDb: typeof body.gainTrimDb === 'number' ? body.gainTrimDb : (typeof cfg.gainTrimDb === 'number' ? cfg.gainTrimDb : 0),
                    dialogBoostDb: typeof body.dialogBoostDb === 'number' ? body.dialogBoostDb : (typeof cfg.dialogBoostDb === 'number' ? cfg.dialogBoostDb : 0),
                    nightMode: body.nightMode || cfg.nightMode || 'off',
                    earcDspMode: body.earcDspMode || cfg.earcDspMode || 'bit-exact',
                    tvDspGuard: body.tvDspGuard || cfg.tvDspGuard || 'full',
                    outputMode: body.outputMode || cfg.outputMode || 'auto-mch',
                    avOffsetMs: typeof body.avOffsetMs === 'number' ? body.avOffsetMs : (cfg.avOffsetMs || 0)
                };
                daemon.request('POST', '/internal/session/open', openPayload, 20000).then(function (r) {
                    if (r.status === 200 && r.body && r.body.ok) {
                        daemon.armWatchdog(r.body);
                    } else {
                        log('session/open HTTP ' + r.status + ': ' + (r.body && r.body.error ? r.body.error : 'failed'));
                    }
                    reply(r.status, r.body);
                }, function (e) {
                    errors++;
                    log('session/open failed: ' + (e && e.message ? e.message : e));
                    daemon.restoreAlsa().catch(function () {});
                    reply(502, { ok: false, error: e && e.message ? e.message : String(e) });
                });
                return;
            }

            if (routePath === '/session/play') {
                if (typeof daemon.touchWatchdog === 'function') daemon.touchWatchdog();
                var playReq = typeof daemon.requestIfRunning === 'function'
                    ? daemon.requestIfRunning('POST', '/internal/session/play', body, 8000)
                    : daemon.request('POST', '/internal/session/play', body, 8000);
                playReq.then(function (r) {
                    if (r.status === 200 && r.body && r.body.ok) daemon.armWatchdog(r.body);
                    reply(r.status, r.body);
                }, function (e) {
                    errors++;
                    reply(502, { ok: false, error: e && e.message ? e.message : String(e) });
                });
                return;
            }

            if (routePath === '/session/pause') {
                if (typeof daemon.touchWatchdog === 'function') daemon.touchWatchdog();
                var pauseReq = typeof daemon.requestIfRunning === 'function'
                    ? daemon.requestIfRunning('POST', '/internal/session/pause', body, 8000)
                    : daemon.request('POST', '/internal/session/pause', body, 8000);
                pauseReq.then(function (r) {
                    if (r.status === 200 && r.body && r.body.ok) daemon.touchWatchdog(r.body);
                    reply(r.status, r.body);
                }, function (e) {
                    errors++;
                    reply(502, { ok: false, error: e && e.message ? e.message : String(e) });
                });
                return;
            }

            if (routePath === '/session/seek-start') {
                if (typeof daemon.touchWatchdog === 'function') daemon.touchWatchdog();
                var seekStartReq = typeof daemon.requestIfRunning === 'function'
                    ? daemon.requestIfRunning('POST', '/internal/session/seek-start', body, 12000)
                    : daemon.request('POST', '/internal/session/seek-start', body, 12000);
                seekStartReq.then(function (r) {
                    if (r.status === 200 && r.body && r.body.ok) daemon.touchWatchdog(r.body);
                    reply(r.status, r.body);
                }, function (e) {
                    errors++;
                    reply(502, { ok: false, error: e && e.message ? e.message : String(e) });
                });
                return;
            }

            if (routePath === '/session/seek') {
                if (typeof daemon.touchWatchdog === 'function') daemon.touchWatchdog();
                var seekReq = typeof daemon.requestIfRunning === 'function'
                    ? daemon.requestIfRunning('POST', '/internal/session/seek', body, 12000)
                    : daemon.request('POST', '/internal/session/seek', body, 12000);
                seekReq.then(function (r) {
                    if (r.status === 200 && r.body && r.body.ok) daemon.touchWatchdog(r.body);
                    reply(r.status, r.body);
                }, function (e) {
                    errors++;
                    reply(502, { ok: false, error: e && e.message ? e.message : String(e) });
                });
                return;
            }

            if (routePath === '/session/switch-track') {
                if (typeof daemon.touchWatchdog === 'function') daemon.touchWatchdog();
                var switchReq = typeof daemon.requestIfRunning === 'function'
                    ? daemon.requestIfRunning('POST', '/internal/session/switch-track', body, 12000)
                    : daemon.request('POST', '/internal/session/switch-track', body, 12000);
                switchReq.then(function (r) {
                    if (r.status === 200 && r.body && r.body.ok) daemon.touchWatchdog(r.body);
                    reply(r.status, r.body);
                }, function (e) {
                    errors++;
                    reply(502, { ok: false, error: e && e.message ? e.message : String(e) });
                });
                return;
            }

            if (routePath === '/session/sync') {
                if (typeof daemon.touchWatchdog === 'function') daemon.touchWatchdog();
                var syncReq = typeof daemon.requestIfRunning === 'function'
                    ? daemon.requestIfRunning('POST', '/internal/session/sync', body, 5000)
                    : daemon.request('POST', '/internal/session/sync', body, 5000);
                syncReq.then(function (r) {
                    if (r.status === 200 && r.body && r.body.ok) daemon.touchWatchdog(r.body);
                    reply(r.status, r.body);
                }, function (e) {
                    errors++;
                    reply(502, { ok: false, error: e && e.message ? e.message : String(e) });
                });
                return;
            }

            if (routePath === '/session/stop') {
                if (typeof daemon.stopSession === 'function') {
                    daemon.stopSession(body, 8000).then(function (r) {
                        reply(r.status, r.body);
                    }, function (e) {
                        errors++;
                        reply(502, { ok: false, error: e && e.message ? e.message : String(e) });
                    });
                    return;
                }
                daemon.request('POST', '/internal/session/stop', body, 8000).then(function (r) {
                    if (!r.body || !r.body.ignored) {
                        daemon.clearSessionState();
                    }
                    reply(r.status, r.body);
                }, function (e) {
                    errors++;
                    daemon.clearSessionState();
                    daemon.restoreAlsa().catch(function () {});
                    reply(502, { ok: false, error: e && e.message ? e.message : String(e) });
                });
                return;
            }

            reply(404, { ok: false, error: 'Not found' });
        });
    }

    function listen() {
        if (server && listening) return Promise.resolve();
        return new Promise(function (resolve, reject) {
            var s = http.createServer(handle);
            s.on('connection', function (sock) {
                sockets.push(sock);
                sock.on('close', function () {
                    var idx = sockets.indexOf(sock);
                    if (idx >= 0) sockets.splice(idx, 1);
                });
            });
            s.on('error', function (err) {
                if (!listening) reject(err);
                else log('http error: ' + (err && err.message ? err.message : err));
            });
            s.listen(port, host, function () {
                server = s;
                listening = true;
                resolve();
            });
        });
    }

    function close() {
        listening = false;
        if (!server) return Promise.resolve();
        var s = server;
        server = null;
        for (var i = 0; i < sockets.length; i++) {
            try { sockets[i].destroy(); } catch (e) {}
        }
        sockets = [];
        return new Promise(function (resolve) {
            s.close(function () { resolve(); });
        });
    }

    return {
        listen: listen,
        close: close,
        stats: function () {
            return {
                listening: listening,
                host: displayHost(),
                bindHost: host,
                port: port,
                errors: errors,
                rejected403: rejected403,
                liveSockets: sockets.length
            };
        }
    };
}

module.exports = {
    createHttpServer: createHttpServer,
    DEFAULT_PORT: DEFAULT_PORT
};
