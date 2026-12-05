'use strict';

var assert = require('assert');
var childProcess = require('child_process');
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
var debugExport = require('./debug-export.js');
var httpApiLib = require('./http-api.js');
var createPlugin = require('./index.js');
var tvSoundLib = require('./tv-sound.js');
var uiLib = require('./ui.js');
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
    // 1. Strict ES5 across all Shard JS files + ui.js inline script syntax & controls check
    var jsFiles = ['index.js', 'address.js', 'alsa.js', 'daemon.js', 'debug-export.js', 'http-api.js', 'tv-sound.js', 'ui.js'];
    for (var i = 0; i < jsFiles.length; i++) {
        checkStrictEs5File(path.join(__dirname, jsFiles[i]));
    }
    var scriptMatch = uiLib.PAGE.match(/<script>([\s\S]*?)<\/script>/);
    assert.ok(scriptMatch && scriptMatch[1], 'ui.js must include inline script');
    new vm.Script(scriptMatch[1], { filename: 'ui.js:inline-script' });
    assert.ok(uiLib.PAGE.indexOf('id="p_standard"') >= 0 && uiLib.PAGE.indexOf('id="p_cinema"') >= 0 &&
        uiLib.PAGE.indexOf('id="p_night"') >= 0 && uiLib.PAGE.indexOf('id="p_bitexact"') >= 0 &&
        uiLib.PAGE.indexOf('id="p_dialog_extra"') >= 0 && uiLib.PAGE.indexOf('id="p_dialog"') < 0 &&
        uiLib.PAGE.indexOf('id="p_boost"') < 0 && uiLib.PAGE.indexOf('id="tvDspGuard"') >= 0 &&
        uiLib.PAGE.indexOf('id="smartCardMode"') >= 0,
        'ui.js must include 4 dynamic presets, Extra Dialog +3 dB toggle, tvDspGuard & smartCardMode');
    assert.ok(uiLib.PAGE.indexOf('id="debugMode"') >= 0 && uiLib.PAGE.indexOf('id="dbgExport"') >= 0 &&
        uiLib.PAGE.indexOf('id="dbgSnap"') >= 0 && uiLib.PAGE.indexOf('id="dbgOut"') >= 0 &&
        uiLib.PAGE.indexOf('id="dbgCopyUrl"') >= 0,
        'ui.js must include Full Debug & Log Export controls');
    assert.ok(uiLib.PAGE.indexOf('-10 dB (0 dB gain)') >= 0,
        'ui.js must not claim Bit-Exact for -10 dB when Dialog Boost / Night Mode are active');

    // 1b. Execute ui.js inline script in a lightweight mock DOM to verify real clicks, sync, dirty guards & error recovery
    var uiElements = {};
    var uiIds = [
        'enabled', 'smartCardMode', 'smartCardNote',
        'p_standard', 'p_cinema', 'p_night', 'p_bitexact', 'p_dialog_extra',
        'outputMode', 'gainTrimDb', 'gainTrimVal', 'dialogBoostDb', 'nightMode', 'earcDspMode', 'tvDspGuard',
        'avOffsetMs', 'idleTimeoutSec', 'saveCfg', 'refresh', 'platCheck', 'restoreAlsa', 'msg',
        's_en', 's_ep', 's_pl', 's_dm', 's_tr', 's_of', 's_dsp', 's_sy', 's_al', 's_er', 'logs',
        'debugMode', 'debugBadge', 'dbgSetup', 'dbgSymptom', 'dbgSnap', 'dbgExport', 'dbgCopy',
        'dbgSelect', 'dbgCopyUrl', 'dbgClear', 'dbgAnomalies', 'dbgMeta', 'dbgUrl', 'dbgOut'
    ];
    for (var uiIdx = 0; uiIdx < uiIds.length; uiIdx++) {
        (function (id) {
            var attrs = {};
            uiElements[id] = {
                id: id,
                value: '',
                checked: false,
                className: '',
                textContent: '',
                style: {},
                setAttribute: function (k, v) { attrs[k] = String(v); },
                getAttribute: function (k) { return attrs[k]; }
            };
        })(uiIds[uiIdx]);
    }
    var uiServerCfg = {
        enabled: true,
        outputMode: 'auto-mch',
        avOffsetMs: 0,
        gainTrimDb: 0,
        dialogBoostDb: 0,
        nightMode: 'off',
        earcDspMode: 'bit-exact',
        tvDspGuard: 'full',
        smartCardMode: true,
        idleTimeoutSec: 60,
        port: 8103
    };
    var uiFetchLog = [];
    var uiFailNextConfig = false;
    var uiMockSession = null;
    function uiMakeStatus() {
        return {
            ok: true,
            enabled: uiServerCfg.enabled,
            listening: true,
            host: '127.0.0.1',
            port: 8103,
            mode: 'loopback',
            supportsCardVisibility: true,
            platformReport: { supported: true },
            daemonRunning: Boolean(uiMockSession),
            activeSession: uiMockSession,
            lastAlsa: { sourceSelect: '12', mainOutMute: 'on', earcEnabled: 'off', arcEnabled: 'off', spdifFormat: 'PCM', passThrough: 'off' },
            lastError: null,
            logs: [],
            config: JSON.parse(JSON.stringify(uiServerCfg))
        };
    }
    var uiSandbox = {
        document: {
            getElementById: function (id) {
                assert.ok(uiElements[id], 'ui.js referenced unknown element #' + id);
                return uiElements[id];
            },
            execCommand: function () { return true; }
        },
        location: { href: 'http://127.0.0.1:8099/plugins/audio-bridge/s/0123456789abcdef0123456789abcdef/api/ui' },
        setInterval: function () { return 1; },
        fetch: function (url, opts) {
            uiFetchLog.push({ url: url, opts: opts });
            if (url === 'status') {
                return Promise.resolve({ json: function () { return Promise.resolve(uiMakeStatus()); } });
            }
            if (url === 'config') {
                var body = JSON.parse((opts && opts.body) || '{}');
                if (uiFailNextConfig === 'network') {
                    uiFailNextConfig = false;
                    return Promise.reject(new Error('network down'));
                }
                if (uiFailNextConfig === '502') {
                    uiFailNextConfig = false;
                    return Promise.resolve({ json: function () { return Promise.resolve({ ok: false, error: 'Daemon busy', status: uiMakeStatus() }); } });
                }
                var ks = Object.keys(body);
                for (var ki = 0; ki < ks.length; ki++) uiServerCfg[ks[ki]] = body[ks[ki]];
                return Promise.resolve({ json: function () { return Promise.resolve({ ok: true, status: uiMakeStatus() }); } });
            }
            if (url === 'debug/mode') {
                var dbgBody = JSON.parse((opts && opts.body) || '{}');
                uiServerCfg.debugMode = Boolean(dbgBody.enabled);
                uiServerCfg.debugRemainingSec = uiServerCfg.debugMode ? 14400 : 0;
                return Promise.resolve({ json: function () { return Promise.resolve({ ok: true, debugMode: uiServerCfg.debugMode, status: uiMakeStatus() }); } });
            }
            if (url === 'debug/export') {
                return Promise.resolve({
                    json: function () {
                        return Promise.resolve({
                            ok: true,
                            filename: 'audio-bridge-debug-test.txt',
                            bytes: 2048,
                            sha256: 'deadbeef',
                            anomalies: [{ severity: 'WARN', code: 'TEST', message: 'sample' }],
                            reportText: '# Mock Report\n=== END OF AUDIO BRIDGE DEBUG REPORT ===',
                            status: uiMakeStatus()
                        });
                    }
                });
            }
            return Promise.resolve({ json: function () { return Promise.resolve({ ok: true, status: uiMakeStatus() }); } });
        }
    };
    vm.runInNewContext(scriptMatch[1], uiSandbox, { filename: 'ui.js:dom-test' });
    console.log('PASS [unit] Strict ES5 syntax check + ui.js script check:', jsFiles.join(', '));

    // 2. Pack & pluginHost.checkBundle
    var packRes = pack.buildBundle(__dirname);
    var bundle = JSON.parse(fs.readFileSync(packRes.outFile, 'utf8'));
    pluginHost.checkBundle(bundle);
    assert.strictEqual(bundle.manifest.version, '0.2.0-beta.2', 'bundle manifest version must be 0.2.0-beta.2');
    assert.strictEqual(bundle.manifest.controlCenter && bundle.manifest.controlCenter.label, 'Sound mode', 'controlCenter label must be Sound mode');
    assert.ok(typeof bundle.files['tv-sound.js'] === 'string' && bundle.files['tv-sound.js'].length > 100, 'bundle must include tv-sound.js');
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

    // 4. alsa.js tests (including quote-free BusyBox POSIX TV DSP restore snippet)
    var tvSnip = alsaLib.restoreTvDspSnippet();
    assert.ok(tvSnip.indexOf("'") < 0 && tvSnip.indexOf('"') < 0, 'restoreTvDspSnippet must be quote-free for systemd ExecStopPost safety');
    assert.ok(tvSnip.indexOf('?(*') < 0, 'restoreTvDspSnippet must not contain unquoted ( in case patterns');
    assert.ok(tvSnip.indexOf('busctl --timeout=1') >= 0, 'restoreTvDspSnippet must bound busctl with --timeout=1');
    assert.ok(tvSnip.indexOf('SetSoundMode') >= 0 && tvSnip.indexOf('SetAutoVolume') >= 0 && tvSnip.indexOf('SetAiAudioSceneBased ii 1 0') >= 0);
    assert.strictEqual(tvSnip.indexOf('SetAiAudioSceneBased ii 1 1'), -1, 'restoreTvDspSnippet must NEVER persist save_type=1 to .avoc.db');
    assert.strictEqual(tvSnip.indexOf('db/aitech/enable'), -1, 'restoreTvDspSnippet must NOT guess from db/aitech/enable');
    assert.ok(tvSnip.indexOf('SpeakerSelection') >= 0, 'restoreTvDspSnippet must gate on SpeakerSelection');
    assert.ok(tvSnip.indexOf('[ ${4:-x} = 0 ]') >= 0, 'restoreTvDspSnippet must verify AVOC return code $4 == 0');
    assert.ok(/;\s*true$/.test(tvSnip), 'restoreTvDspSnippet must always exit 0');
    // Execute restoreTvDspSnippet under real POSIX sh with mock vconftool/busctl/amixer when sh is available
    var shBin = process.platform === 'win32'
        ? (fs.existsSync('C:\\Program Files\\Git\\bin\\sh.exe') ? 'C:\\Program Files\\Git\\bin\\sh.exe' : null)
        : '/bin/sh';
    if (shBin) {
        var shDir = fs.mkdtempSync(path.join(os.tmpdir(), 'vab-sh-'));
        try {
            var shLog = path.join(shDir, 'busctl.log');
            var shBinDir = path.join(shDir, 'bin');
            fs.mkdirSync(shBinDir);
            fs.writeFileSync(path.join(shBinDir, 'vconftool'),
                '#!/bin/sh\n' +
                'case "$2" in\n' +
                '  *SpeakerSelection) echo "file/private/sound/feature/SpeakerSelection, value = ${MOCK_SPK:-0} (Int)" ;;\n' +
                '  *aitech/enable) echo "db/aitech/enable, value = ${MOCK_AITECH:-True} (Boolean)" ;;\n' +
                'esac\n', { mode: 493 });
            fs.writeFileSync(path.join(shBinDir, 'busctl'),
                '#!/bin/sh\n' +
                'echo "$*" >> "$MOCK_LOG"\n' +
                'case "$*" in\n' +
                '  *"GetSoundMode u 1"*) echo "${MOCK_SM1:-ui 5 0}" ;;\n' +
                '  *"GetSoundMode u 0"*) echo "${MOCK_SM0:-ui 5 0}" ;;\n' +
                '  *"GetAutoVolume u 1"*) echo "${MOCK_AV1:-uu 0 0}" ;;\n' +
                '  *"GetAutoVolume u 0"*) echo "${MOCK_AV0:-uu 0 0}" ;;\n' +
                '  *"GetAiAudioSceneBased"*) echo "${MOCK_AI:-ii 1 0}" ;;\n' +
                'esac\n', { mode: 493 });
            fs.writeFileSync(path.join(shBinDir, 'amixer'),
                '#!/bin/sh\n' +
                'case "$*" in\n' +
                '  *controls*)\n' +
                '    echo "numid=171,iface=MIXER,name=\'legacy dnse scene info\'"\n' +
                '    echo "numid=172,iface=MIXER,name=\'dnse ai sound\'"\n' +
                '    [ "${MOCK_NO_SCENE:-0}" = "1" ] || echo "numid=173,iface=MIXER,name=\'dnse scene info\'"\n' +
                '    ;;\n' +
                '  *"cget numid=171"*)\n' +
                '    echo "numid=171,iface=MIXER,name=\'legacy dnse scene info\'"\n' +
                '    echo "  ; type=INTEGER,access=rw------,values=1,min=0,max=1,step=0"\n' +
                '    echo "  : values=1"\n' +
                '    ;;\n' +
                '  *"cget numid=173"*)\n' +
                '    echo "numid=173,iface=MIXER,name=\'dnse scene info\'"\n' +
                '    echo "  ; type=INTEGER,access=rw------,values=4,min=-2147483648,max=2147483647,step=0"\n' +
                '    [ "${MOCK_NO_VAL_LINE:-0}" = "1" ] || echo "  : values=${MOCK_SCENE:-1,141557760,543,0}"\n' +
                '    ;;\n' +
                'esac\n', { mode: 493 });
            var runSnip = function (envExtra) {
                if (fs.existsSync(shLog)) fs.unlinkSync(shLog);
                var env = Object.assign({}, process.env, {
                    PATH: shBinDir + path.delimiter + (process.env.PATH || ''),
                    MOCK_LOG: shLog
                }, envExtra);
                var r = childProcess.spawnSync(shBin, ['-c', tvSnip], { env: env, encoding: 'utf8' });
                return { status: r.status, log: fs.existsSync(shLog) ? fs.readFileSync(shLog, 'utf8') : '' };
            };
            // Regression: when live dnse scene info is already 1,..., snippet must no-op and exit 0
            var rNoop = runSnip({ MOCK_SPK: '0', MOCK_AITECH: 'True', MOCK_SM1: 'ui 5 0', MOCK_SM0: 'ui 5 0', MOCK_AV1: 'uu 0 0', MOCK_AV0: 'uu 0 0', MOCK_AI: 'ii 1 0', MOCK_SCENE: '1,141557760,543,0' });
            assert.strictEqual(rNoop.status, 0, 'restoreTvDspSnippet must exit 0 when live dnse scene info is already 1');
            assert.strictEqual(rNoop.log.indexOf('SetSoundMode'), -1, 'no-op skips SetSoundMode');
            assert.strictEqual(rNoop.log.indexOf('SetAutoVolume'), -1, 'no-op skips SetAutoVolume');
            assert.strictEqual(rNoop.log.indexOf('SetAiAudioSceneBased'), -1, 'no-op skips SetAiAudioSceneBased when live scene is 1');
            // Regression: when DB GetAiAudioSceneBased is 0, MUST no-op exit 0 even if db/aitech/enable is True and scene is 0
            var rDbOff = runSnip({ MOCK_SPK: '0', MOCK_AITECH: 'True', MOCK_SM1: 'ui 5 0', MOCK_SM0: 'ui 5 0', MOCK_AV1: 'uu 0 0', MOCK_AV0: 'uu 0 0', MOCK_AI: 'ii 0 0', MOCK_SCENE: '0,141557760,543,0' });
            assert.strictEqual(rDbOff.status, 0, 'restoreTvDspSnippet must exit 0 when DB AI audio is 0');
            assert.strictEqual(rDbOff.log.indexOf('SetAiAudioSceneBased'), -1, 'must NOT enable AI audio when DB GetAiAudioSceneBased is 0 even if db/aitech/enable is True');
            // Regression: non-TV speaker (SpeakerSelection != 0) skips all busctl calls
            var rExtSpk = runSnip({ MOCK_SPK: '2', MOCK_SM1: 'ui 5 0', MOCK_SM0: 'ui 1 0', MOCK_AI: 'ii 1 0', MOCK_SCENE: '0,141557760,543,0' });
            assert.strictEqual(rExtSpk.status, 0);
            assert.strictEqual(rExtSpk.log, '', 'non-TV speaker must skip all busctl calls');
            // Regression: AVOC non-zero rc (-1) must skip SetSoundMode & SetAiAudioSceneBased
            var rBadRc = runSnip({ MOCK_SPK: '0', MOCK_SM1: 'ui 5 -1', MOCK_SM0: 'ui 1 0', MOCK_AI: 'ii 1 -1', MOCK_SCENE: '0,141557760,543,0' });
            assert.strictEqual(rBadRc.status, 0);
            assert.strictEqual(rBadRc.log.indexOf('SetSoundMode'), -1, 'non-zero AVOC rc must not call SetSoundMode');
            assert.strictEqual(rBadRc.log.indexOf('SetAiAudioSceneBased'), -1, 'non-zero AVOC rc must not call SetAiAudioSceneBased');
            // Full restore path: mismatched SM/AV + untouched DB AI=1 + live dnse scene info=0,... -> calls RAM-only SetAiAudioSceneBased ii 1 0 (NEVER ii 1 1) and exits 0 (ignoring prefix-colliding legacy control)
            var rFull = runSnip({ MOCK_SPK: '0', MOCK_AITECH: 'False', MOCK_SM1: 'ui 5 0', MOCK_SM0: 'ui 1 0', MOCK_AV1: 'uu 1 0', MOCK_AV0: 'uu 0 0', MOCK_AI: 'ii 1 0', MOCK_SCENE: '0,141557760,543,0' });
            assert.strictEqual(rFull.status, 0);
            assert.ok(rFull.log.indexOf('SetSoundMode uu 5 0') >= 0, 'restores DB sound mode 5');
            assert.ok(rFull.log.indexOf('SetAutoVolume uu 1 0') >= 0, 'restores DB auto volume 1');
            assert.ok(rFull.log.indexOf('SetAiAudioSceneBased ii 1 0') >= 0, 'restores AI audio scene-based RAM-only (save_type=0)');
            assert.strictEqual(rFull.log.indexOf('SetAiAudioSceneBased ii 1 1'), -1, 'must NEVER call SetAiAudioSceneBased ii 1 1');
            // Single-value dnse scene info=0 -> restores RAM-only ii 1 0
            var rSoloZero = runSnip({ MOCK_SPK: '0', MOCK_SM1: 'ui 5 0', MOCK_SM0: 'ui 5 0', MOCK_AV1: 'uu 0 0', MOCK_AV0: 'uu 0 0', MOCK_AI: 'ii 1 0', MOCK_SCENE: '0' });
            assert.strictEqual(rSoloZero.status, 0);
            assert.ok(rSoloZero.log.indexOf('SetAiAudioSceneBased ii 1 0') >= 0, 'single-value scene=0 restores RAM-only ii 1 0');
            // Non-S90C fallback: missing dnse scene info control with DB AI=1 falls back to RAM-only ii 1 0 (matching AlsaControl.cs)
            var rNoCtrlOn = runSnip({ MOCK_SPK: '0', MOCK_SM1: 'ui 5 0', MOCK_SM0: 'ui 5 0', MOCK_AV1: 'uu 0 0', MOCK_AV0: 'uu 0 0', MOCK_AI: 'ii 1 0', MOCK_NO_SCENE: '1' });
            assert.strictEqual(rNoCtrlOn.status, 0);
            assert.ok(rNoCtrlOn.log.indexOf('SetAiAudioSceneBased ii 1 0') >= 0, 'missing dnse scene info with DB AI=1 falls back to RAM-only ii 1 0');
            assert.strictEqual(rNoCtrlOn.log.indexOf('SetAiAudioSceneBased ii 1 1'), -1, 'fallback must NEVER write save_type=1');
            // Non-S90C fallback: missing dnse scene info control with DB AI=0 stays strict no-op even when db/aitech/enable is True
            var rNoCtrlOff = runSnip({ MOCK_SPK: '0', MOCK_AITECH: 'True', MOCK_SM1: 'ui 5 0', MOCK_SM0: 'ui 5 0', MOCK_AV1: 'uu 0 0', MOCK_AV0: 'uu 0 0', MOCK_AI: 'ii 0 0', MOCK_NO_SCENE: '1' });
            assert.strictEqual(rNoCtrlOff.status, 0);
            assert.strictEqual(rNoCtrlOff.log.indexOf('SetAiAudioSceneBased'), -1, 'missing dnse scene info with DB AI=0 must NOT call SetAiAudioSceneBased');
            // Missing : values= line on cget (only metadata line with values=4) falls back safely to RAM-only ii 1 0 when DB AI=1
            var rNoValLine = runSnip({ MOCK_SPK: '0', MOCK_SM1: 'ui 5 0', MOCK_SM0: 'ui 5 0', MOCK_AV1: 'uu 0 0', MOCK_AV0: 'uu 0 0', MOCK_AI: 'ii 1 0', MOCK_NO_VAL_LINE: '1' });
            assert.strictEqual(rNoValLine.status, 0);
            assert.ok(rNoValLine.log.indexOf('SetAiAudioSceneBased ii 1 0') >= 0, 'missing : values= line falls back to RAM-only ii 1 0');
        } finally {
            fs.rmSync(shDir, { recursive: true, force: true });
        }
    }
    assert.ok(alsaLib.restoreCommand().indexOf('name=main out mute') >= 0);
    assert.ok(alsaLib.restoreCommand().indexOf('name=main out source disconnect') >= 0);
    assert.ok(alsaLib.restoreCommand().indexOf('SetSoundMode') >= 0, 'restoreCommand must include TV DSP restore snippet');
    assert.ok(alsaLib.restoreIfDec1Command().indexOf('MULTIMEDIA DEC1') >= 0, 'restoreIfDec1Command must guard on MULTIMEDIA DEC1');
    assert.ok(alsaLib.restoreIfDec1Command().indexOf('SetSoundMode') >= 0, 'restoreIfDec1Command must include TV DSP restore snippet');
    var parsedAlsa = alsaLib.parseStatus(
        '; type=ENUMERATED,access=rw------,values=1,items=13\n  ; Item #11 \'MULTIMEDIA DEC1\'\n  : values=11\n===ALSA_SEP===\n' +
        '; type=BOOLEAN,access=rw------,values=1\n  : values=off\n===ALSA_SEP===\n' +
        '; type=ENUMERATED,access=rw------,values=1\n  : values=0\n===ALSA_SEP===\n' +
        '; type=BOOLEAN,access=rw------,values=1\n  : values=on\n===ALSA_SEP===\n' +
        '; type=BOOLEAN,access=rw------,values=1\n  : values=off\n===ALSA_SEP===\n' +
        '; type=ENUMERATED,access=rw------,values=1,items=8\n  ; Item #3 \'PCM\'\n  ; Item #7 \'MCH PCM\'\n  : values=7\n===ALSA_SEP===\n' +
        '; type=BOOLEAN,access=rw------,values=1\n  : values=off\n'
    );
    assert.deepStrictEqual(parsedAlsa, {
        sourceSelect: '11',
        mainOutMute: 'off',
        disconnect: '0',
        earcEnabled: 'on',
        arcEnabled: 'off',
        spdifFormat: 'MCH PCM',
        passThrough: 'off'
    });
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
                assert.ok(idleExecs[0].indexOf('MULTIMEDIA DEC1') >= 0 && idleExecs[0].indexOf('values=') >= 0, 'stopSession must guard ALSA restore on DEC1');
            }).then(function () {

            // 7. index.js lifecycle + Control Center 5-row card & Vetro ChoiceCard invariants
            function assertValidVetroCard(card, ctxLabel) {
                assert.ok(card && Array.isArray(card.rows) && card.rows.length >= 1 && card.rows.length <= 7, ctxLabel + ': row count 1..7');
                var tickedCount = 0;
                for (var ri = 0; ri < card.rows.length; ri++) {
                    var row = card.rows[ri];
                    assert.ok(typeof row.id === 'string' && /^[A-Za-z0-9_.-]{1,40}$/.test(row.id), ctxLabel + ': valid row id ' + row.id);
                    assert.ok(typeof row.label === 'string' && row.label.length > 0 && row.label.length <= 40, ctxLabel + ': valid label');
                    var val = row.value ? String(row.value) : '';
                    assert.ok(val.length <= 24, ctxLabel + ': value <= 24');
                    var rendered = val ? (row.label + ' \u00b7 ' + val) : row.label;
                    assert.ok(rendered.length <= 24, ctxLabel + ': rendered row "' + rendered + '" must be <= 24 chars (got ' + rendered.length + ')');
                    if (row.id === 'dialog-extra') {
                        assert.strictEqual(row.ticked, false, ctxLabel + ': dialog-extra MUST always have ticked:false so OK always toggles');
                    }
                    if (row.ticked) tickedCount++;
                }
                assert.ok(tickedCount <= 1, ctxLabel + ': at most ONE row may have ticked:true (got ' + tickedCount + ')');
                assert.ok(typeof card.note === 'string' && card.note.length <= 20, ctxLabel + ': note "' + card.note + '" must be <= 20 chars');
            }
            function simulateVetroOk(pl, rowId) {
                var c = pl.card();
                assertValidVetroCard(c, 'before OK(' + rowId + ')');
                var target = null;
                for (var ri = 0; ri < c.rows.length; ri++) {
                    if (c.rows[ri].id === rowId) { target = c.rows[ri]; break; }
                }
                assert.ok(target, 'row ' + rowId + ' must exist in card()');
                assert.strictEqual(target.ticked, false, 'Vetro ChoiceCard ignores OK on ticked:true row ' + rowId);
                return pl.cardSelect(rowId);
            }
            function postPluginRoute(pl, sub, bodyObj) {
                return new Promise(function (resolve) {
                    var statusCode = 200;
                    var fakeRes = {
                        headersSent: false,
                        writeHead: function (code) { statusCode = code; },
                        end: function (txt) { resolve({ status: statusCode, body: JSON.parse(txt) }); }
                    };
                    var fakeReq = {
                        method: 'POST',
                        on: function (ev, cb) {
                            if (ev === 'data') cb(Buffer.from(JSON.stringify(bodyObj), 'utf8'));
                            if (ev === 'end') cb();
                            return fakeReq;
                        }
                    };
                    assert.strictEqual(pl.route(fakeReq, fakeRes, sub), true);
                });
            }

            var probeSrvCard = http.createServer();
            return new Promise(function (resolve) {
                probeSrvCard.listen(0, '127.0.0.1', function () {
                    var pCard = probeSrvCard.address().port;
                    probeSrvCard.close(function () { resolve(pCard); });
                });
            }).then(function (freePortCard) {
            var savedCfg = { port: freePortCard, enabled: true, smartCardMode: false };
            var visEvents = [];
            var plugin = createPlugin({
                dir: tmpDir,
                setCardVisible: function (v) { visEvents.push(Boolean(v)); },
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
                assert.strictEqual(plugin.status().version, '0.2.0-beta.2');
                assert.strictEqual(plugin.status().supportsCardVisibility, true);
                assert.strictEqual(visEvents[visEvents.length - 1], false, 'smartCardMode=false hides card when idle on start');
                assert.strictEqual(plugin.status().config.gainTrimDb, 0, 'default gainTrimDb is 0 dB (Standard)');
                assert.strictEqual(plugin.status().config.dialogBoostDb, 0);
                assert.strictEqual(plugin.status().config.nightMode, 'off');
                assert.strictEqual(plugin.status().config.earcDspMode, 'bit-exact');
                assert.strictEqual(plugin.status().config.tvDspGuard, 'full');
                assert.strictEqual(plugin.status().config.smartCardMode, false);
                var card = plugin.card();
                assertValidVetroCard(card, 'initial');
                assert.strictEqual(card.rows.length, 5, 'enabled card must have 4 dynamic presets + Extra Dialog +3 dB');
                assert.deepStrictEqual(
                    card.rows.map(function (r) { return r.id; }),
                    ['preset-standard', 'preset-cinema', 'preset-night', 'preset-bit-exact', 'dialog-extra']
                );
                assert.strictEqual(card.rows[4].label, 'Extra Dialog +3 dB');
                assert.strictEqual(card.rows[0].ticked, true, 'Standard is ticked by default');
                assert.strictEqual(card.rows[4].value, 'Off');
                assert.strictEqual(card.note, 'Ready');

                // Toggle Extra Dialog +3 dB ON while Standard is active -> Standard stays ticked, dialogBoostDb=3, gainTrimDb stays 0
                return simulateVetroOk(plugin, 'dialog-extra');
            }).then(function (res) {
                assert.strictEqual(res.ok, true);
                assert.strictEqual(savedCfg.gainTrimDb, undefined, 'dialog-extra must not touch global gainTrimDb');
                assert.strictEqual(plugin.status().config.gainTrimDb, 0);
                assert.strictEqual(savedCfg.dialogBoostDb, 3);
                var c = plugin.card();
                assertValidVetroCard(c, 'Standard + Extra Dialog +3 dB');
                assert.strictEqual(c.rows[0].ticked, true, 'Standard remains ticked with Extra Dialog +3 dB ON');
                assert.strictEqual(c.rows[4].value, 'On');
                assert.strictEqual(c.note, 'Ready');

                // Switch Standard -> Cinema while Extra Dialog +3 dB is ON -> preserves +3 dB extra speech (dialogBoostDb=6, Light DRC)!
                return simulateVetroOk(plugin, 'preset-cinema');
            }).then(function (res) {
                assert.strictEqual(res.ok, true);
                assert.strictEqual(savedCfg.gainTrimDb, 0);
                assert.strictEqual(savedCfg.dialogBoostDb, 6);
                assert.strictEqual(savedCfg.nightMode, 'light');
                var c = plugin.card();
                assertValidVetroCard(c, 'Cinema + Extra Dialog +3 dB');
                assert.strictEqual(c.rows[1].ticked, true, 'Cinema is ticked');
                assert.strictEqual(c.rows[4].value, 'On', 'Extra Dialog +3 dB preserved across Cinema');

                // Switch Cinema -> Night while Extra Dialog +3 dB is ON -> preserves +3 dB extra speech (dialogBoostDb=6, Strong DRC)!
                return simulateVetroOk(plugin, 'preset-night');
            }).then(function (res) {
                assert.strictEqual(res.ok, true);
                assert.strictEqual(savedCfg.gainTrimDb, 0);
                assert.strictEqual(savedCfg.dialogBoostDb, 6);
                assert.strictEqual(savedCfg.nightMode, 'strong');
                var c = plugin.card();
                assertValidVetroCard(c, 'Night + Extra Dialog +3 dB');
                assert.strictEqual(c.rows[2].ticked, true, 'Night is ticked');
                assert.strictEqual(c.rows[4].value, 'On');

                // Toggle Extra Dialog +3 dB OFF in Night -> back to Night baseline (dialogBoostDb=3, Off)
                return simulateVetroOk(plugin, 'dialog-extra');
            }).then(function (res) {
                assert.strictEqual(res.ok, true);
                assert.strictEqual(savedCfg.dialogBoostDb, 3);
                assert.strictEqual(savedCfg.nightMode, 'strong');
                var c = plugin.card();
                assertValidVetroCard(c, 'Night base');
                assert.strictEqual(c.rows[2].ticked, true);
                assert.strictEqual(c.rows[4].value, 'Off');

                // Switch Night -> Bit-Exact -> resets gainTrimDb to -10, dialogBoostDb=0, nightMode=off
                return simulateVetroOk(plugin, 'preset-bit-exact');
            }).then(function (res) {
                assert.strictEqual(res.ok, true);
                assert.strictEqual(savedCfg.gainTrimDb, -10);
                assert.strictEqual(savedCfg.dialogBoostDb, 0);
                assert.strictEqual(savedCfg.nightMode, 'off');
                var c = plugin.card();
                assertValidVetroCard(c, 'Bit-Exact');
                assert.strictEqual(c.rows[3].ticked, true, 'Bit-Exact is ticked');
                assert.strictEqual(c.rows[4].value, 'Off', 'Bit-Exact clears Extra Dialog +3 dB');
                assert.strictEqual(c.note, 'Ready');

                // From Bit-Exact, toggling Extra Dialog +3 dB ON switches cleanly to Standard + +3 dB speech
                return simulateVetroOk(plugin, 'dialog-extra');
            }).then(function (res) {
                assert.strictEqual(res.ok, true);
                assert.strictEqual(savedCfg.gainTrimDb, 0);
                assert.strictEqual(savedCfg.dialogBoostDb, 3);
                assert.strictEqual(savedCfg.nightMode, 'off');
                var c = plugin.card();
                assertValidVetroCard(c, 'Bit-Exact -> Extra Dialog +3 dB');
                assert.strictEqual(c.rows[0].ticked, true, 'Standard ticked after enabling Extra Dialog +3 dB from Bit-Exact');
                assert.strictEqual(c.rows[4].value, 'On');

                // From Bit-Exact -> Cinema resets gainTrimDb from -10 to 0 and applies Cinema base (3 / light)
                return simulateVetroOk(plugin, 'preset-bit-exact').then(function () {
                    return simulateVetroOk(plugin, 'preset-cinema');
                });
            }).then(function () {
                assert.strictEqual(savedCfg.gainTrimDb, 0);
                assert.strictEqual(savedCfg.dialogBoostDb, 3);
                assert.strictEqual(savedCfg.nightMode, 'light');

                // Custom positive gain from Web UI (+6 dB) shows Ready (+6 dB) note and keeps active preset ticked
                return postPluginRoute(plugin, 'config', { gainTrimDb: 6, dialogBoostDb: 0, nightMode: 'off' });
            }).then(function (r) {
                assert.strictEqual(r.status, 200);
                assert.strictEqual(r.body.ok, true);
                var c = plugin.card();
                assertValidVetroCard(c, 'Custom +6 dB');
                assert.strictEqual(c.rows[0].ticked, true);
                assert.strictEqual(c.rows[4].value, 'Off');
                assert.strictEqual(c.note, 'Ready (+6 dB)');

                // Non-Bit-Exact -10 dB (gainTrimDb=-10 with Dialog Boost +6) ticks NO preset and shows On on Extra Dialog +3 dB row
                return postPluginRoute(plugin, 'config', { gainTrimDb: -10, dialogBoostDb: 6, nightMode: 'off' });
            }).then(function (r) {
                assert.strictEqual(r.status, 200);
                var c = plugin.card();
                assertValidVetroCard(c, 'Non-Bit-Exact -10 dB');
                assert.strictEqual(c.rows.some(function (row) { return row.ticked; }), false, 'Non-Bit-Exact -10 dB ticks no preset');
                assert.strictEqual(c.rows[4].value, 'On', 'Non-Bit-Exact -10 dB displays On on Extra Dialog +3 dB row');
                assert.strictEqual(c.note, 'Ready (-10 dB)');
                return simulateVetroOk(plugin, 'preset-standard');
            }).then(function () {
                assert.strictEqual(savedCfg.gainTrimDb, 0);
                assert.strictEqual(savedCfg.dialogBoostDb, 0);
                assert.strictEqual(savedCfg.nightMode, 'off');
                assert.strictEqual(plugin.card().rows[0].ticked, true);

                // POST config validates dialogBoostDb=9, nightMode=light, earcDspMode, tvDspGuard and yields Custom (0 ticked -> all 4 presets clickable)
                return postPluginRoute(plugin, 'config', { dialogBoostDb: 9, nightMode: 'light', earcDspMode: 'keep-dsp', tvDspGuard: 'keep-tone' });
            }).then(function (r) {
                assert.strictEqual(r.status, 200);
                assert.ok(r.body && r.body.ok);
                assert.strictEqual(savedCfg.dialogBoostDb, 9);
                assert.strictEqual(savedCfg.nightMode, 'light');
                assert.strictEqual(savedCfg.earcDspMode, 'keep-dsp');
                assert.strictEqual(savedCfg.tvDspGuard, 'keep-tone');
                var c = plugin.card();
                assertValidVetroCard(c, 'Custom DSP');
                assert.strictEqual(c.rows.some(function (row) { return row.ticked; }), false, 'Custom config ticks no preset so all 4 are selectable');
                assert.strictEqual(c.rows[4].value, 'On');
                return simulateVetroOk(plugin, 'dialog-extra');
            }).then(function () {
                assert.strictEqual(savedCfg.dialogBoostDb, 3, 'Clicking Dialog +3 dB from +9 resets cleanly to mode base (+3 dB)');
                assert.strictEqual(plugin.card().rows[1].ticked, true, 'Cinema ticked after resetting +9 -> +3');
                return simulateVetroOk(plugin, 'preset-standard');
            }).then(function () {
                assert.strictEqual(savedCfg.gainTrimDb, 0);
                assert.strictEqual(savedCfg.dialogBoostDb, 0);
                assert.strictEqual(savedCfg.nightMode, 'off');
                assert.strictEqual(plugin.card().rows[0].ticked, true);

                // Disabled state shows single Enable Bridge row + note: Off, and OK re-enables cleanly
                return postPluginRoute(plugin, 'toggle', { enabled: false });
            }).then(function (r) {
                assert.strictEqual(r.status, 200);
                var c = plugin.card();
                assertValidVetroCard(c, 'Disabled');
                assert.strictEqual(c.rows.length, 1);
                assert.strictEqual(c.rows[0].id, 'enable-bridge');
                assert.strictEqual(c.rows[0].ticked, false);
                assert.strictEqual(c.note, 'Off');
                return plugin.cardSelect('preset-cinema');
            }).then(function (rOff) {
                assert.strictEqual(rOff.ok, false, 'preset selection while disabled surfaces error');
                return simulateVetroOk(plugin, 'enable-bridge');
            }).then(function (rEn) {
                assert.strictEqual(rEn.ok, true);
                var c = plugin.card();
                assertValidVetroCard(c, 'Re-enabled');
                assert.strictEqual(c.rows.length, 5);
                assert.strictEqual(c.note, 'Ready');

                // status route must cache ALSA reads (zero redundant amixer forks on rapid 3s UI polling)
                var execCountBeforeStatus = execCmds.length;
                var statusRes1 = null;
                var statusRes2 = null;
                var makeStatusRes = function (cb) {
                    return {
                        headersSent: false,
                        writeHead: function () {},
                        end: function (txt) { cb(JSON.parse(txt)); }
                    };
                };
                assert.strictEqual(plugin.route({ method: 'GET' }, makeStatusRes(function (d) { statusRes1 = d; }), 'status'), true);
                return new Promise(function (resolve) { setTimeout(resolve, 25); }).then(function () {
                    assert.ok(statusRes1 && statusRes1.config);
                    var afterFirstStatus = execCmds.length;
                    assert.strictEqual(afterFirstStatus, execCountBeforeStatus + 1, 'first status call probes ALSA once when daemon is idle');
                    assert.strictEqual(plugin.route({ method: 'GET' }, makeStatusRes(function (d) { statusRes2 = d; }), 'status'), true);
                    return new Promise(function (resolve) { setTimeout(resolve, 25); }).then(function () {
                        assert.ok(statusRes2 && statusRes2.config);
                        assert.strictEqual(execCmds.length, afterFirstStatus, 'second status poll within TTL must reuse cached ALSA without re-forking amixer');
                        return plugin.stop();
                    });
                });
            }).then(function () {
                // 7b. Live active-session card notes, IPC forwarding, error surfacing, non-spawning stale daemon, and Port error note
                var ipcCalls = [];
                var ipcFail500 = false;
                var ipcReturn404 = false;
                var mockSession = {
                    ok: true,
                    sessionId: 'live-71',
                    state: 'PLAYING',
                    track: { codecName: 'truehd', codecFamily: 'truehd', channels: 8, sampleRate: 48000 },
                    outputFormat: { sampleRate: 48000, bitDepth: 24, channels: 8, mode: 'auto-mch' },
                    earcActive: false,
                    bitExactActive: false,
                    gainTrimDb: 0,
                    dialogBoostDb: 0,
                    nightMode: 'off'
                };
                var mockIpcSrv = http.createServer(function (req, res) {
                    var chunks = [];
                    req.on('data', function (c) { chunks.push(c); });
                    req.on('end', function () {
                        var body = chunks.length ? JSON.parse(Buffer.concat(chunks).toString('utf8')) : {};
                        ipcCalls.push({ method: req.method, url: req.url, body: body });
                        if (req.url === '/internal/health') {
                            res.writeHead(200, { 'Content-Type': 'application/json' });
                            res.end(JSON.stringify({ ok: true, activeSession: ipcReturn404 ? null : mockSession }));
                            return;
                        }
                        if (req.url === '/internal/session/open') {
                            res.writeHead(200, { 'Content-Type': 'application/json' });
                            res.end(JSON.stringify(mockSession));
                            return;
                        }
                        if (req.url === '/internal/session/config') {
                            if (ipcReturn404) {
                                res.writeHead(404, { 'Content-Type': 'application/json' });
                                res.end(JSON.stringify({ ok: false, error: 'No matching session' }));
                                return;
                            }
                            if (ipcFail500) {
                                res.writeHead(500, { 'Content-Type': 'application/json' });
                                res.end(JSON.stringify({ ok: false, error: 'DSP apply failed' }));
                                return;
                            }
                            if (typeof body.gainTrimDb === 'number') mockSession.gainTrimDb = body.gainTrimDb;
                            if (typeof body.dialogBoostDb === 'number') mockSession.dialogBoostDb = body.dialogBoostDb;
                            if (body.nightMode) mockSession.nightMode = body.nightMode;
                            if (body.outputMode) mockSession.outputFormat.mode = body.outputMode;
                            res.writeHead(200, { 'Content-Type': 'application/json' });
                            res.end(JSON.stringify(mockSession));
                            return;
                        }
                        res.writeHead(200, { 'Content-Type': 'application/json' });
                        res.end(JSON.stringify({ ok: true }));
                    });
                });
                return new Promise(function (resolve) {
                    mockIpcSrv.listen(0, '127.0.0.1', function () { resolve(mockIpcSrv.address().port); });
                }).then(function (ipcPort) {
                    var probeLive = http.createServer();
                    return new Promise(function (resolve) {
                        probeLive.listen(0, '127.0.0.1', function () {
                            var pLive = probeLive.address().port;
                            probeLive.close(function () { resolve({ ipcPort: ipcPort, httpPort: pLive }); });
                        });
                    });
                }).then(function (ports) {
                    var liveCfg = { port: ports.httpPort, enabled: true, smartCardMode: false };
                    var liveExecs = [];
                    var liveVis = [];
                    var livePlugin = createPlugin({
                        dir: path.join(tmpDir, 'live-card'),
                        ipcPort: ports.ipcPort,
                        setCardVisible: function (v) { liveVis.push(Boolean(v)); },
                        config: {
                            get: function () { return liveCfg; },
                            set: function (v) { liveCfg = v; }
                        },
                        execute: function (cmd) {
                            liveExecs.push(cmd);
                            return Promise.resolve({
                                exit_code: 0,
                                stdout: JSON.stringify({ ok: true, supported: true }),
                                stderr: ''
                            });
                        }
                    });
                    return livePlugin.start().then(function () {
                        assert.strictEqual(liveVis[liveVis.length - 1], false, 'smartCardMode=false hides card before session open');
                        // Open a session on the live HTTP API so daemonRunning=true and activeSession is populated
                        return httpJson(ports.httpPort, 'POST', '/session/open', { url: 'http://127.0.0.1/remux.mkv' });
                    }).then(function (openRes) {
                        assert.strictEqual(openRes.status, 200);
                        assert.strictEqual(liveVis[liveVis.length - 1], true, 'session open makes hidden card visible');
                        var c1 = livePlugin.card();
                        assertValidVetroCard(c1, 'Live TrueHD 7.1');
                        assert.strictEqual(c1.note, 'TrueHD 7.1');

                        // Extra Dialog +3 dB forwards dialogBoostDb to daemon without changing global gainTrimDb
                        return simulateVetroOk(livePlugin, 'dialog-extra');
                    }).then(function (r) {
                        assert.strictEqual(r.ok, true);
                        var cfgCall = ipcCalls[ipcCalls.length - 1];
                        assert.strictEqual(cfgCall.url, '/internal/session/config');
                        assert.strictEqual(cfgCall.body.dialogBoostDb, 3);
                        assert.strictEqual(cfgCall.body.gainTrimDb, undefined);
                        var c2 = livePlugin.card();
                        assertValidVetroCard(c2, 'Live TrueHD 7.1 Extra Dialog +3 dB');
                        assert.strictEqual(c2.rows[4].value, 'On');
                        assert.strictEqual(c2.note, 'TrueHD 7.1');

                        // tvDspGuard live update forwards to /internal/session/config
                        return postPluginRoute(livePlugin, 'config', { tvDspGuard: 'keep-tone' });
                    }).then(function (rTg) {
                        assert.strictEqual(rTg.status, 200);
                        assert.strictEqual(ipcCalls[ipcCalls.length - 1].body.tvDspGuard, 'keep-tone');

                        // eARC Bit-Exact note when bitExactActive=true, and NOT falsely eARC Bit-Exact when bitExactActive=false
                        mockSession.earcActive = true;
                        mockSession.bitExactActive = true;
                        return simulateVetroOk(livePlugin, 'preset-cinema');
                    }).then(function () {
                        var cEarc = livePlugin.card();
                        assertValidVetroCard(cEarc, 'Live eARC Bit-Exact');
                        assert.strictEqual(cEarc.note, 'eARC Bit-Exact');
                        mockSession.bitExactActive = false;
                        return postPluginRoute(livePlugin, 'config', { earcDspMode: 'keep-dsp' });
                    }).then(function () {
                        var cEarcNoBe = livePlugin.card();
                        assertValidVetroCard(cEarcNoBe, 'Live eARC non-bit-exact');
                        assert.strictEqual(cEarcNoBe.note, 'TrueHD 7.1', 'eARC with bitExactActive=false must not claim eARC Bit-Exact or +3dB when trim bypassed');
                        mockSession.earcActive = false;
                        mockSession.bitExactActive = false;
                        return postPluginRoute(livePlugin, 'config', { earcDspMode: 'bit-exact' });
                    }).then(function () {

                        // Daemon 500 error MUST be surfaced AND must NOT commit unapplied config (so failed preset stays clickable for retry!)
                        ipcFail500 = true;
                        return simulateVetroOk(livePlugin, 'preset-night');
                    }).then(function (rErr) {
                        assert.strictEqual(rErr.ok, false, 'cardSelect must surface daemon 500 error');
                        assert.ok(rErr.note && rErr.note.indexOf('DSP apply failed') >= 0);
                        assert.strictEqual(liveCfg.nightMode, 'light', 'failed live apply must NOT overwrite persisted preset');
                        var cAfterFail = livePlugin.card();
                        assert.strictEqual(cAfterFail.rows[1].ticked, true, 'Cinema stays ticked after Night apply failure');
                        assert.strictEqual(cAfterFail.rows[2].ticked, false, 'Night stays unticked so user can retry OK in Vetro ChoiceCard');
                        return postPluginRoute(livePlugin, 'config', { outputMode: 'stereo-downmix' });
                    }).then(function (cfgErr) {
                        assert.strictEqual(cfgErr.status, 502);
                        assert.strictEqual(cfgErr.body.ok, false);
                        assert.strictEqual(liveCfg.outputMode || 'auto-mch', 'auto-mch', 'failed POST /config must NOT persist unapplied outputMode');

                        // Recover daemon -> retrying Night now succeeds!
                        ipcFail500 = false;
                        return simulateVetroOk(livePlugin, 'preset-night');
                    }).then(function (rRetry) {
                        assert.strictEqual(rRetry.ok, true, 'retrying Night after daemon recovery must succeed');
                        assert.strictEqual(liveCfg.nightMode, 'strong');
                        assert.strictEqual(livePlugin.card().rows[2].ticked, true);

                        // Warm daemon HTTP 404 (session ended while daemon stays warm) clears stale activeSession immediately
                        ipcReturn404 = true;
                        return simulateVetroOk(livePlugin, 'preset-standard');
                    }).then(function (r404) {
                        assert.strictEqual(r404.ok, true, 'warm daemon 404 still persists new preset');
                        assert.strictEqual(livePlugin.status().activeSession, null, 'warm daemon 404 must clear stale activeSession');
                        assert.strictEqual(livePlugin.card().note, 'Ready', 'card note immediately updates from stale TrueHD 7.1 to Ready');

                        // Re-open session, then close mock IPC server (simulating crashed/exited daemon while daemonRunning is cached true)
                        ipcReturn404 = false;
                        return httpJson(ports.httpPort, 'POST', '/session/open', { url: 'http://127.0.0.1/remux2.mkv' });
                    }).then(function () {
                        return new Promise(function (resolve) { mockIpcSrv.close(resolve); });
                    }).then(function () {
                        var execsBeforeStale = liveExecs.length;
                        return simulateVetroOk(livePlugin, 'preset-cinema').then(function (rStale) {
                            assert.strictEqual(rStale.ok, true, 'stale daemon 404 still saves config cleanly');
                            assert.strictEqual(liveExecs.length, execsBeforeStale, 'cardSelect must use requestIfRunning and NEVER spawn systemd-run');
                            assert.strictEqual(liveCfg.nightMode, 'light');
                            assert.strictEqual(liveCfg.dialogBoostDb, 6);
                            return livePlugin.stop();
                        });
                    });
                });
            }).then(function () {
                // 7c. Port bind failure reports note: 'Port error' (never falsely 'Ready')
                var blocker = http.createServer();
                return new Promise(function (resolve) {
                    blocker.listen(0, '127.0.0.1', function () { resolve(blocker.address().port); });
                }).then(function (busyPort) {
                    var busyPlugin = createPlugin({
                        dir: path.join(tmpDir, 'busy-port'),
                        config: {
                            get: function () { return { port: busyPort, enabled: true, proxy: 'loopback', smartCardMode: false }; },
                            set: function () {}
                        },
                        execute: function () {
                            return Promise.resolve({
                                exit_code: 0,
                                stdout: JSON.stringify({ ok: true, supported: true }),
                                stderr: ''
                            });
                        }
                    });
                    return busyPlugin.start().then(function () {
                        var cBusy = busyPlugin.card();
                        assertValidVetroCard(cBusy, 'Port error');
                        assert.strictEqual(cBusy.note, 'Port error');
                        return busyPlugin.stop();
                    }).then(function () {
                        return new Promise(function (resolve) { blocker.close(resolve); });
                    });
                });
            }).then(function () {
                // 7d. Smart Card Mode (default ON): idle TV Sound card (Standard / Amplify / Auto Volume), external audio, race guard & toggle to OFF
                tvSoundLib.clearCache();
                var tvMode = 5;
                var tvAv = 0;
                var tvSpk = 0;
                var tvVconfWrites = [];
                var smartVis = [];
                var smartCfg = { port: 0, enabled: true, proxy: 'loopback' };
                var smartIpcSrv = http.createServer(function (req, res) {
                    var chunks = [];
                    req.on('data', function (c) { chunks.push(c); });
                    req.on('end', function () {
                        if (req.url === '/internal/health') {
                            res.writeHead(200, { 'Content-Type': 'application/json' });
                            res.end(JSON.stringify({ ok: true, activeSession: null }));
                            return;
                        }
                        if (req.url === '/internal/session/open') {
                            res.writeHead(200, { 'Content-Type': 'application/json' });
                            res.end(JSON.stringify({
                                ok: true,
                                sessionId: 'smart-s1',
                                state: 'PLAYING',
                                track: { codecName: 'dca', codecFamily: 'dts', channels: 6, sampleRate: 48000 }
                            }));
                            return;
                        }
                        res.writeHead(200, { 'Content-Type': 'application/json' });
                        res.end(JSON.stringify({ ok: true }));
                    });
                });
                return new Promise(function (resolve) {
                    smartIpcSrv.listen(0, '127.0.0.1', function () { resolve(smartIpcSrv.address().port); });
                }).then(function (sIpcPort) {
                    var probeSmart = http.createServer();
                    return new Promise(function (resolve) {
                        probeSmart.listen(0, '127.0.0.1', function () {
                            var sp = probeSmart.address().port;
                            probeSmart.close(function () { resolve({ ipcPort: sIpcPort, httpPort: sp }); });
                        });
                    });
                }).then(function (ports) {
                    smartCfg.port = ports.httpPort;
                    var delayNextRead = null;
                    var smartPlugin = createPlugin({
                        dir: path.join(tmpDir, 'smart-card'),
                        ipcPort: ports.ipcPort,
                        setCardVisible: function (v) { smartVis.push(Boolean(v)); },
                        config: {
                            get: function () { return smartCfg; },
                            set: function (v) { smartCfg = v; }
                        },
                        execute: function (cmd) {
                            if (cmd.indexOf('SpeakerSelection') >= 0 && cmd.indexOf('CHK_SM') >= 0) {
                                var reply = function () {
                                    return {
                                        exit_code: 0,
                                        stdout: 'SPK|file/private/sound/feature/SpeakerSelection, value = ' + tvSpk + ' (int)\n' +
                                            'SM|ui ' + tvMode + ' 0\n' +
                                            'AV|ui ' + tvAv + ' 0\n' +
                                            'AI|ii 1 0\n' +
                                            'CHK_SM|i 1\n' +
                                            'CHK_AV|ui 1 1\n',
                                        stderr: ''
                                    };
                                };
                                if (delayNextRead) {
                                    var fn = delayNextRead;
                                    delayNextRead = null;
                                    return new Promise(function (resolve) { fn(function () { resolve(reply()); }); });
                                }
                                return Promise.resolve(reply());
                            }
                            if (cmd.indexOf('SetSoundMode uu 1 1') >= 0) {
                                tvMode = 1;
                                return Promise.resolve({ exit_code: 0, stdout: 'SM0|ui 1 0\nSM1|ui 1 0\n', stderr: '' });
                            }
                            if (cmd.indexOf('SetSoundMode uu 5 1') >= 0) {
                                tvMode = 5;
                                return Promise.resolve({ exit_code: 0, stdout: 'SM0|ui 5 0\nSM1|ui 5 0\n', stderr: '' });
                            }
                            if (cmd.indexOf('SetAutoVolume uu ') >= 0) {
                                var mAv = /SetAutoVolume uu (\d) 1/.exec(cmd);
                                tvAv = mAv ? parseInt(mAv[1], 10) : tvAv;
                                if (cmd.indexOf('db/menu/user_set/auto_volume') >= 0) tvVconfWrites.push(cmd);
                                return Promise.resolve({ exit_code: 0, stdout: 'AV0|ui ' + tvAv + ' 0\nAV1|ui ' + tvAv + ' 0\n', stderr: '' });
                            }
                            return Promise.resolve({ exit_code: 0, stdout: JSON.stringify({ ok: true, supported: true }), stderr: '' });
                        }
                    });
                    return smartPlugin.start().then(function () {
                        assert.strictEqual(smartPlugin.status().config.smartCardMode, true, 'smartCardMode defaults to true');
                        assert.strictEqual(smartVis[smartVis.length - 1], true, 'smartCardMode=true keeps card visible while idle');
                        return Promise.resolve(smartPlugin.card());
                    }).then(function (cIdle) {
                        assertValidVetroCard(cIdle, 'Smart Mode idle TV Sound');
                        assert.strictEqual(cIdle.note, 'TV speakers');
                        assert.deepStrictEqual(cIdle.rows.map(function (r) { return r.id; }), ['tv-sound-standard', 'tv-sound-amplify', 'tv-auto-volume']);
                        assert.strictEqual(cIdle.rows[1].ticked, true, 'Amplify ticked when tvMode=5');
                        assert.strictEqual(cIdle.rows[2].value, 'Off');
                        assert.strictEqual(cIdle.rows[2].ticked, false);

                        // Select Standard -> persists mode=1
                        return smartPlugin.cardSelect('tv-sound-standard');
                    }).then(function (rStd) {
                        assert.strictEqual(rStd.ok, true);
                        assert.strictEqual(tvMode, 1);
                        return Promise.resolve(smartPlugin.card());
                    }).then(function (cStd) {
                        assert.strictEqual(cStd.rows[0].ticked, true, 'Standard now ticked');

                        // Toggle Auto Volume ON -> syncs vconftool
                        return smartPlugin.cardSelect('tv-auto-volume');
                    }).then(function (rAv) {
                        assert.strictEqual(rAv.ok, true);
                        assert.strictEqual(tvAv, 1);
                        assert.ok(tvVconfWrites.length === 1 && tvVconfWrites[0].indexOf('db/menu/user_set/auto_volume 1') >= 0, 'toggleTvAutoVolume syncs vconf bool with numeric 1/0');
                        return Promise.resolve(smartPlugin.card());
                    }).then(function (cAv) {
                        assert.strictEqual(cAv.rows[2].value, 'On');

                        // Regression: external TV menu change within 1.5s cache TTL must not cause stale toggle
                        tvAv = 0; // changed externally without clearing tvSoundLib cache
                        return smartPlugin.cardSelect('tv-auto-volume');
                    }).then(function (rAvFresh) {
                        assert.strictEqual(rAvFresh.ok, true);
                        assert.strictEqual(tvAv, 1, 'cardSelect tv-auto-volume must force-read live TV state and toggle 0 -> 1');

                        // External audio (SpeakerSelection=1) -> choosable: false, note: External audio AND hides card via setCardVisible(false)
                        tvSpk = 1;
                        tvSoundLib.clearCache();
                        return Promise.resolve(smartPlugin.card());
                    }).then(function (cExt) {
                        assert.strictEqual(cExt.choosable, false);
                        assert.strictEqual(cExt.rows.length, 0);
                        assert.strictEqual(cExt.note, 'External audio');
                        assert.strictEqual(smartVis[smartVis.length - 1], false, 'idle external audio must hide card via setCardVisible(false) even when smartCardMode=true');

                        // Race guard: start card() read while idle, open session before read resolves -> MUST return 5-row bridge card!
                        tvSpk = 0;
                        tvSoundLib.clearCache();
                        var releaseRead = null;
                        delayNextRead = function (fn) { releaseRead = fn; };
                        var pendingCard = Promise.resolve(smartPlugin.card());
                        return httpJson(ports.httpPort, 'POST', '/session/open', { url: 'http://127.0.0.1/dts.mkv' }).then(function (openRes) {
                            assert.strictEqual(openRes.status, 200);
                            releaseRead();
                            return pendingCard;
                        });
                    }).then(function (cRace) {
                        assertValidVetroCard(cRace, 'Smart Mode race guard');
                        assert.strictEqual(cRace.rows.length, 5, 'in-flight idle read resolving after session open must return 5-row Audio Bridge card');
                        assert.strictEqual(cRace.note, 'DTS-HD 5.1');

                        // cardSelect('tv-sound-standard') while active session exists must refuse
                        return smartPlugin.cardSelect('tv-sound-standard');
                    }).then(function (rGuard) {
                        assert.strictEqual(rGuard.ok, false);
                        assert.strictEqual(rGuard.note, 'Audio Bridge active');

                        // Stop session + toggle smartCardMode=false -> card hides via setCardVisible(false)
                        return httpJson(ports.httpPort, 'POST', '/session/stop', { sessionId: 'smart-s1' });
                    }).then(function () {
                        return postPluginRoute(smartPlugin, 'config', { smartCardMode: false });
                    }).then(function () {
                        assert.strictEqual(smartVis[smartVis.length - 1], false, 'toggling smartCardMode=false hides idle card');
                        return postPluginRoute(smartPlugin, 'config', { smartCardMode: true });
                    }).then(function () {
                        assert.strictEqual(smartVis[smartVis.length - 1], true, 'toggling smartCardMode=true shows idle card');
                        return smartPlugin.stop();
                    }).then(function () {
                        return new Promise(function (resolve) { smartIpcSrv.close(resolve); });
                    });
                });
            }).then(function () {
                // 7e. External audio (eARC / ARC / Optical / BT):
                //     - tv-sound.js readSpeakerOutput / parseSpeakerOutput
                //     - Idle auto-hide on boot & dynamic speaker switching via lightweight poll (even with smartCardMode=true)
                //     - Older Vetro degradation without setCardVisible (zero background speaker polling)
                //     - Soundbar/AVR active card (Bit-Exact, Cinema, Night, Extra Dialog +3 dB, Output) + live IPC earcDspMode switching
                //     - TV-speaker active card remains 100% unchanged
                var spkTv = tvSoundLib.parseSpeakerOutput('SPK|file/private/sound/feature/SpeakerSelection, value = 0 (Int32)\nEARC|  : values=off\nARC|  : values=off\n');
                assert.strictEqual(spkTv.ok, true);
                assert.strictEqual(spkTv.speakerSelection, 0);
                assert.strictEqual(spkTv.earcOn, false);
                assert.strictEqual(spkTv.arcOn, false);
                assert.strictEqual(spkTv.isExternal, false);
                assert.strictEqual(spkTv.isTvSpeaker, true);

                var spkEarc = tvSoundLib.parseSpeakerOutput('SPK|file/private/sound/feature/SpeakerSelection, value = 2 (Int32)\nEARC|  : values=on\nARC|  : values=off\n');
                assert.strictEqual(spkEarc.ok, true);
                assert.strictEqual(spkEarc.isExternal, true);
                assert.strictEqual(spkEarc.isTvSpeaker, false);

                var spkOpt = tvSoundLib.parseSpeakerOutput('SPK|file/private/sound/feature/SpeakerSelection, value = 1 (Int32)\nEARC|  : values=off\nARC|  : values=off\n');
                assert.strictEqual(spkOpt.ok, true);
                assert.strictEqual(spkOpt.isExternal, true);
                assert.strictEqual(spkOpt.isTvSpeaker, false);

                var spkOnlyArc = tvSoundLib.parseSpeakerOutput('SPK|\nEARC|  : values=off\nARC|  : values=on\n');
                assert.strictEqual(spkOnlyArc.ok, true);
                assert.strictEqual(spkOnlyArc.arcOn, true);
                assert.strictEqual(spkOnlyArc.isExternal, true);

                var spkEmpty = tvSoundLib.parseSpeakerOutput('');
                assert.strictEqual(spkEmpty.ok, false);
                assert.strictEqual(spkEmpty.isExternal, false);

                // parseReadOutput detects earc/arc ON even when SpeakerSelection=0 (Q-Symphony / laggy vconf)
                var readEarcSpk0 = tvSoundLib.parseReadOutput(
                    'SPK|file/private/sound/feature/SpeakerSelection, value = 0 (Int32)\n' +
                    'EARC|  : values=on\nARC|  : values=off\n' +
                    'SM|ui 1 0\nAV|ui 0 0\nAI|ii 0 0\nCHK_SM|i 1\nCHK_AV|ui 1 1\n'
                );
                assert.strictEqual(readEarcSpk0.ok, true);
                assert.strictEqual(readEarcSpk0.earcOn, true);
                assert.strictEqual(readEarcSpk0.isTvSpeaker, false, 'earc=on must classify as external even if SpeakerSelection=0');
                var cardEarcSpk0 = tvSoundLib.buildIdleTvCard(readEarcSpk0);
                assert.strictEqual(cardEarcSpk0.choosable, false);
                assert.strictEqual(cardEarcSpk0.note, 'External audio');

                var extIpcCalls = [];
                var extFail500 = false;
                var extOpenPausedUnprobed = false;
                var extHealthAlsa = null;
                var extHealthSession = null;
                var extSession = {
                    ok: true,
                    sessionId: 'earc-s1',
                    state: 'PLAYING',
                    track: { codecName: 'truehd', codecFamily: 'truehd', channels: 8, sampleRate: 48000 },
                    outputFormat: { sampleRate: 48000, bitDepth: 24, channels: 8, mode: 'auto-mch' },
                    earcActive: true,
                    arcActive: false,
                    speakerSelection: 2,
                    externalAudioActive: true,
                    standaloneTvSpeakers: false,
                    earcDspMode: 'bit-exact',
                    gainTrimDb: 6,
                    dialogBoostDb: 0,
                    nightMode: 'off',
                    effectiveGainDb: 0,
                    effectiveDialogBoostDb: 0,
                    effectiveNightMode: 'off',
                    bitExactActive: true
                };
                function recomputeExtSessionDsp() {
                    var ext = Boolean(extSession.earcActive || extSession.arcActive || extSession.externalAudioActive || extSession.speakerSelection > 0);
                    if (ext && extSession.earcDspMode === 'bit-exact') {
                        extSession.effectiveGainDb = 0;
                        extSession.effectiveDialogBoostDb = 0;
                        extSession.effectiveNightMode = 'off';
                        extSession.bitExactActive = true;
                    } else if (ext && extSession.earcDspMode === 'keep-dsp') {
                        extSession.effectiveGainDb = 0;
                        extSession.effectiveDialogBoostDb = extSession.dialogBoostDb;
                        extSession.effectiveNightMode = extSession.nightMode;
                        extSession.bitExactActive = extSession.dialogBoostDb === 0 && extSession.nightMode === 'off';
                    } else {
                        extSession.effectiveGainDb = extSession.gainTrimDb <= -10 ? 0 : Math.max(0, 8 + extSession.gainTrimDb);
                        extSession.effectiveDialogBoostDb = extSession.dialogBoostDb;
                        extSession.effectiveNightMode = extSession.nightMode;
                        extSession.bitExactActive = extSession.effectiveGainDb === 0 && extSession.dialogBoostDb === 0 && extSession.nightMode === 'off';
                    }
                }
                var extIpcSrv = http.createServer(function (req, res) {
                    var chunks = [];
                    req.on('data', function (c) { chunks.push(c); });
                    req.on('end', function () {
                        var body = chunks.length ? JSON.parse(Buffer.concat(chunks).toString('utf8')) : {};
                        extIpcCalls.push({ method: req.method, url: req.url, body: body });
                        if (req.url === '/internal/health') {
                            res.writeHead(200, { 'Content-Type': 'application/json' });
                            res.end(JSON.stringify({
                                ok: true,
                                alsa: extHealthAlsa,
                                activeSession: extHealthSession !== null ? extHealthSession : extSession
                            }));
                            return;
                        }
                        if (req.url === '/internal/session/open') {
                            if (extOpenPausedUnprobed) {
                                res.writeHead(200, { 'Content-Type': 'application/json' });
                                res.end(JSON.stringify({
                                    ok: true,
                                    sessionId: 'earc-unprobed-1',
                                    state: 'PAUSED',
                                    track: { codecName: 'truehd', codecFamily: 'truehd', channels: 8, sampleRate: 48000 },
                                    outputFormat: { sampleRate: 48000, bitDepth: 24, channels: 8, mode: 'auto-mch' },
                                    earcActive: false,
                                    arcActive: false,
                                    speakerSelection: -1,
                                    externalAudioActive: false,
                                    standaloneTvSpeakers: false,
                                    earcDspMode: 'bit-exact',
                                    gainTrimDb: 6,
                                    dialogBoostDb: 0,
                                    nightMode: 'off',
                                    bitExactActive: false
                                }));
                                return;
                            }
                            if (body.earcDspMode) extSession.earcDspMode = body.earcDspMode;
                            if (typeof body.dialogBoostDb === 'number') extSession.dialogBoostDb = body.dialogBoostDb;
                            if (body.nightMode) extSession.nightMode = body.nightMode;
                            if (body.outputMode) extSession.outputFormat.mode = body.outputMode;
                            recomputeExtSessionDsp();
                            res.writeHead(200, { 'Content-Type': 'application/json' });
                            res.end(JSON.stringify(extSession));
                            return;
                        }
                        if (req.url === '/internal/session/config') {
                            if (extFail500) {
                                res.writeHead(500, { 'Content-Type': 'application/json' });
                                res.end(JSON.stringify({ ok: false, error: 'eARC DSP apply failed' }));
                                return;
                            }
                            if (body.earcDspMode) extSession.earcDspMode = body.earcDspMode;
                            if (typeof body.gainTrimDb === 'number') extSession.gainTrimDb = body.gainTrimDb;
                            if (typeof body.dialogBoostDb === 'number') extSession.dialogBoostDb = body.dialogBoostDb;
                            if (body.nightMode) extSession.nightMode = body.nightMode;
                            if (body.outputMode) extSession.outputFormat.mode = body.outputMode;
                            recomputeExtSessionDsp();
                            res.writeHead(200, { 'Content-Type': 'application/json' });
                            res.end(JSON.stringify(extSession));
                            return;
                        }
                        res.writeHead(200, { 'Content-Type': 'application/json' });
                        res.end(JSON.stringify({ ok: true }));
                    });
                });
                return new Promise(function (resolve) {
                    extIpcSrv.listen(0, '127.0.0.1', function () { resolve(extIpcSrv.address().port); });
                }).then(function (extIpcPort) {
                    var pSrv = http.createServer();
                    return new Promise(function (resolve) {
                        pSrv.listen(0, '127.0.0.1', function () {
                            var hp = pSrv.address().port;
                            pSrv.close(function () { resolve({ ipcPort: extIpcPort, httpPort: hp }); });
                        });
                    });
                }).then(function (ports) {
                    tvSoundLib.clearCache();
                    var hwSpk = 2;
                    var hwEarc = 'on';
                    var hwArc = 'off';
                    var extVis = [];
                    var speakerPollCount = 0;
                    var extCfg = { port: ports.httpPort, enabled: true, proxy: 'loopback', smartCardMode: true, gainTrimDb: 6 };
                    var extPlugin = createPlugin({
                        dir: path.join(tmpDir, 'ext-audio-card'),
                        ipcPort: ports.ipcPort,
                        speakerPollMs: 40,
                        setCardVisible: function (v) { extVis.push(Boolean(v)); },
                        config: {
                            get: function () { return extCfg; },
                            set: function (v) { extCfg = v; }
                        },
                        execute: function (cmd) {
                            if (cmd.indexOf('SpeakerSelection') >= 0 && cmd.indexOf('CHK_SM') >= 0) {
                                return Promise.resolve({
                                    exit_code: 0,
                                    stdout: 'SPK|file/private/sound/feature/SpeakerSelection, value = ' + hwSpk + ' (Int32)\n' +
                                        'EARC|  : values=' + hwEarc + '\n' +
                                        'ARC|  : values=' + hwArc + '\n' +
                                        'SM|ui 1 0\nAV|ui 0 0\nAI|ii 0 0\nCHK_SM|i 1\nCHK_AV|ui 1 1\n',
                                    stderr: ''
                                });
                            }
                            if (cmd.indexOf('EARC|') >= 0 && cmd.indexOf('SpeakerSelection') >= 0) {
                                speakerPollCount++;
                                return Promise.resolve({
                                    exit_code: 0,
                                    stdout: 'SPK|file/private/sound/feature/SpeakerSelection, value = ' + hwSpk + ' (Int32)\n' +
                                        'EARC|  : values=' + hwEarc + '\n' +
                                        'ARC|  : values=' + hwArc + '\n',
                                    stderr: ''
                                });
                            }
                            if (cmd.indexOf('===ALSA_SEP===') >= 0) {
                                return Promise.resolve({
                                    exit_code: 0,
                                    stdout: ': values=12===ALSA_SEP===: values=on===ALSA_SEP===: values=0===ALSA_SEP===: values=' + hwEarc + '===ALSA_SEP===: values=' + hwArc + '===ALSA_SEP===: values=3===ALSA_SEP===: values=off',
                                    stderr: ''
                                });
                            }
                            return Promise.resolve({ exit_code: 0, stdout: JSON.stringify({ ok: true, supported: true }), stderr: '' });
                        }
                    });
                    return extPlugin.start().then(function () {
                        // Boot on eARC soundbar with smartCardMode=true -> hides idle card via setCardVisible(false)!
                        assert.strictEqual(extVis[extVis.length - 1], false, 'idle boot on eARC soundbar must hide card even with smartCardMode=true');
                        // Switch idle TV output to standalone TV speakers -> lightweight poll detects change & shows card!
                        hwSpk = 0;
                        hwEarc = 'off';
                        hwArc = 'off';
                        return new Promise(function (resolve) { setTimeout(resolve, 90); });
                    }).then(function () {
                        assert.strictEqual(extVis[extVis.length - 1], true, 'switching idle output to TV speakers must re-show card automatically');
                        tvSoundLib.clearCache();
                        return Promise.resolve(extPlugin.card());
                    }).then(function (cTvIdle) {
                        assertValidVetroCard(cTvIdle, 'Idle switched back to TV speakers');
                        assert.strictEqual(cTvIdle.note, 'TV speakers');
                        assert.strictEqual(cTvIdle.rows.length, 3);

                        // Switch idle output to Optical soundbar (SpeakerSelection=1, earc=off, arc=off) -> hides card!
                        hwSpk = 1;
                        return new Promise(function (resolve) { setTimeout(resolve, 90); });
                    }).then(function () {
                        assert.strictEqual(extVis[extVis.length - 1], false, 'switching idle output to Optical/BT (SpeakerSelection=1) must hide card');

                        // Regression: SpeakerSelection=0 while earc=on -> card() MUST NOT falsely un-hide the card!
                        hwSpk = 0;
                        hwEarc = 'on';
                        hwArc = 'off';
                        tvSoundLib.clearCache();
                        return Promise.resolve(extPlugin.card());
                    }).then(function (cSpk0Earc) {
                        assert.strictEqual(cSpk0Earc.choosable, false);
                        assert.strictEqual(cSpk0Earc.note, 'External audio');
                        assert.strictEqual(extVis[extVis.length - 1], false, 'card() with SpeakerSelection=0 + earc=on must keep card hidden');

                        // Regression: Real C# Open(paused:true) snapshot (earcActive:false, speakerSelection:-1, standaloneTvSpeakers:false)
                        // while idleAudioState knows eARC -> card() MUST still show 5-row soundbar card,
                        // and stopping before Play() MUST NOT flash setCardVisible(true)!
                        hwSpk = 2;
                        hwEarc = 'on';
                        extOpenPausedUnprobed = true;
                        return httpJson(ports.httpPort, 'POST', '/session/open', { url: 'http://127.0.0.1/truehd71.mkv', paused: true });
                    }).then(function (openUnprobed) {
                        assert.strictEqual(openUnprobed.status, 200);
                        extOpenPausedUnprobed = false;
                        var cPrePlay = extPlugin.card();
                        assertValidVetroCard(cPrePlay, 'eARC pre-play unprobed Open(paused:true)');
                        assert.deepStrictEqual(
                            cPrePlay.rows.map(function (r) { return r.id; }),
                            ['preset-bit-exact', 'preset-cinema', 'preset-night', 'dialog-extra', 'output-mode'],
                            'unprobed Open(paused:true) on eARC must fall back to idleAudioState and show soundbar card'
                        );
                        var visLenBeforeCancel = extVis.length;
                        return httpJson(ports.httpPort, 'POST', '/session/stop', { sessionId: 'earc-unprobed-1' }).then(function () {
                            var added = extVis.slice(visLenBeforeCancel);
                            assert.strictEqual(extVis[extVis.length - 1], false, 'cancelling pre-play eARC session must keep card hidden');
                            assert.strictEqual(added.indexOf(true), -1, 'cancelling pre-play eARC session must never flash card visible');
                        });
                    }).then(function () {
                        // Switch back to eARC soundbar & start active lossless playback -> card becomes visible with 5 soundbar rows!
                        hwSpk = 2;
                        hwEarc = 'on';
                        return httpJson(ports.httpPort, 'POST', '/session/open', { url: 'http://127.0.0.1/truehd71.mkv' });
                    }).then(function (openRes) {
                        assert.strictEqual(openRes.status, 200);
                        assert.strictEqual(extVis[extVis.length - 1], true, 'starting playback on eARC soundbar must show card');
                        var c0 = extPlugin.card();
                        assertValidVetroCard(c0, 'eARC active Bit-Exact');
                        assert.deepStrictEqual(
                            c0.rows.map(function (r) { return r.id; }),
                            ['preset-bit-exact', 'preset-cinema', 'preset-night', 'dialog-extra', 'output-mode']
                        );
                        assert.strictEqual(c0.rows[0].ticked, true, 'Bit-Exact ticked by default on eARC');
                        assert.strictEqual(c0.rows[3].value, 'Off');
                        assert.strictEqual(c0.rows[3].ticked, false);
                        assert.strictEqual(c0.rows[4].label, 'Output');
                        assert.strictEqual(c0.rows[4].value, 'MCH');
                        assert.strictEqual(c0.rows[4].ticked, false);
                        assert.strictEqual(c0.note, 'eARC Bit-Exact');

                        // Toggle Extra Dialog +3 dB ON from Bit-Exact -> switches earcDspMode='keep-dsp', nightMode='off', dialogBoostDb=3 (clean speech-only lift)
                        return simulateVetroOk(extPlugin, 'dialog-extra');
                    }).then(function (r) {
                        assert.strictEqual(r.ok, true);
                        var ipc = extIpcCalls[extIpcCalls.length - 1];
                        assert.strictEqual(ipc.url, '/internal/session/config');
                        assert.strictEqual(ipc.body.earcDspMode, 'keep-dsp');
                        assert.strictEqual(ipc.body.dialogBoostDb, 3);
                        assert.strictEqual(ipc.body.nightMode, 'off');
                        assert.strictEqual(ipc.body.gainTrimDb, undefined, 'eARC speech lift must NOT touch TV gainTrimDb');
                        assert.strictEqual(extCfg.gainTrimDb, 6, 'TV speaker gainTrimDb preserved untouched');
                        var c1 = extPlugin.card();
                        assertValidVetroCard(c1, 'eARC speech-only lift');
                        assert.strictEqual(c1.rows.some(function (row) { return row.ticked; }), false, 'speech-only lift ticks no preset so Bit-Exact/Cinema/Night are all selectable');
                        assert.strictEqual(c1.rows[3].value, 'On');
                        assert.strictEqual(c1.note, 'TrueHD 7.1', 'bypassed TV +6dB trim must not appear in eARC note');

                        // Toggle Extra Dialog +3 dB OFF from speech-only lift -> returns cleanly to Bit-Exact!
                        return simulateVetroOk(extPlugin, 'dialog-extra');
                    }).then(function (r) {
                        assert.strictEqual(r.ok, true);
                        var ipc = extIpcCalls[extIpcCalls.length - 1];
                        assert.strictEqual(ipc.body.earcDspMode, 'bit-exact');
                        assert.strictEqual(ipc.body.dialogBoostDb, 0);
                        assert.strictEqual(ipc.body.nightMode, 'off');
                        var c2 = extPlugin.card();
                        assertValidVetroCard(c2, 'eARC returned to Bit-Exact');
                        assert.strictEqual(c2.rows[0].ticked, true);
                        assert.strictEqual(c2.rows[3].value, 'Off');
                        assert.strictEqual(c2.note, 'eARC Bit-Exact');

                        // Turn Extra Dialog ON, then select Cinema -> switches earcDspMode='keep-dsp', nightMode='light', dialogBoostDb=6!
                        return simulateVetroOk(extPlugin, 'dialog-extra').then(function () {
                            return simulateVetroOk(extPlugin, 'preset-cinema');
                        });
                    }).then(function (r) {
                        assert.strictEqual(r.ok, true);
                        var ipc = extIpcCalls[extIpcCalls.length - 1];
                        assert.strictEqual(ipc.body.earcDspMode, 'keep-dsp');
                        assert.strictEqual(ipc.body.nightMode, 'light');
                        assert.strictEqual(ipc.body.dialogBoostDb, 6);
                        var c3 = extPlugin.card();
                        assertValidVetroCard(c3, 'eARC Cinema + Extra Dialog');
                        assert.strictEqual(c3.rows[1].ticked, true);
                        assert.strictEqual(c3.rows[3].value, 'On');

                        // Select Night while Extra Dialog ON -> earcDspMode='keep-dsp', nightMode='strong', dialogBoostDb=6
                        return simulateVetroOk(extPlugin, 'preset-night');
                    }).then(function (r) {
                        assert.strictEqual(r.ok, true);
                        var ipc = extIpcCalls[extIpcCalls.length - 1];
                        assert.strictEqual(ipc.body.earcDspMode, 'keep-dsp');
                        assert.strictEqual(ipc.body.nightMode, 'strong');
                        assert.strictEqual(ipc.body.dialogBoostDb, 6);
                        var c4 = extPlugin.card();
                        assertValidVetroCard(c4, 'eARC Night + Extra Dialog');
                        assert.strictEqual(c4.rows[2].ticked, true);
                        assert.strictEqual(c4.rows[3].value, 'On');

                        // Toggle Extra Dialog OFF in Night -> dialogBoostDb 6 -> 3 while keeping earcDspMode='keep-dsp'
                        return simulateVetroOk(extPlugin, 'dialog-extra');
                    }).then(function (r) {
                        assert.strictEqual(r.ok, true);
                        var ipc = extIpcCalls[extIpcCalls.length - 1];
                        assert.strictEqual(ipc.body.earcDspMode, 'keep-dsp');
                        assert.strictEqual(ipc.body.dialogBoostDb, 3);
                        var c5 = extPlugin.card();
                        assert.strictEqual(c5.rows[2].ticked, true);
                        assert.strictEqual(c5.rows[3].value, 'Off');

                        // Click Bit-Exact -> earcDspMode='bit-exact', dialogBoostDb=0, nightMode='off'
                        return simulateVetroOk(extPlugin, 'preset-bit-exact');
                    }).then(function (r) {
                        assert.strictEqual(r.ok, true);
                        var ipc = extIpcCalls[extIpcCalls.length - 1];
                        assert.strictEqual(ipc.body.earcDspMode, 'bit-exact');
                        assert.strictEqual(ipc.body.dialogBoostDb, 0);
                        assert.strictEqual(ipc.body.nightMode, 'off');
                        assert.strictEqual(extPlugin.card().rows[0].ticked, true);

                        // Click Cinema directly from Bit-Exact -> earcDspMode='keep-dsp', nightMode='light', dialogBoostDb=3 (not 6!)
                        return simulateVetroOk(extPlugin, 'preset-cinema');
                    }).then(function (r) {
                        assert.strictEqual(r.ok, true);
                        var ipc = extIpcCalls[extIpcCalls.length - 1];
                        assert.strictEqual(ipc.body.earcDspMode, 'keep-dsp');
                        assert.strictEqual(ipc.body.nightMode, 'light');
                        assert.strictEqual(ipc.body.dialogBoostDb, 3);
                        assert.strictEqual(extPlugin.card().rows[1].ticked, true);
                        assert.strictEqual(extPlugin.card().rows[3].value, 'Off');

                        // Output toggle: MCH -> Stereo -> MCH over live IPC
                        return simulateVetroOk(extPlugin, 'output-mode');
                    }).then(function (r) {
                        assert.strictEqual(r.ok, true);
                        var ipc = extIpcCalls[extIpcCalls.length - 1];
                        assert.strictEqual(ipc.body.outputMode, 'stereo-downmix');
                        var cSt = extPlugin.card();
                        assertValidVetroCard(cSt, 'eARC Output Stereo');
                        assert.strictEqual(cSt.rows[4].value, 'Stereo');
                        assert.strictEqual(cSt.rows[4].ticked, false);

                        // Daemon 500 error on output-mode must not commit unapplied mode
                        extFail500 = true;
                        return simulateVetroOk(extPlugin, 'output-mode');
                    }).then(function (rErr) {
                        assert.strictEqual(rErr.ok, false);
                        assert.strictEqual(extCfg.outputMode, 'stereo-downmix');
                        extFail500 = false;
                        return simulateVetroOk(extPlugin, 'output-mode');
                    }).then(function (rBack) {
                        assert.strictEqual(rBack.ok, true);
                        assert.strictEqual(extIpcCalls[extIpcCalls.length - 1].body.outputMode, 'auto-mch');
                        assert.strictEqual(extPlugin.card().rows[4].value, 'MCH');

                        // ARC session (earcActive=false, arcActive=true) also uses soundbar card & shows 'ARC Bit-Exact'
                        extSession.earcActive = false;
                        extSession.arcActive = true;
                        extSession.speakerSelection = 2;
                        extSession.externalAudioActive = true;
                        return simulateVetroOk(extPlugin, 'preset-bit-exact');
                    }).then(function () {
                        var cArc = extPlugin.card();
                        assertValidVetroCard(cArc, 'ARC Bit-Exact');
                        assert.deepStrictEqual(
                            cArc.rows.map(function (r) { return r.id; }),
                            ['preset-bit-exact', 'preset-cinema', 'preset-night', 'dialog-extra', 'output-mode']
                        );
                        assert.strictEqual(cArc.note, 'ARC Bit-Exact');

                        // Optical / BT session (earcActive=false, arcActive=false, speakerSelection=1) also uses soundbar card
                        extSession.arcActive = false;
                        extSession.speakerSelection = 1;
                        extSession.externalAudioActive = true;
                        return simulateVetroOk(extPlugin, 'preset-cinema');
                    }).then(function () {
                        var cOpt = extPlugin.card();
                        assertValidVetroCard(cOpt, 'Optical Cinema');
                        assert.strictEqual(cOpt.rows[4].id, 'output-mode');
                        assert.strictEqual(cOpt.rows[1].ticked, true);
                        assert.strictEqual(cOpt.note, 'TrueHD 7.1', 'Optical soundbar bypasses TV +6dB gainTrimDb in note');

                        // Standalone TV speakers session (earcActive=false, arcActive=false, speakerSelection=0, standaloneTvSpeakers=true) uses classic 5-row TV card!
                        extSession.speakerSelection = 0;
                        extSession.externalAudioActive = false;
                        extSession.standaloneTvSpeakers = true;
                        return postPluginRoute(extPlugin, 'config', { earcDspMode: 'bit-exact' });
                    }).then(function () {
                        var cTvPlay = extPlugin.card();
                        assertValidVetroCard(cTvPlay, 'Standalone TV speaker playback');
                        assert.deepStrictEqual(
                            cTvPlay.rows.map(function (r) { return r.id; }),
                            ['preset-standard', 'preset-cinema', 'preset-night', 'preset-bit-exact', 'dialog-extra']
                        );

                        // Restore eARC session and stop -> immediately hides card (zero flash of empty External audio card!)
                        extSession.earcActive = true;
                        extSession.speakerSelection = 2;
                        extSession.externalAudioActive = true;
                        extSession.standaloneTvSpeakers = false;
                        return postPluginRoute(extPlugin, 'config', { earcDspMode: 'bit-exact' });
                    }).then(function () {
                        return httpJson(ports.httpPort, 'POST', '/session/stop', { sessionId: 'earc-s1' });
                    }).then(function () {
                        assert.strictEqual(extVis[extVis.length - 1], false, 'stopping playback on eARC soundbar must immediately hide idle card');
                        // Regression: Warm daemon stays running while user switches idle output to TV speakers;
                        // GET /api/status receives stale /internal/health cached ALSA (earc=on, speakerSelection=2)
                        // and MUST NOT overwrite fresh idle TV-speaker state or re-hide the card!
                        hwSpk = 0;
                        hwEarc = 'off';
                        hwArc = 'off';
                        extHealthSession = false;
                        extHealthAlsa = {
                            routeActive: false,
                            sourceSelect: 'disconnected',
                            mainOutMute: 'on',
                            disconnect: '0',
                            earcEnabled: 'on',
                            arcEnabled: 'off',
                            speakerSelection: 2,
                            externalAudioActive: true
                        };
                        return new Promise(function (resolve) { setTimeout(resolve, 90); });
                    }).then(function () {
                        assert.strictEqual(extVis[extVis.length - 1], true, 'idle poll detected switch back to TV speakers');
                        return new Promise(function (resolve) {
                            var sc = 200;
                            var fakeRes = {
                                headersSent: false,
                                writeHead: function (code) { sc = code; },
                                end: function (txt) { resolve({ status: sc, body: JSON.parse(txt) }); }
                            };
                            extPlugin.route({ method: 'GET' }, fakeRes, 'status');
                        });
                    }).then(function (stRes) {
                        assert.strictEqual(stRes.status, 200);
                        assert.strictEqual(extVis[extVis.length - 1], true, 'stale warm-daemon /internal/health ALSA cache must not re-hide TV speakers card on /api/status');
                        extHealthAlsa = null;
                        extHealthSession = null;
                        return extPlugin.stop();
                    }).then(function () {
                        var pollsAtStop = speakerPollCount;
                        return new Promise(function (resolve) { setTimeout(resolve, 90); }).then(function () {
                            assert.strictEqual(speakerPollCount, pollsAtStop, 'stop() must clear idle speaker poll timer cleanly');
                        });
                    }).then(function () {
                        // Older Vetro without setCardVisible: zero background speaker polls & clean External audio fallback
                        var legacyExecs = [];
                        var legacyPortSrv = http.createServer();
                        return new Promise(function (resolve) {
                            legacyPortSrv.listen(0, '127.0.0.1', function () {
                                var lp = legacyPortSrv.address().port;
                                legacyPortSrv.close(function () { resolve(lp); });
                            });
                        }).then(function (legacyPort) {
                            var legacyPlugin = createPlugin({
                                dir: path.join(tmpDir, 'legacy-vetro'),
                                speakerPollMs: 25,
                                config: {
                                    get: function () { return { port: legacyPort, enabled: true, proxy: 'loopback', smartCardMode: true }; },
                                    set: function () {}
                                },
                                execute: function (cmd) {
                                    legacyExecs.push(cmd);
                                    if (cmd.indexOf('SpeakerSelection') >= 0 && cmd.indexOf('CHK_SM') >= 0) {
                                        return Promise.resolve({
                                            exit_code: 0,
                                            stdout: 'SPK|file/private/sound/feature/SpeakerSelection, value = 2 (Int32)\nSM|ui 1 0\nAV|ui 0 0\nAI|ii 0 0\nCHK_SM|i 1\nCHK_AV|ui 1 1\n',
                                            stderr: ''
                                        });
                                    }
                                    return Promise.resolve({ exit_code: 0, stdout: JSON.stringify({ ok: true, supported: true }), stderr: '' });
                                }
                            });
                            return legacyPlugin.start().then(function () {
                                assert.strictEqual(legacyPlugin.status().supportsCardVisibility, false);
                                var execsAfterStart = legacyExecs.length;
                                return new Promise(function (resolve) { setTimeout(resolve, 75); }).then(function () {
                                    assert.strictEqual(legacyExecs.length, execsAfterStart, 'older Vetro without setCardVisible must not run background speaker polls');
                                    tvSoundLib.clearCache();
                                    return Promise.resolve(legacyPlugin.card());
                                });
                            }).then(function (cLeg) {
                                assert.strictEqual(cLeg.choosable, false);
                                assert.strictEqual(cLeg.rows.length, 0);
                                assert.strictEqual(cLeg.note, 'External audio');
                                return legacyPlugin.stop();
                            });
                        });
                    }).then(function () {
                        return new Promise(function (resolve) { extIpcSrv.close(resolve); });
                    });
                });
            });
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
                var bootRootReady = false;
                var bootVis = [];
                var bootPlugin = createPlugin({
                    dir: path.join(tmpDir, 'boot-retry'),
                    platformRetryDelays: [25, 25],
                    speakerPollMs: 60000,
                    setCardVisible: function (v) { bootVis.push(Boolean(v)); },
                    config: {
                        get: function () { return { port: freePort2, enabled: true, smartCardMode: true }; },
                        set: function () {}
                    },
                    execute: function (cmd) {
                        if (cmd.indexOf('EARC|') >= 0 && cmd.indexOf('SpeakerSelection') >= 0) {
                            if (!bootRootReady) return Promise.reject(new Error('no root agent connected'));
                            return Promise.resolve({
                                exit_code: 0,
                                stdout: 'SPK|file/private/sound/feature/SpeakerSelection, value = 2 (Int32)\nEARC|  : values=on\nARC|  : values=off\n',
                                stderr: ''
                            });
                        }
                        bootAttempts++;
                        if (bootAttempts === 1) {
                            return Promise.reject(new Error('no root agent connected'));
                        }
                        bootRootReady = true;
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
                    assert.strictEqual(bootVis[bootVis.length - 1], false, 'root-agent recovery must immediately hide idle eARC card without waiting for 60s poll');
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
                // 9. Watchdog expiry must use DEC1-guarded restore (never blindly mute DEC0)
                //    and /session/seek must touch watchdog immediately on arrival before slow IPC finishes
                var wdExecs = [];
                var wdLogs = [];
                var wdDaemon = daemonLib.createDaemonManager({
                    ctx: {
                        dir: path.join(tmpDir, 'wd-test'),
                        execute: function (cmd) {
                            wdExecs.push(cmd);
                            return Promise.resolve({ exit_code: 0, stdout: '', stderr: '' });
                        }
                    },
                    log: function (m) { wdLogs.push(m); },
                    watchdogMs: 60,
                    watchdogCheckMs: 15
                });
                wdDaemon.armWatchdog({ sessionId: 'wd-1' });
                return new Promise(function (resolve) { setTimeout(resolve, 110); }).then(function () {
                    assert.ok(wdLogs.some(function (m) { return m.indexOf('Node watchdog expired') >= 0; }), 'watchdog should log expiry');
                    var restoreCmd = wdExecs.find(function (c) { return c.indexOf('main out source disconnect') >= 0; });
                    assert.strictEqual(restoreCmd, alsaLib.restoreIfDec1Command(), 'watchdog expiry must guard restore on DEC1 active (never blindly mute DEC0)');
                    assert.strictEqual(wdDaemon.getState().activeSession, null, 'watchdog expiry clears active session');
                });
            }).then(function () {
                var probeSrv4 = http.createServer();
                return new Promise(function (resolve) {
                    probeSrv4.listen(0, '127.0.0.1', function () {
                        var p4 = probeSrv4.address().port;
                        probeSrv4.close(function () { resolve(p4); });
                    });
                });
            }).then(function (pSeek) {
                var touchCount = 0;
                var resolveSeek = null;
                var forwardedSeekStarts = [];
                var seekStartMissingSession = false;
                var slowServer = httpApiLib.createHttpServer({
                    host: '127.0.0.1',
                    port: pSeek,
                    allow: function () { return true; },
                    allowHost: function () { return true; },
                    daemon: {
                        getState: function () { return { daemonRunning: true, platformReport: { supported: true }, activeSession: { sessionId: 's1' } }; },
                        touchWatchdog: function () { touchCount++; },
                        requestIfRunning: function (method, p, body) {
                            if (p === '/internal/session/seek-start') {
                                forwardedSeekStarts.push({ method: method, path: p, body: body });
                                if (seekStartMissingSession) {
                                    return Promise.resolve({ status: 404, body: { ok: false, error: 'No matching session' } });
                                }
                                return Promise.resolve({ status: 200, body: { ok: true, sessionId: body && body.sessionId } });
                            }
                            return new Promise(function (resolve) {
                                resolveSeek = function () { resolve({ status: 200, body: { ok: true, sessionId: 's1' } }); };
                            });
                        }
                    }
                });
                return slowServer.listen().then(function () {
                    var reqP = httpJson(pSeek, 'POST', '/session/seek', { sessionId: 's1', positionMs: 50000 });
                    return new Promise(function (resolve) { setTimeout(resolve, 30); }).then(function () {
                        assert.strictEqual(touchCount, 1, '/session/seek must touch watchdog on arrival while slow seek is still in flight');
                        resolveSeek();
                        return reqP;
                    }).then(function (r) {
                        assert.strictEqual(r.status, 200);
                        assert.strictEqual(touchCount, 2, '/session/seek touches watchdog again on completion');
                        return httpJson(pSeek, 'POST', '/session/seek-start', { sessionId: 's1', targetMs: 120000 });
                    }).then(function (rStart1) {
                        assert.strictEqual(rStart1.status, 200);
                        assert.strictEqual(rStart1.body.ok, true);
                        assert.strictEqual(touchCount, 4, '/session/seek-start touches watchdog on arrival and completion');
                        assert.strictEqual(forwardedSeekStarts[0].path, '/internal/session/seek-start');
                        assert.strictEqual(forwardedSeekStarts[0].body.targetMs, 120000);
                        return httpJson(pSeek, 'POST', '/session/seek-start', { sessionId: 's1' });
                    }).then(function (rStart2) {
                        assert.strictEqual(rStart2.status, 200);
                        assert.strictEqual(forwardedSeekStarts[1].body.targetMs, undefined);
                        seekStartMissingSession = true;
                        return httpJson(pSeek, 'POST', '/session/seek-start', { sessionId: 'missing', targetMs: 5000 });
                    }).then(function (rMissing) {
                        assert.strictEqual(rMissing.status, 404);
                        assert.strictEqual(rMissing.body.error, 'No matching session');
                        return slowServer.close();
                    });
                });
            }).then(function () {
                // 10. Verify ui.js DOM interactions (presets, Dialog +3 dB, -10 dB non-Bit-Exact, formDirty isolation, error recovery)
                function flushTicks() {
                    return new Promise(function (resolve) { setTimeout(resolve, 15); });
                }
                return flushTicks().then(function () {
                    assert.strictEqual(uiElements.p_standard.className, 'pbtn on', 'ui.js highlights Standard initially');
                    assert.strictEqual(uiElements.p_standard.getAttribute('aria-pressed'), 'true');
                    assert.strictEqual(uiElements.p_dialog_extra.textContent, 'Extra Dialog +3 dB: Off');
                    assert.strictEqual(uiElements.tvDspGuard.value, 'full');
                    assert.strictEqual(uiElements.smartCardMode.checked, true);

                    // Click Extra Dialog +3 dB -> Standard stays active, speech toggle turns amber On, gainTrimDb stays 0
                    uiElements.p_dialog_extra.onclick();
                    return flushTicks();
                }).then(function () {
                    assert.strictEqual(uiServerCfg.gainTrimDb, 0);
                    assert.strictEqual(uiServerCfg.dialogBoostDb, 3);
                    assert.strictEqual(uiElements.p_standard.className, 'pbtn on');
                    assert.strictEqual(uiElements.p_dialog_extra.className, 'pbtn boost on');
                    assert.strictEqual(uiElements.p_dialog_extra.textContent, 'Extra Dialog +3 dB: On');

                    // Edit A/V Offset mid-typing (oninput), then click Cinema -> preserves Extra Dialog +3 dB extra (+6 dB), A/V Offset NOT wiped!
                    uiElements.avOffsetMs.value = '-50';
                    uiElements.avOffsetMs.oninput();
                    uiElements.p_cinema.onclick();
                    return flushTicks();
                }).then(function () {
                    assert.strictEqual(uiServerCfg.dialogBoostDb, 6, 'Cinema preserves Extra Dialog +3 dB extra (+6 dB total)');
                    assert.strictEqual(uiServerCfg.nightMode, 'light');
                    assert.strictEqual(uiServerCfg.gainTrimDb, 0);
                    assert.strictEqual(uiElements.p_cinema.className, 'pbtn on');
                    assert.strictEqual(uiElements.p_dialog_extra.className, 'pbtn boost on');
                    assert.strictEqual(uiElements.p_dialog_extra.textContent, 'Extra Dialog +3 dB: On');
                    assert.strictEqual(uiElements.avOffsetMs.value, '-50', 'preset click must not wipe unsaved A/V Offset input');

                    // Click Bit-Exact -> gainTrimDb=-10, clears dialog boost & nightMode, shows -10 dB (Bit-Exact)
                    uiElements.p_bitexact.onclick();
                    return flushTicks();
                }).then(function () {
                    assert.strictEqual(uiServerCfg.gainTrimDb, -10);
                    assert.strictEqual(uiServerCfg.dialogBoostDb, 0);
                    assert.strictEqual(uiServerCfg.nightMode, 'off');
                    assert.strictEqual(uiElements.p_bitexact.className, 'pbtn on');
                    assert.strictEqual(uiElements.gainTrimVal.textContent, '-10 dB (Bit-Exact)');
                    assert.strictEqual(uiElements.p_dialog_extra.textContent, 'Extra Dialog +3 dB: Off');

                    // Drag/set Dialog Boost +6 while gainTrimDb is -10 -> MUST say -10 dB (0 dB gain), NOT (Bit-Exact), and p_dialog_extra shows On
                    uiElements.dialogBoostDb.value = '6';
                    uiElements.dialogBoostDb.onchange();
                    return flushTicks();
                }).then(function () {
                    assert.strictEqual(uiElements.gainTrimVal.textContent, '-10 dB (0 dB gain)');
                    assert.strictEqual(uiElements.p_bitexact.className, 'pbtn');
                    assert.strictEqual(uiElements.p_dialog_extra.textContent, 'Extra Dialog +3 dB: On');

                    // tvDspGuard & smartCardMode apply live immediately
                    uiElements.tvDspGuard.value = 'keep-tone';
                    uiElements.tvDspGuard.onchange();
                    return flushTicks();
                }).then(function () {
                    assert.strictEqual(uiServerCfg.tvDspGuard, 'keep-tone');
                    uiElements.smartCardMode.checked = false;
                    uiElements.smartCardMode.onchange();
                    return flushTicks();
                }).then(function () {
                    assert.strictEqual(uiServerCfg.smartCardMode, false);

                    // Output Mode applies live immediately
                    uiElements.outputMode.value = 'stereo-downmix';
                    uiElements.outputMode.onchange();
                    return flushTicks();
                }).then(function () {
                    assert.strictEqual(uiServerCfg.outputMode, 'stereo-downmix');

                    // Network error on slider onchange recovers cleanly via poll() instead of leaving dspDirty stuck
                    uiElements.gainTrimDb.value = '9';
                    uiElements.gainTrimDb.oninput();
                    uiFailNextConfig = 'network';
                    uiElements.gainTrimDb.onchange();
                    return flushTicks();
                }).then(function () {
                    assert.strictEqual(uiElements.msg.className, 'err');
                    assert.strictEqual(uiElements.gainTrimDb.value, '-10', 'failed slider update must resync back to server state');

                    // Save commits formDirty (avOffsetMs) cleanly
                    uiElements.saveCfg.onclick();
                    return flushTicks();
                }).then(function () {
                    assert.strictEqual(uiServerCfg.avOffsetMs, -50);
                    assert.strictEqual(uiElements.dbgUrl.value, 'http://127.0.0.1:8099/plugins/audio-bridge/s/0123456789abcdef0123456789abcdef/api/debug/download');
                    uiElements.debugMode.checked = true;
                    uiElements.debugMode.onchange();
                    return flushTicks();
                }).then(function () {
                    assert.strictEqual(uiServerCfg.debugMode, true);
                    assert.ok(uiElements.debugBadge.className.indexOf('on') >= 0);
                    uiElements.dbgSetup.value = 'Q990D eARC';
                    uiElements.dbgSymptom.value = 'test';
                    uiElements.dbgExport.onclick();
                    return flushTicks();
                }).then(function () {
                    assert.ok(uiElements.dbgOut.value.indexOf('Mock Report') >= 0);
                    assert.ok(uiElements.dbgAnomalies.textContent.indexOf('TEST') >= 0);

                    // Active eARC session in ui.js: presets & Extra Dialog +3 dB switch earcDspMode consistently
                    uiServerCfg.gainTrimDb = 0;
                    uiServerCfg.dialogBoostDb = 0;
                    uiServerCfg.nightMode = 'off';
                    uiServerCfg.earcDspMode = 'bit-exact';
                    uiMockSession = {
                        sessionId: 'ui-earc-1',
                        state: 'PLAYING',
                        earcActive: true,
                        externalAudioActive: true,
                        bitExactActive: true,
                        effectiveGainDb: 0,
                        effectiveDialogBoostDb: 0,
                        effectiveNightMode: 'off',
                        track: { codecName: 'truehd', sampleRate: 48000, channels: 8 },
                        outputFormat: { sampleRate: 48000, bitDepth: 24, channels: 8, mode: 'auto-mch' }
                    };
                    uiElements.refresh.onclick();
                    return flushTicks();
                }).then(function () {
                    assert.strictEqual(uiElements.p_bitexact.className, 'pbtn on', 'ui.js highlights Bit-Exact during eARC bit-exact playback');
                    assert.strictEqual(uiElements.p_standard.style.display, 'none', 'ui.js hides TV-calibration Standard button during active eARC session');
                    assert.strictEqual(uiElements.p_dialog_extra.textContent, 'Extra Dialog +3 dB: Off');
                    uiElements.p_dialog_extra.onclick();
                    return flushTicks();
                }).then(function () {
                    assert.strictEqual(uiServerCfg.earcDspMode, 'keep-dsp', 'ui.js Extra Dialog +3 dB from eARC Bit-Exact switches earcDspMode=keep-dsp');
                    assert.strictEqual(uiServerCfg.dialogBoostDb, 3);
                    assert.strictEqual(uiServerCfg.nightMode, 'off');
                    assert.strictEqual(uiElements.p_dialog_extra.textContent, 'Extra Dialog +3 dB: On');
                    uiElements.p_cinema.onclick();
                    return flushTicks();
                }).then(function () {
                    assert.strictEqual(uiServerCfg.earcDspMode, 'keep-dsp');
                    assert.strictEqual(uiServerCfg.nightMode, 'light');
                    assert.strictEqual(uiServerCfg.dialogBoostDb, 6);
                    assert.strictEqual(uiElements.p_cinema.className, 'pbtn on');
                    // Regression: programmatic click on p_standard during eARC must not corrupt TV gainTrimDb
                    uiServerCfg.gainTrimDb = -10;
                    uiElements.gainTrimDb.value = '-10';
                    uiElements.p_standard.onclick();
                    return flushTicks();
                }).then(function () {
                    assert.strictEqual(uiServerCfg.earcDspMode, 'bit-exact');
                    assert.strictEqual(uiServerCfg.gainTrimDb, -10, 'ui.js Standard click during eARC must never corrupt TV gainTrimDb');
                    assert.strictEqual(uiElements.p_bitexact.className, 'pbtn on');
                    uiElements.p_cinema.onclick();
                    return flushTicks();
                }).then(function () {
                    uiElements.p_bitexact.onclick();
                    return flushTicks();
                }).then(function () {
                    assert.strictEqual(uiServerCfg.earcDspMode, 'bit-exact');
                    assert.strictEqual(uiServerCfg.dialogBoostDb, 0);
                    assert.strictEqual(uiServerCfg.nightMode, 'off');
                    assert.strictEqual(uiElements.p_bitexact.className, 'pbtn on');
                    uiMockSession = null;
                    uiElements.refresh.onclick();
                    return flushTicks();
                }).then(function () {
                    assert.strictEqual(uiElements.p_standard.style.display, '', 'ui.js restores Standard button once external session ends');
                    console.log('PASS [unit] ui.js DOM interaction, presets, dirty guards & error recovery');
                });
            }).then(function () {
                // 11. Full Debug & AI-Ready Log Export: redaction, anomaly detection, report bounds, routes & 0 MB idle guarantee
                var redUrl = debugExport.redactUrl('https://cdn.real-debrid.com/d/SECRET999/movie_4k_remux.mkv?apikey=ABC123&sig=XYZ');
                assert.ok(redUrl.indexOf('SECRET999') < 0 && redUrl.indexOf('ABC123') < 0 && redUrl.indexOf('real-debrid') < 0, 'redactUrl must mask host, path & token');
                assert.ok(redUrl.indexOf('.mkv') >= 0 && redUrl.indexOf('remote:') >= 0 && redUrl.indexOf('params=2') >= 0);

                var redSample = debugExport.redactText(
                    'url=https://torbox.app/dl/SECRET_PATH?token=TOPSECRET\n' +
                    'Authorization: Bearer MY_BEARER_SECRET\n' +
                    'Cookie: sid=COOKIE_SECRET\n' +
                    'tv=192.168.1.10 nas=10.0.0.5 corp=172.16.4.9 lo=127.0.0.1\n' +
                    'mac=aa:bb:cc:dd:ee:ff tok=/plugins/audio-bridge/s/0123456789abcdef0123456789abcdef/api/ui'
                );
                assert.ok(redSample.indexOf('SECRET_PATH') < 0 && redSample.indexOf('TOPSECRET') < 0);
                assert.ok(redSample.indexOf('MY_BEARER_SECRET') < 0 && redSample.indexOf('COOKIE_SECRET') < 0);
                assert.ok(redSample.indexOf('192.168.1.10') < 0 && redSample.indexOf('192.168.X.X') >= 0);
                assert.ok(redSample.indexOf('10.0.0.5') < 0 && redSample.indexOf('10.X.X.X') >= 0);
                assert.ok(redSample.indexOf('172.16.4.9') < 0 && redSample.indexOf('172.X.X.X') >= 0);
                assert.ok(redSample.indexOf('127.0.0.1') >= 0, 'loopback 127.0.0.1 must stay visible');
                assert.ok(redSample.indexOf('aa:bb:cc:dd:ee:ff') < 0 && redSample.indexOf('XX:XX:XX:XX:XX:XX') >= 0);
                assert.ok(redSample.indexOf('0123456789abcdef') < 0 && redSample.indexOf('/s/[REDACTED_TOKEN]/') >= 0);

                assert.strictEqual(debugExport.redactText('Samsung DTV based on RoseM SoC\x00'), 'Samsung DTV based on RoseM SoC', 'redactText must strip NUL bytes');
                var snapCmd = debugExport.buildSystemSnapshotCommand();
                var rosemCtrls = ['mch pcm output channel', 'main out source connect', 'dec1 out all lock state', 'connction main', 'dsp1 working state', 'mm out skip cnt', 'mm out repeat cnt'];
                for (var rcIdx = 0; rcIdx < rosemCtrls.length; rcIdx++) {
                    assert.ok(snapCmd.indexOf(rosemCtrls[rcIdx]) >= 0, 'buildSystemSnapshotCommand must query ' + rosemCtrls[rcIdx]);
                }
                var nulReport = debugExport.formatAiReport({ system: { parsed: { OS: 'RoseM SoC\x00\nTizen 9' } } });
                assert.strictEqual(nulReport.reportText.indexOf('\x00'), -1, 'formatAiReport must strip all NUL bytes');

                var sampleDmesg = '[1234.500000] [DRM-DP]dp_plane_set_clonezoom_on\n[1234.500000] FirstFeed ok\n[1234.505880] MCH PCM Renderer Start\n[1235.100000] UnderFlw!!!\n[1235.200000] AV_SYNC(UNLOCK)';
                var deltaMs = debugExport.extractFirstFeedToRendererMs(sampleDmesg);
                assert.strictEqual(deltaMs, 5.88);

                var triage = debugExport.analyzeAnomalies({
                    setup: 'Samsung Q990D eARC',
                    symptom: 'only stereo',
                    status: {
                        platformReport: { supported: true },
                        rejected403: 2,
                        lastAlsa: { earcEnabled: 'off' }
                    },
                    system: { parsed: { DMESG: sampleDmesg } },
                    shardEvents: [{ evt: 'watchdog_expired' }],
                    daemon: {
                        diskLastSession: {
                            status: { outputFormat: { mode: 'auto-mch' }, underruns: 3 },
                            alsa: { lastAfterActivate: { earcEnabled: 'on', spdifFormat: 'PCM' } },
                            liveSnapshots: [{
                                tag: 'T2_LIVE_PLAYING',
                                alsa: {
                                    rawSnapshot: "numid=37,iface=MIXER,name='main out mute'\n  : values=on\nnumid=20,iface=MIXER,name='spdif out format'\n  ; Item #3 'PCM'\n  ; Item #7 'MCH PCM'\n  : values=3\n"
                                }
                            }],
                            pcmPeaks: { channelsDb: [-144, -144, -144, -144, -144, -144, -144, -144] },
                            audioOut: { writtenFrames: 48000, lastUnderrunCount: 3 },
                            decoder: { decodeErrorCount: 2, lastDecodeErrorRc: -1094995529, firstRawFrame: { rawSr: 48000 } },
                            syncStats: { maxAbsDriftMs: 320, driftAvgMs: 45 },
                            counters: { resyncCount: 3, holdCount: 1 }
                        }
                    }
                });
                var codes = triage.anomalies.map(function (a) { return a.code; });
                assert.ok(codes.indexOf('EARC_FORMAT_MISMATCH') >= 0);
                assert.ok(codes.indexOf('EARC_CLOBBERED_POST_START') >= 0);
                assert.ok(codes.indexOf('EARC_DETECTION_SUSPECT') >= 0);
                assert.ok(codes.indexOf('PCM_ALL_ZERO_OUTPUT') >= 0);
                assert.ok(codes.indexOf('DECODE_ERRORS_DETECTED') >= 0);
                assert.ok(codes.indexOf('UNDERFLW_IN_DMESG') >= 0);
                assert.ok(codes.indexOf('AV_SYNC_UNLOCK_IN_DMESG') >= 0);
                assert.ok(codes.indexOf('WATCHDOG_EXPIRED') >= 0);
                assert.ok(codes.indexOf('HTTP_403_REJECTED') >= 0);
                assert.ok(codes.indexOf('KERNEL_OOM_OR_SEGV_IN_DMESG') < 0, 'clonezoom must NOT trigger false-positive OOM');

                var tvGuardTriage = debugExport.analyzeAnomalies({
                    status: { config: { tvDspGuard: 'full' } },
                    daemon: {
                        diskLastSession: {
                            status: { tvDspGuard: 'full', standaloneTvSpeakers: true, tvDspGuardEngaged: false },
                            alsa: { lastAfterActivate: { earcEnabled: 'off', arcEnabled: 'off', standaloneTvSpeakers: true, tvDspGuard: 'full', tvDspGuardEngaged: false } }
                        }
                    }
                });
                assert.ok(tvGuardTriage.anomalies.some(function (a) { return a.code === 'TV_DSP_GUARD_NOT_ENGAGED'; }),
                    'analyzeAnomalies must flag TV_DSP_GUARD_NOT_ENGAGED when guard=full on standalone TV speakers is not engaged');

                // Plugin debug routes + 0 MB idle guarantee + graceful ctx.execute failure fallback
                var dbgPortSrv = http.createServer();
                return new Promise(function (resolve) {
                    dbgPortSrv.listen(0, '127.0.0.1', function () {
                        var dp = dbgPortSrv.address().port;
                        dbgPortSrv.close(function () { resolve(dp); });
                    });
                }).then(function (dbgPort) {
                    var dbgExecs = [];
                    var failSnapshotExec = false;
                    var dbgCfg = { port: dbgPort, enabled: true, proxy: 'loopback' };
                    var dbgPlugin = createPlugin({
                        dir: path.join(tmpDir, 'dbg-plugin'),
                        config: {
                            get: function () { return dbgCfg; },
                            set: function (next) { dbgCfg = next; }
                        },
                        execute: function (cmd) {
                            dbgExecs.push(cmd);
                            var b64m = /^echo ([A-Za-z0-9+/=]+) \| base64 -d \| sh$/.exec(String(cmd || ''));
                            var decodedCmd = b64m ? Buffer.from(b64m[1], 'base64').toString('utf8') : String(cmd || '');
                            if (decodedCmd.indexOf('===SEC:OS===') >= 0) {
                                if (failSnapshotExec) {
                                    return Promise.reject(new Error('root agent offline 192.168.1.10'));
                                }
                                return Promise.resolve({
                                    exit_code: 0,
                                    stdout: '===SEC:TIME===\n2026-12-04T02:00:00Z\n1234.56 100.0\n===SEC:OS===\nTizen 9.0.0\n===SEC:AMIXER_CONTROLS===\nactive_card=0\nnumid=35,iface=MIXER,name=\'earc out enable\'\n===SEC:TV_DSP===\nSpeakerSelection=0\nGetSoundMode_live=ui 5 0\n===SEC:DMESG===\n[1234.500] FirstFeed ok\n[1234.505880] MCH PCM Renderer Start\n',
                                    stderr: ''
                                });
                            }
                            return Promise.resolve({ exit_code: 0, stdout: JSON.stringify({ ok: true, supported: true }), stderr: '' });
                        }
                    });
                    return dbgPlugin.start().then(function () {
                        var execCountAtReady = dbgExecs.length;
                        return postPluginRoute(dbgPlugin, 'debug/mode', { enabled: true }).then(function (rMode) {
                            assert.strictEqual(rMode.status, 200);
                            assert.strictEqual(rMode.body.debugMode, true);
                            assert.ok(rMode.body.debugRemainingSec > 10000);
                            assert.strictEqual(dbgPlugin.status().daemonRunning, false, 'debug/mode must not launch .NET daemon');
                            assert.strictEqual(dbgExecs.length, execCountAtReady, 'debug/mode while idle must not invoke ctx.execute');
                            return postPluginRoute(dbgPlugin, 'debug/snapshot', { label: 'idle-mark' });
                        }).then(function (rSnap) {
                            assert.strictEqual(rSnap.status, 200);
                            assert.strictEqual(rSnap.body.ok, true);
                            assert.strictEqual(dbgPlugin.status().daemonRunning, false, 'debug/snapshot while idle must not launch .NET daemon');
                            return postPluginRoute(dbgPlugin, 'debug/export', { setup: 'Q990D 192.168.1.10', symptom: 'test https://secret.example/a?token=abc' });
                        }).then(function (rExp) {
                            assert.strictEqual(rExp.status, 200);
                            assert.strictEqual(rExp.body.ok, true);
                            assert.ok(rExp.body.bytes > 200 && rExp.body.bytes <= debugExport.MAX_REPORT_BYTES);
                            assert.ok(rExp.body.reportText.indexOf('=== END OF AUDIO BRIDGE DEBUG REPORT') >= 0);
                            assert.ok(rExp.body.reportText.indexOf('### TV Sound & DSP State') >= 0 && rExp.body.reportText.indexOf('GetSoundMode_live=ui 5 0') >= 0, 'exported report must include TV_DSP section');
                            assert.ok(rExp.body.reportText.indexOf('192.168.1.10') < 0, 'exported report must redact LAN IP');
                            assert.ok(rExp.body.reportText.indexOf('secret.example') < 0, 'exported report must redact URLs');
                            assert.strictEqual(dbgPlugin.status().daemonRunning, false, 'debug/export must preserve 0 MB idle');

                            // GET debug/download returns Content-Disposition attachment
                            return new Promise(function (resolve) {
                                var dlStatus = 200;
                                var dlHeaders = {};
                                var dlReq = { method: 'GET' };
                                var dlRes = {
                                    headersSent: false,
                                    writeHead: function (code, hdrs) { dlStatus = code; dlHeaders = hdrs || {}; },
                                    end: function (txt) { resolve({ status: dlStatus, headers: dlHeaders, raw: String(txt || '') }); }
                                };
                                assert.strictEqual(dbgPlugin.route(dlReq, dlRes, 'debug/download'), true);
                            });
                        }).then(function (dl) {
                            assert.strictEqual(dl.status, 200);
                            assert.ok(String(dl.headers['content-disposition'] || '').indexOf('attachment; filename="audio-bridge-debug-') === 0);
                            assert.ok(dl.raw.indexOf('=== END OF AUDIO BRIDGE DEBUG REPORT') >= 0);

                            // Graceful partial fallback when ctx.execute rejects
                            failSnapshotExec = true;
                            return postPluginRoute(dbgPlugin, 'debug/export', { setup: 'Fallback test', symptom: 'agent down' });
                        }).then(function (rFallback) {
                            assert.strictEqual(rFallback.status, 200);
                            assert.strictEqual(rFallback.body.ok, true);
                            assert.ok(rFallback.body.reportText.indexOf('root agent offline 192.168.X.X') >= 0);
                            assert.ok(rFallback.body.reportText.indexOf('192.168.1.10') < 0);

                            return postPluginRoute(dbgPlugin, 'debug/clear', {});
                        }).then(function (rClr) {
                            assert.strictEqual(rClr.status, 200);
                            assert.strictEqual(rClr.body.cleared, true);
                            return dbgPlugin.stop();
                        });
                    });
                });
            }).then(function () {
                fs.rmSync(tmpDir, { recursive: true, force: true });
                // 8b. Parent PID & /proc/<pid>/stat starttime parsing (Stage 1.2 Kernel Panic guard)
                var statNormal = '4321 (node) S 1 4321 4321 0 -1 4194560 1 0 0 0 1 0 0 0 20 0 4 0 987654 1234 56';
                var statWeird = '4321 (node (svc) 1) S 1 4321 4321 0 -1 4194560 1 0 0 0 1 0 0 0 20 0 4 0 554433 1234 56';
                assert.strictEqual(daemonLib.parseProcStatStartTicks(statNormal), '987654');
                assert.strictEqual(daemonLib.parseProcStatStartTicks(statWeird), '554433');
                assert.strictEqual(daemonLib.parseProcStatStartTicks('bad (stat'), '0');
                var launchCmds = [];
                var parentDir = path.join(os.tmpdir(), 'vab-parent-test-' + Date.now());
                var healthCalls = 0;
                var fakeParentIpc = http.createServer(function (req, res) {
                    healthCalls++;
                    // First call (ensureRunning pre-check) fails with 503 so launchDaemon() runs; subsequent waitForHealth calls succeed.
                    if (healthCalls === 1) {
                        res.writeHead(503, { 'Content-Type': 'application/json' });
                        res.end(JSON.stringify({ ok: false }));
                        return;
                    }
                    res.writeHead(200, { 'Content-Type': 'application/json' });
                    res.end(JSON.stringify({ ok: true, pid: 101 }));
                });
                return new Promise(function (resolve) {
                    fakeParentIpc.listen(0, '127.0.0.1', function () { resolve(fakeParentIpc.address().port); });
                }).then(function (pPort) {
                    var dmParent = daemonLib.createDaemonManager({
                        ctx: {
                            dir: parentDir,
                            execute: function (cmd) {
                                launchCmds.push(cmd);
                                return Promise.resolve({ exit_code: 0, stdout: '', stderr: '' });
                            }
                        },
                        ipcPort: pPort
                    });
                    return dmParent.ensureRunning().then(function () {
                        assert.strictEqual(launchCmds.length, 1);
                        var b64m = /^echo ([A-Za-z0-9+/=]+) \| base64 -d \| sh$/.exec(launchCmds[0]);
                        assert.ok(b64m, 'launch command must be base64 sh wrapper');
                        var decoded = Buffer.from(b64m[1], 'base64').toString('utf8');
                        assert.ok(decoded.indexOf('--parent-pid ' + process.pid) >= 0, 'launchDaemon must pass --parent-pid');
                    }).then(function () {
                        return new Promise(function (resolve) { fakeParentIpc.close(resolve); });
                    }).then(function () {
                        fs.rmSync(parentDir, { recursive: true, force: true });
                        console.log('PASS [unit] debug-export.js redaction, anomaly detection, routes & 0 MB idle');
                        console.log('PASS [unit] daemon.js unpack, non-launching stop/sync, watchdog guard, parent-pid & index.js lifecycle');
                        console.log('ALL UNIT TESTS PASSED');
                    });
                });
            });
            });
        });
    });
}

run().catch(function (err) {
    console.error('TEST FAILED:', err);
    process.exit(1);
});
