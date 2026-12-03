'use strict';

var assert = require('assert');
var fs = require('fs');
var http = require('http');
var os = require('os');
var path = require('path');
var crypto = require('crypto');
var vm = require('vm');

var pluginHost = require(process.env.VETRO_PLUGIN_HOST || 'e:/VETRO/app/service/plugin-host.js');
var addressLib = require('./address.js');
var alsaLib = require('./alsa.js');
var daemonLib = require('./daemon.js');
var httpApiLib = require('./http-api.js');
var createPlugin = require('./index.js');
var pack = require('./pack.cjs');

function stripStringsAndComments(code) {
    var out = '';
    var i = 0;
    var n = code.length;
    while (i < n) {
        var ch = code.charAt(i);
        var next = code.charAt(i + 1);
        if (ch === '/' && next === '/') {
            i += 2;
            while (i < n && code.charAt(i) !== '\n') i++;
            out += '\n';
            continue;
        }
        if (ch === '/' && next === '*') {
            i += 2;
            while (i < n && !(code.charAt(i) === '*' && code.charAt(i + 1) === '/')) i++;
            i += 2;
            out += ' ';
            continue;
        }
        if (ch === '\'' || ch === '"') {
            var q = ch;
            i++;
            while (i < n) {
                if (code.charAt(i) === '\\') { i += 2; continue; }
                if (code.charAt(i) === q) { i++; break; }
                i++;
            }
            out += '""';
            continue;
        }
        out += ch;
        i++;
    }
    return out;
}

function checkStrictEs5File(filePath) {
    var src = fs.readFileSync(filePath, 'utf8');
    new vm.Script(src, { filename: filePath });
    assert.ok(src.indexOf('`') < 0, filePath + ' must not contain template literals');
    var stripped = stripStringsAndComments(src);
    var forbidden = [
        { re: /\bconst\b/, msg: 'const keyword' },
        { re: /\blet\b/, msg: 'let keyword' },
        { re: /=>/, msg: 'arrow function' },
        { re: /\bclass\b/, msg: 'class keyword' },
        { re: /\basync\b/, msg: 'async keyword' },
        { re: /\bawait\b/, msg: 'await keyword' },
        { re: /\.\.\./, msg: 'spread/rest operator' },
        { re: /\bvar\s*[\{\[]/, msg: 'destructuring assignment' },
        { re: /\.finally\s*\(/, msg: 'Promise.finally' },
        { re: /\bhttps?\.request\s*\(\s*[^,()]+\s*,\s*[^,()]+\s*,/, msg: '3-arg http.request' },
        { re: /\bObject\.(assign|values|entries)\b/, msg: 'ES6+ Object helper' },
        { re: /\.includes\s*\(/, msg: 'ES2016 .includes()' }
    ];
    for (var i = 0; i < forbidden.length; i++) {
        assert.ok(!forbidden[i].re.test(stripped), filePath + ' uses forbidden ES6+/non-Node4 syntax: ' + forbidden[i].msg);
    }
}

function httpJson(port, method, reqPath, bodyObj, headers) {
    return new Promise(function (resolve, reject) {
        var payload = bodyObj != null ? JSON.stringify(bodyObj) : '';
        var hdrs = headers || {};
        if (payload) {
            hdrs['Content-Type'] = 'application/json';
            hdrs['Content-Length'] = Buffer.byteLength(payload, 'utf8');
        }
        var req = http.request({
            hostname: '127.0.0.1',
            port: port,
            path: reqPath,
            method: method,
            headers: hdrs
        }, function (res) {
            var chunks = [];
            res.on('data', function (c) { chunks.push(c); });
            res.on('end', function () {
                var raw = chunks.length ? Buffer.concat(chunks).toString('utf8') : '';
                var json = null;
                try { json = raw ? JSON.parse(raw) : null; } catch (e) { json = null; }
                resolve({ status: res.statusCode, headers: res.headers, body: json, raw: raw });
            });
            res.on('error', reject);
        });
        req.on('error', reject);
        if (payload) req.write(payload);
        req.end();
    });
}

function run() {
    // 1. Strict ES5 across all Shard JS files
    var jsFiles = ['index.js', 'address.js', 'alsa.js', 'daemon.js', 'http-api.js', 'ui.js'];
    for (var i = 0; i < jsFiles.length; i++) {
        checkStrictEs5File(path.join(__dirname, jsFiles[i]));
    }
    console.log('PASS [unit] Strict ES5 syntax check:', jsFiles.join(', '));

    // 2. Pack & pluginHost.checkBundle
    var packRes = pack.buildBundle(__dirname);
    var bundle = JSON.parse(fs.readFileSync(packRes.outFile, 'utf8'));
    pluginHost.checkBundle(bundle);
    assert.ok(packRes.fileCount <= 20, 'file count within limit');
    assert.ok(packRes.filesBytes < 512 * 1024, 'bundle payload under 512 KB');
    console.log('PASS [unit] pack.cjs + checkBundle:', packRes.fileCount, 'files,', packRes.filesBytes, 'bytes');

    // 3. address.js tests
    var fakeIfaces = {
        lo: [{ address: '127.0.0.1', family: 'IPv4', internal: true }],
        eth0: [{ address: '192.168.50.10', family: 'IPv4', internal: false }]
    };
    assert.strictEqual(addressLib.isLocal('127.0.0.1', fakeIfaces), true);
    assert.strictEqual(addressLib.isLocal('::ffff:127.0.0.1', fakeIfaces), true);
    assert.strictEqual(addressLib.isLocal('::ffff:192.168.50.10', fakeIfaces), true);
    assert.strictEqual(addressLib.isLocal('192.168.50.99', fakeIfaces), false);
    assert.strictEqual(addressLib.chooseMode(null, 9), 'lan');
    assert.strictEqual(addressLib.chooseMode(null, 8), 'loopback');
    assert.strictEqual(addressLib.isAllowedHost('127.0.0.1:8103', 8103, fakeIfaces), true);
    assert.strictEqual(addressLib.isAllowedHost('192.168.50.10:8103', 8103, fakeIfaces), true);
    assert.strictEqual(addressLib.isAllowedHost('evil.example:8103', 8103, fakeIfaces), false);
    assert.strictEqual(addressLib.isAllowedHost('127.0.0.1:9999', 8103, fakeIfaces), false);
    console.log('PASS [unit] address.js local/LAN/Host checks');

    // 4. alsa.js tests
    assert.ok(alsaLib.restoreCommand().indexOf('numid=37 on') >= 0);
    assert.ok(alsaLib.restoreCommand().indexOf('numid=40 0') >= 0);
    assert.ok(alsaLib.restoreIfDec1Command().indexOf('values=11') >= 0, 'restoreIfDec1Command must guard on DEC1 (11)');
    var parsedAlsa = alsaLib.parseStatus('; type=ENUMERATED,access=rw------,values=1,items=13\n  : values=11\n===ALSA_SEP===\n; type=BOOLEAN,access=rw------,values=1\n  : values=off\n===ALSA_SEP===\n; type=ENUMERATED,access=rw------,values=1\n  : values=0\n');
    assert.deepStrictEqual(parsedAlsa, { sourceSelect: '11', mainOutMute: 'off', disconnect: '0' });
    console.log('PASS [unit] alsa.js command & parser');

    // 5. http-api.js LAN 403 + /health zero-daemon + routing tests
    var daemonCalls = [];
    var mockRemote = '127.0.0.1';
    var mockDaemon = {
        getState: function () {
            return {
                daemonRunning: false,
                platformReport: { ok: true, supported: true },
                activeSession: null,
                lastAlsa: { sourceSelect: '12', mainOutMute: 'on' },
                lastError: null
            };
        },
        request: function (method, p, body) {
            daemonCalls.push({ method: method, path: p, body: body });
            if (p === '/internal/session/open') {
                return Promise.resolve({ status: 200, body: { ok: true, sessionId: 's1', track: { codecName: 'truehd' } } });
            }
            if (p === '/internal/session/stop' && body && body.sessionId === 'stale-id') {
                return Promise.resolve({ status: 200, body: { ok: true, ignored: true, alsaRestored: false } });
            }
            return Promise.resolve({ status: 200, body: { ok: true, path: p } });
        },
        armWatchdog: function (s) { daemonCalls.push({ watchdog: 'arm', s: s }); },
        touchWatchdog: function (s) { daemonCalls.push({ watchdog: 'touch', s: s }); },
        clearSessionState: function () { daemonCalls.push({ watchdog: 'clear' }); },
        restoreAlsa: function () {
            daemonCalls.push({ restoreAlsa: true });
            return Promise.resolve({ sourceSelect: '12', mainOutMute: 'on' });
        }
    };

    var srv = httpApiLib.createHttpServer({
        host: '127.0.0.1',
        port: 0,
        mode: 'loopback',
        daemon: mockDaemon,
        allow: function () { return addressLib.isLocal(mockRemote, fakeIfaces); },
        allowHost: function (h) { return addressLib.isAllowedHost(h, 8103, fakeIfaces); }
    });

    // Bind dynamic port via listen? Wait: createHttpServer exposes stats() after listen; pass explicit free port
    var probeSrv = http.createServer();
    return new Promise(function (resolve) {
        probeSrv.listen(0, '127.0.0.1', function () {
            var freePort = probeSrv.address().port;
            probeSrv.close(function () { resolve(freePort); });
        });
    }).then(function (testPort) {
        srv = httpApiLib.createHttpServer({
            host: '127.0.0.1',
            port: testPort,
            mode: 'lan',
            daemon: mockDaemon,
            allow: function () { return addressLib.isLocal(mockRemote, fakeIfaces); },
            allowHost: function (h) { return addressLib.isAllowedHost(h, testPort, fakeIfaces); }
        });
        return srv.listen().then(function () { return testPort; });
    }).then(function (testPort) {
        // /health without starting daemon
        return httpJson(testPort, 'GET', '/health').then(function (r) {
            assert.strictEqual(r.status, 200);
            assert.strictEqual(r.body.daemonRunning, false);
            assert.strictEqual(daemonCalls.length, 0, '/health must NOT call daemon');

            // External LAN peer -> 403
            mockRemote = '192.168.50.250';
            return httpJson(testPort, 'GET', '/health');
        }).then(function (r) {
            assert.strictEqual(r.status, 403);
            mockRemote = '127.0.0.1';

            // Spoofed Host -> 403
            return httpJson(testPort, 'GET', '/health', null, { Host: 'evil.com:' + testPort });
        }).then(function (r) {
            assert.strictEqual(r.status, 403);

            // OPTIONS CORS -> 204
            return httpJson(testPort, 'OPTIONS', '/session/open');
        }).then(function (r) {
            assert.strictEqual(r.status, 204);

            // /session/open -> arms watchdog
            return httpJson(testPort, 'POST', '/session/open', { url: 'https://cdn.example/movie.mkv' });
        }).then(function (r) {
            assert.strictEqual(r.status, 200);
            assert.strictEqual(r.body.sessionId, 's1');
            assert.ok(daemonCalls.some(function (c) { return c.watchdog === 'arm'; }));

            // stale /session/stop -> ignored by daemon, must NOT clear active watchdog state
            return httpJson(testPort, 'POST', '/session/stop', { sessionId: 'stale-id' });
        }).then(function (r) {
            assert.strictEqual(r.status, 200);
            assert.strictEqual(r.body.ignored, true);
            assert.strictEqual(daemonCalls.some(function (c) { return c.watchdog === 'clear'; }), false, 'ignored stop must not clear active session state');

            // /session/stop -> clears watchdog
            return httpJson(testPort, 'POST', '/session/stop', { sessionId: 's1' });
        }).then(function (r) {
            assert.strictEqual(r.status, 200);
            assert.ok(daemonCalls.some(function (c) { return c.watchdog === 'clear'; }));

            // /restore-alsa
            return httpJson(testPort, 'POST', '/restore-alsa', {});
        }).then(function (r) {
            assert.strictEqual(r.status, 200);
            assert.strictEqual(r.body.alsaRestored, true);
            return srv.close();
        });
    }).then(function () {
        console.log('PASS [unit] http-api.js (403 LAN, Host guard, zero-daemon /health, session routes)');

        // 6. daemon.js binary preparation test in temp directory
        var tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), 'vab-test-'));
        var execCmds = [];
        var dm = daemonLib.createDaemonManager({
            ctx: {
                dir: tmpDir,
                execute: function (cmd) {
                    execCmds.push(cmd);
                    return Promise.resolve({
                        exit_code: 0,
                        stdout: JSON.stringify({ ok: true, supported: true, dec1MixerPresent: true }),
                        stderr: ''
                    });
                }
            },
            assetPath: path.join(__dirname, 'audio-bridge.dll.gz.b64')
        });
        return dm.platformCheck().then(function (rep) {
            assert.strictEqual(rep.supported, true);
            var unpackedDll = path.join(tmpDir, 'audio-bridge.dll');
            assert.ok(fs.existsSync(unpackedDll), 'audio-bridge.dll unpacked');
            var origDll = path.join(__dirname, 'helper', 'bin', 'Release', 'net6.0', 'audio-bridge.dll');
            var h1 = crypto.createHash('sha256').update(fs.readFileSync(unpackedDll)).digest('hex');
            var h2 = crypto.createHash('sha256').update(fs.readFileSync(origDll)).digest('hex');
            assert.strictEqual(h1, h2, 'unpacked DLL SHA-256 matches Release build');

            // 6b. daemon.js stopSession & requestIfRunning MUST NOT launch systemd/dotnet when daemon is down
            var closedPort = 59123;
            var idleExecs = [];
            var dmIdle = daemonLib.createDaemonManager({
                ipcPort: closedPort,
                ctx: {
                    dir: tmpDir,
                    execute: function (cmd) {
                        idleExecs.push(cmd);
                        return Promise.resolve({ exit_code: 0, stdout: '', stderr: '' });
                    }
                },
                assetPath: path.join(__dirname, 'audio-bridge.dll.gz.b64')
            });
            return dmIdle.requestIfRunning('POST', '/internal/session/sync', { sessionId: 'gone' }, 500).then(function (rSync) {
                assert.strictEqual(rSync.status, 404, 'requestIfRunning returns 404 without launching daemon');
                assert.strictEqual(idleExecs.length, 0, 'requestIfRunning must not exec systemd-run');
                return dmIdle.stopSession({ sessionId: 'gone' }, 500);
            }).then(function (rStop) {
                assert.strictEqual(rStop.status, 200);
                assert.strictEqual(rStop.body.daemonWasStopped, true);
                assert.strictEqual(idleExecs.length, 1, 'stopSession restores ALSA conditionally when daemon is down');
                assert.ok(idleExecs[0].indexOf('systemd-run') < 0, 'stopSession must NEVER launch systemd-run');
                assert.ok(idleExecs[0].indexOf('values=11') >= 0, 'stopSession must guard ALSA restore on DEC1');
            }).then(function () {

            // 7. index.js lifecycle + Control Center card limits
            var savedCfg = { port: 0, enabled: true };
            var plugin = createPlugin({
                dir: tmpDir,
                config: {
                    get: function () { return savedCfg; },
                    set: function (v) { savedCfg = v; }
                },
                execute: function (cmd) {
                    execCmds.push(cmd);
                    return Promise.resolve({
                        exit_code: 0,
                        stdout: JSON.stringify({ ok: true, supported: true }),
                        stderr: ''
                    });
                }
            });
            return plugin.start().then(function () {
                assert.strictEqual(plugin.status().config.gainTrimDb, 0, 'default gainTrimDb is 0 dB (Standard)');
                var card = plugin.card();
                assert.ok(card && Array.isArray(card.rows) && card.rows.length === 4);
                assert.strictEqual(card.rows[2].value, '0 dB (Standard)');
                for (var r = 0; r < card.rows.length; r++) {
                    assert.ok(card.rows[r].label.length <= 40);
                    assert.ok(String(card.rows[r].value).length <= 24);
                }
                assert.ok(String(card.note).length <= 80);
                return plugin.cardSelect('output-mode');
            }).then(function () {
                assert.strictEqual(savedCfg.outputMode, 'stereo-downmix');
                return plugin.cardSelect('pcm-gain');
            }).then(function () {
                assert.strictEqual(savedCfg.gainTrimDb, 3);
                return plugin.cardSelect('pcm-gain');
            }).then(function () {
                assert.strictEqual(savedCfg.gainTrimDb, 6);
                return plugin.cardSelect('pcm-gain');
            }).then(function () {
                assert.strictEqual(savedCfg.gainTrimDb, -10);
                return plugin.cardSelect('pcm-gain');
            }).then(function () {
                assert.strictEqual(savedCfg.gainTrimDb, -6);
                return plugin.cardSelect('pcm-gain');
            }).then(function () {
                assert.strictEqual(savedCfg.gainTrimDb, -3);
                return plugin.cardSelect('pcm-gain');
            }).then(function () {
                assert.strictEqual(savedCfg.gainTrimDb, 0);
                return plugin.stop();
            }).then(function () {
                // 8. Transient boot error ("no root agent connected") retries & recovers automatically,
                //    while definitive unsupported error stays false without retry loops
                var probeSrv2 = http.createServer();
                return new Promise(function (resolve) {
                    probeSrv2.listen(0, '127.0.0.1', function () {
                        var p2 = probeSrv2.address().port;
                        probeSrv2.close(function () { resolve(p2); });
                    });
                });
            }).then(function (freePort2) {
                var bootAttempts = 0;
                var bootPlugin = createPlugin({
                    dir: path.join(tmpDir, 'boot-retry'),
                    platformRetryDelays: [25, 25],
                    config: {
                        get: function () { return { port: freePort2, enabled: true }; },
                        set: function () {}
                    },
                    execute: function () {
                        bootAttempts++;
                        if (bootAttempts === 1) {
                            return Promise.reject(new Error('no root agent connected'));
                        }
                        return Promise.resolve({
                            exit_code: 0,
                            stdout: JSON.stringify({ ok: true, supported: true, dec1MixerPresent: true }),
                            stderr: ''
                        });
                    }
                });
                return bootPlugin.start().then(function () {
                    assert.strictEqual(bootPlugin.status().platformReport.supported, false);
                    return httpJson(freePort2, 'GET', '/health');
                }).then(function (hr1) {
                    assert.strictEqual(hr1.status, 200);
                    assert.strictEqual(hr1.body.platformSupported, null, 'transient boot error must not report false');
                    return new Promise(function (resolve) { setTimeout(resolve, 90); });
                }).then(function () {
                    assert.ok(bootAttempts >= 2, 'must auto-retry after transient root-agent error');
                    assert.strictEqual(bootPlugin.status().platformReport.supported, true);
                    assert.strictEqual(bootPlugin.status().lastError, null);
                    return httpJson(freePort2, 'GET', '/health');
                }).then(function (hr2) {
                    assert.strictEqual(hr2.status, 200);
                    assert.strictEqual(hr2.body.platformSupported, true);
                    return bootPlugin.stop();
                });
            }).then(function () {
                var probeSrv3 = http.createServer();
                return new Promise(function (resolve) {
                    probeSrv3.listen(0, '127.0.0.1', function () {
                        var p3 = probeSrv3.address().port;
                        probeSrv3.close(function () { resolve(p3); });
                    });
                });
            }).then(function (freePort3) {
                var unsupportedAttempts = 0;
                var unsupPlugin = createPlugin({
                    dir: path.join(tmpDir, 'def-unsupported'),
                    platformRetryDelays: [25, 25],
                    config: {
                        get: function () { return { port: freePort3, enabled: true }; },
                        set: function () {}
                    },
                    execute: function () {
                        unsupportedAttempts++;
                        return Promise.resolve({
                            exit_code: 2,
                            stdout: JSON.stringify({ ok: false, supported: false, dec1MixerPresent: false, error: 'DEC1 missing' }),
                            stderr: ''
                        });
                    }
                });
                return unsupPlugin.start().then(function () {
                    return httpJson(freePort3, 'GET', '/health');
                }).then(function (hr) {
                    assert.strictEqual(hr.status, 200);
                    assert.strictEqual(hr.body.platformSupported, false, 'definitive unsupported TV must report false');
                    return new Promise(function (resolve) { setTimeout(resolve, 80); });
                }).then(function () {
                    assert.strictEqual(unsupportedAttempts, 1, 'definitive unsupported report must not retry');
                    return unsupPlugin.stop();
                });
            }).then(function () {
                fs.rmSync(tmpDir, { recursive: true, force: true });
                console.log('PASS [unit] daemon.js unpack, non-launching stop/sync & index.js lifecycle');
                console.log('ALL UNIT TESTS PASSED');
            });
            });
        });
    });
}

run().catch(function (err) {
    console.error('TEST FAILED:', err);
    process.exit(1);
});
