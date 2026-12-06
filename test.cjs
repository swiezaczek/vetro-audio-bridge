'use strict';

var assert = require('assert');
var fs = require('fs');
var os = require('os');
var path = require('path');
var vm = require('vm');
var childProcess = require('child_process');
var EventEmitter = require('events').EventEmitter;

var pack = require('./pack.cjs');
var configLib = require('./config.js');
var helperLib = require('./helper-manager.js');
var ppWhitelist = require('./pp-whitelist.js');
var wrtProfile = require('./wrt-profile.js');
var ui = require('./ui.js');
var pluginFactory = require('./index.js');

var passed = 0;
var failed = 0;

function test(name, fn) {
    return Promise.resolve().then(fn).then(function () {
        passed++;
        console.log('  PASS:', name);
    }, function (err) {
        failed++;
        console.error('  FAIL:', name, '\n   ', err && err.stack || err);
    });
}

// Strip comments, string literals, and regex literals before scanning for ES6+/Node6+ tokens
function stripStringsAndComments(code) {
    var out = '';
    var i = 0;
    var n = code.length;
    var lastSig = '';
    while (i < n) {
        var ch = code[i];
        var next = i + 1 < n ? code[i + 1] : '';
        if (ch === '/' && next === '/') {
            while (i < n && code[i] !== '\n') i++;
            continue;
        }
        if (ch === '/' && next === '*') {
            i += 2;
            while (i + 1 < n && !(code[i] === '*' && code[i + 1] === '/')) i++;
            i += 2;
            continue;
        }
        if (ch === "'" || ch === '"') {
            var q = ch;
            i++;
            out += '""';
            lastSig = '"';
            while (i < n && code[i] !== q) {
                if (code[i] === '\\') i += 2;
                else i++;
            }
            i++;
            continue;
        }
        if (ch === '/' && (lastSig === '' || '(=,:[!&|?{};\n'.indexOf(lastSig) >= 0)) {
            i++;
            var inClass = false;
            while (i < n && code[i] !== '\n') {
                if (code[i] === '\\') { i += 2; continue; }
                if (code[i] === '[') inClass = true;
                else if (code[i] === ']') inClass = false;
                else if (code[i] === '/' && !inClass) { i++; break; }
                i++;
            }
            out += '/r/';
            lastSig = '/';
            continue;
        }
        out += ch;
        if (ch !== ' ' && ch !== '\t' && ch !== '\r') lastSig = ch;
        i++;
    }
    return out;
}

function stripWindowsTestPaths(cmd) {
    return String(cmd || '')
        .split(__dirname).join('/mock/plugin')
        .split(os.tmpdir()).join('/mock/tmp')
        .replace(/\/mock\/(plugin|tmp)\\/g, '/mock/$1/');
}

function runAll() {
    var chain = Promise.resolve();

    chain = chain.then(function () {
        return test('manifest.json uses migrated audio-bridge v1.0.0 identity', function () {
            var m = JSON.parse(fs.readFileSync(path.join(__dirname, 'manifest.json'), 'utf8'));
            assert.strictEqual(m.id, 'audio-bridge');
            assert.strictEqual(m.name, 'Lossless Audio Bridge');
            assert.strictEqual(m.version, '1.0.0');
            assert.strictEqual(m.ui && m.ui.label, 'Audio Bridge');
            assert.strictEqual(m.controlCenter && m.controlCenter.label, 'Audio Bridge');
        });
    });

    chain = chain.then(function () {
        return test('ES5 Node 4.4.3 syntax & lint check on all Shard JS files', function () {
            var jsFiles = ['index.js', 'config.js', 'helper-manager.js', 'pp-whitelist.js', 'wrt-profile.js', 'ui.js'];
            var forbidden = [
                { re: /\bconst\s+/, name: 'const' },
                { re: /\blet\s+/, name: 'let' },
                { re: /=>/, name: 'arrow function' },
                { re: /`/, name: 'template literal' },
                { re: /\basync\s+function\b/, name: 'async function' },
                { re: /\bclass\s+\w+/, name: 'class' },
                { re: /\.\.\./, name: 'spread/rest' },
                { re: /\.finally\s*\(/, name: 'Promise.prototype.finally' },
                { re: /process\.ppid/, name: 'process.ppid' },
                { re: /\.padStart\s*\(|\.padEnd\s*\(/, name: 'padStart/padEnd (Node 8+)' },
                { re: /\.includes\s*\(/, name: 'includes (Node 6+)' },
                { re: /Object\.(?:values|entries|fromEntries)\s*\(/, name: 'Object.values/entries (Node 7+)' },
                { re: /fs\.promises/, name: 'fs.promises (Node 10+)' },
                { re: /copyFileSync/, name: 'fs.copyFileSync (Node 8.5+)' }
            ];
            for (var i = 0; i < jsFiles.length; i++) {
                var raw = fs.readFileSync(path.join(__dirname, jsFiles[i]), 'utf8');
                assert(raw.indexOf("'use strict';") >= 0, jsFiles[i] + ' must have use strict');
                new vm.Script(raw, { filename: jsFiles[i] });
                var stripped = stripStringsAndComments(raw);
                for (var j = 0; j < forbidden.length; j++) {
                    assert.strictEqual(
                        forbidden[j].re.test(stripped),
                        false,
                        jsFiles[i] + ' contains forbidden Node 4 syntax: ' + forbidden[j].name
                    );
                }
            }
        });
    });

    chain = chain.then(function () {
        return test('pack.cjs builds audio-bridge helper DLL & passes Vetro plugin-host.checkBundle()', function () {
            var res = pack.buildBundle(__dirname);
            assert(fs.existsSync(res.outFile), 'vplugin file missing');
            assert(path.basename(res.outFile) === 'audio-bridge-1.0.0.vplugin', 'unexpected vplugin filename: ' + res.outFile);
            assert(res.bundleBytes < 512 * 1024, 'bundle exceeds 512 KB Vetro limit: ' + res.bundleBytes);
            assert(res.fileCount === pack.PLUGIN_FILES.length, 'unexpected file count');
            assert(res.helperInfo && res.helperInfo.dllBytes > 8000, 'helper DLL too small');
        });
    });

    chain = chain.then(function () {
        return test('.NET 6 helper --self-test passes (Trampoline, Option 2a, 3-step hdrSeq seqlock, CodeProbe, OutputDetector)', function () {
            var dotnet = pack.resolveDotnetExe();
            var dll = path.join(__dirname, 'helper', 'bin', 'Release', 'net6.0', 'audio-bridge.dll');
            var r = childProcess.spawnSync(dotnet, ['--roll-forward', 'Major', dll, '--self-test'], {
                encoding: 'utf8'
            });
            assert.strictEqual(r.status, 0, 'self-test failed: ' + r.stdout + '\n' + r.stderr);
            var parsed = helperLib.parseJsonLine(r.stdout);
            assert(parsed && parsed.ok === true && parsed.selfTest === 'PASS', 'unexpected self-test JSON: ' + r.stdout);
            assert.strictEqual(parsed.patches, 27);
            assert.strictEqual(parsed.regionBytes, 2504);
            assert.strictEqual(parsed.hdrBytes, 1612);
            assert.strictEqual(parsed.singlePageHdr, true);
            assert.strictEqual(parsed.tier1LiveProbe, true);
            assert.strictEqual(parsed.option2a, true);
        });
    });

    chain = chain.then(function () {
        return test('Mathematical 24-bit exactness: S24LE <-> IEEE-754 F32LE roundtrip has zero loss across all 24-bit signed boundary/sweep values', function () {
            var f32 = new Float32Array(1);
            var scale = 1.0 / 8388608.0; // GStreamer audioconvert S24_32LE/S24LE -> F32LE factor (2^23)
            var testVals = [-8388608, -8388607, -8388606, -4194304, -65536, -257, -256, -1, 0, 1, 255, 256, 65535, 4194304, 8388606, 8388607];
            for (var s = -8388608; s <= 8388607; s += 257) {
                testVals.push(s);
            }
            for (var i = 0; i < testVals.length; i++) {
                var orig = testVals[i];
                f32[0] = orig * scale;
                var back = Math.round(f32[0] * 8388608.0);
                if (back > 8388607) back = 8388607;
                if (back < -8388608) back = -8388608;
                assert.strictEqual(back, orig, '24-bit roundtrip loss at sample ' + orig + ' -> ' + back);
            }
        });
    });

    chain = chain.then(function () {
        return test('Capstone Thumb-2 verification of Code3B, Code3A, CodeWaitMmpcm, AttachProbe, CodeProbe in Trampoline.cs', function () {
            var pyScript = [
                'import re, sys',
                'try:',
                '    from capstone import Cs, CS_ARCH_ARM, CS_MODE_THUMB',
                'except ImportError:',
                '    print("CAPSTONE_MISSING"); sys.exit(2)',
                'src = open(sys.argv[1], "r", encoding="utf-8").read()',
                'def parse_arr(name):',
                '    m = re.search(r"byte\\[\\]\\s+" + name + r"\\s*=\\s*Convert\\.FromHexString\\(([^;]+)\\);", src, re.S)',
                '    assert m, f"missing {name}"',
                '    hex_str = "".join(re.findall(r"\\"([0-9A-Fa-f]+)\\"", m.group(1)))',
                '    return bytes.fromhex(hex_str)',
                'md = Cs(CS_ARCH_ARM, CS_MODE_THUMB)',
                'for name, base, expected_len in [("Code3B", 0x1393e0, 252), ("Code3A", 0x1394e0, 56), ("CodeWaitMmpcm", 0x139518, 38), ("CodeIni", 0x139540, 60), ("CodeTrackCap", 0x13957c, 18), ("CodeTrackInfoCap", 0x139590, 12), ("CodeSetArgDup", 0x139bec, 34), ("AttachProbe", 0x139c10, 102), ("CodeProbe", 0x139c78, 304)]:',
                '    b = parse_arr(name)',
                '    assert len(b) == expected_len, f"{name} len {len(b)} != {expected_len}"',
                '    insns = list(md.disasm(b, base))',
                '    dec_bytes = sum(i.size for i in insns)',
                '    assert dec_bytes == len(b), f"{name} undecoded bytes {dec_bytes} != {len(b)}"',
                '    txt = "\\n".join(f"{i.address:#x}: {i.mnemonic} {i.op_str}" for i in insns)',
                '    if name == "CodeProbe":',
                '        assert txt.count("dmb") >= 2, "CodeProbe must contain >= 2 dmb ish barriers for 3-step seqlock"',
                '        assert "#0x10c" in txt, "CodeProbe must call klass->set_caps at +0x10c"',
                '        assert "pop.w" in txt and "pc" in txt, "CodeProbe must return GST_PAD_PROBE_OK via pop.w {.., pc}"',
                '    if name == "AttachProbe":',
                '        assert "movs r1, #4" in txt, "AttachProbe must pass GST_PAD_PROBE_TYPE_BUFFER == 4"',
                'print("CAPSTONE_OK")'
            ].join('\n');
            var r = childProcess.spawnSync('python', ['-c', pyScript, path.join(__dirname, 'helper', 'Trampoline.cs')], {
                encoding: 'utf8'
            });
            assert.strictEqual(r.status, 0, 'Capstone check failed:\n' + r.stdout + '\n' + r.stderr);
            assert(r.stdout.indexOf('CAPSTONE_OK') >= 0, 'unexpected Capstone output: ' + r.stdout);
        });
    });

    chain = chain.then(function () {
        return test('MusePatcher.cs implements 3-step hdrSeq seqlock & Option 2a live update helpers', function () {
            var mpSrc = fs.readFileSync(path.join(__dirname, 'helper', 'MusePatcher.cs'), 'utf8');
            assert(mpSrc.indexOf('WriteHdrSeqlock') >= 0, 'WriteHdrSeqlock missing');
            assert(mpSrc.indexOf('UpdateLiveHdr') >= 0, 'UpdateLiveHdr missing');
            assert(mpSrc.indexOf('ReadMem(fd, hdrMuseAddr + 0x8cu, seqBytes)') >= 0, 'must read hdrSeq at HDR+0x8c');
            assert(mpSrc.indexOf('WriteMem(fd, hdrMuseAddr + 0x8cu, BitConverter.GetBytes(oddSeq))') >= 0, 'seqlock step 1 odd write missing');
            assert(mpSrc.indexOf('WriteMem(fd, hdrMuseAddr, hdr)') >= 0, 'seqlock step 2 HDR payload write missing');
            assert(mpSrc.indexOf('WriteMem(fd, hdrMuseAddr + 0x8cu, BitConverter.GetBytes(evenSeq))') >= 0, 'seqlock step 3 even publish missing');
        });
    });

    chain = chain.then(function () {
        return test('config.js clamps bounds and handles edge values (NaN, FR>80ms, presets, external eARC, extraDialog, VOD buffer)', function () {
            var c = configLib.normalize({
                tvParityGainDb: 50,
                dialogBoostDb: -10,
                extraDialog: 'yes',
                nightMode: 1,
                fastRenderingMs: 200,
                earcDspMode: 'bogus',
                outputMode: 'bogus',
                tvDspGuardMode: 'bogus',
                httpMaxRingBufferBytes: 100,
                httpBufferingTimeSec: NaN,
                wrtDeviceProfile: 'true'
            });
            assert.strictEqual(c.tvParityGainDb, 9);
            assert.strictEqual(c.dialogBoostDb, 0);
            assert.strictEqual(c.extraDialog, false);
            assert.strictEqual(c.nightMode, false);
            assert.strictEqual(c.fastRenderingMs, 80, 'fastRenderingMs must never exceed 80 ms');
            assert.strictEqual(c.earcDspMode, 'bit-exact');
            assert.strictEqual(c.outputMode, 'auto-mch');
            assert.strictEqual(c.tvDspGuardMode, 'full');
            assert.strictEqual(c.httpMaxRingBufferBytes, 5242880);
            assert.strictEqual(c.httpBufferingTimeSec, 3);
            assert.strictEqual(c.routeHttpToMuse, true, 'routeHttpToMuse must default to true');
            assert.strictEqual(configLib.normalize({ routeHttpToMuse: false }).routeHttpToMuse, false);
            assert.strictEqual(configLib.normalize({ outputMode: 'stereo-downmix', tvDspGuardMode: 'keep-tone' }).outputMode, 'stereo-downmix');
            assert.strictEqual(configLib.normalize({ tvDspGuardMode: 'keep-tone' }).tvDspGuardMode, 'keep-tone');
            assert.strictEqual(c.wrtDeviceProfile, false, 'non-boolean must stay false');

            assert.strictEqual(configLib.activePresetId(configLib.normalize(configLib.presetForId('preset.cinema')), 'tv-speakers'), 'preset.cinema');
            assert.strictEqual(configLib.activePresetId(configLib.normalize({ enabled: true, tvParityGainDb: 6, dialogBoostDb: 0, extraDialog: true, limiterEnabled: true }), 'tv-speakers'), 'preset.cinema');
            assert.strictEqual(configLib.activePresetId(configLib.normalize(configLib.presetForId('preset.dialog')), 'tv-speakers'), 'preset.dialog');
            assert.strictEqual(configLib.activePresetId(configLib.normalize(configLib.presetForId('preset.night')), 'tv-speakers'), 'preset.night');
            assert.strictEqual(configLib.activePresetId(configLib.normalize(configLib.presetForId('preset.bitexact')), 'tv-speakers'), 'preset.bitexact');
            assert.strictEqual(configLib.activePresetId(configLib.normalize(configLib.presetForId('preset.off')), 'tv-speakers'), 'preset.off');

            var earcDefault = configLib.normalize({});
            assert.strictEqual(configLib.activePresetId(earcDefault, 'earc'), 'preset.bitexact');
            assert.strictEqual(configLib.activePresetId(earcDefault, 'arc'), 'preset.bitexact');
            var earcDialog = configLib.normalize(configLib.presetForId('preset.dialog', { output: 'earc' }));
            assert.strictEqual(earcDialog.earcDspMode, 'keep-dsp');
            assert.strictEqual(configLib.activePresetId(earcDialog, 'earc'), 'preset.dialog');
            var earcNight = configLib.normalize(configLib.presetForId('preset.night', { output: 'earc' }));
            assert.strictEqual(earcNight.earcDspMode, 'keep-dsp');
            assert.strictEqual(configLib.activePresetId(earcNight, 'earc'), 'preset.night');
            var earcBitExact = configLib.normalize(configLib.presetForId('preset.bitexact', { output: 'earc' }));
            assert.strictEqual(earcBitExact.earcDspMode, 'bit-exact');
            assert.strictEqual(configLib.activePresetId(earcBitExact, 'earc'), 'preset.bitexact');
        });
    });

    chain = chain.then(function () {
        return test('pp-whitelist.js JSON transform, fail-closed validation, status parser & ExecStopPost snippet', function () {
            var stockObj = {
                version: 'local5.5.01',
                pp_allow_all_HLS_apps: true,
                pp_allow_all_DASH_apps: true,
                pp_allow_all_SS_apps: true,
                pp_allow_all_HTTP_apps: true,
                pp_allowed_app_list: '{GbQ1mLoJZJ.ipla,1YfiYID8uI.ivi,FD7JrMU4L1.ivi,}',
                pp_blocked_app_list: '{}'
            };
            var stockJson = JSON.stringify(stockObj, null, 2);
            var res = ppWhitelist.transformWhitelistJson(stockJson);
            assert.strictEqual(res.originalAllowHttp, true);
            var outObj = JSON.parse(res.source);
            assert.strictEqual(outObj.pp_allow_all_HTTP_apps, false);
            assert.strictEqual(outObj.version, 'local5.5.01');
            assert.strictEqual(outObj.pp_allow_all_HLS_apps, true);
            assert.strictEqual(outObj.pp_allow_all_DASH_apps, true);
            assert.strictEqual(outObj.pp_allow_all_SS_apps, true);
            assert.deepStrictEqual(outObj.pp_allowed_app_list, stockObj.pp_allowed_app_list);
            assert.deepStrictEqual(outObj.pp_blocked_app_list, stockObj.pp_blocked_app_list);

            assert.throws(function () { ppWhitelist.transformWhitelistJson(''); }, /empty/);
            assert.throws(function () { ppWhitelist.transformWhitelistJson('{bad json'); }, /malformed JSON/);
            assert.throws(function () { ppWhitelist.transformWhitelistJson('[]'); }, /JSON object/);
            assert.throws(function () { ppWhitelist.transformWhitelistJson('{"pp_allow_all_HLS_apps":true}'); }, /missing boolean pp_allow_all_HTTP_apps/);

            var stStock = ppWhitelist.parseStatusOutput('PP_MOUNTED=0\nPP_JSON_BEGIN\n' + stockJson + '\nPP_JSON_END\n');
            assert.deepStrictEqual(stStock, { mounted: false, isStock: true, ppAllowAllHttpApps: true });

            var stMounted = ppWhitelist.parseStatusOutput('PP_MOUNTED=1\nPP_JSON_BEGIN\n' + res.source + '\nPP_JSON_END\n');
            assert.deepStrictEqual(stMounted, { mounted: true, isStock: false, ppAllowAllHttpApps: false });

            var snippet = ppWhitelist.buildExecStopPostSnippet();
            assert.strictEqual(snippet.indexOf('"'), -1);
            assert.strictEqual(snippet.indexOf("'"), -1);
            assert.strictEqual(snippet.indexOf('\\'), -1);
            assert(snippet.indexOf('nsenter -t 1 -m -- umount ' + ppWhitelist.STOCK_WHITELIST_PATH) >= 0);
            assert(snippet.indexOf('rm -f ' + ppWhitelist.STAGE_WHITELIST_PATH) >= 0);
        });
    });

    chain = chain.then(function () {
        return test('ui.js inline script executes cleanly in mock DOM (live vs next-stream labels, VOD fields, dirty-guard, 403 expiry)', function () {
            var html = ui.renderPage('1.0.0');
            var mScript = /<script>([\s\S]*?)<\/script>/.exec(html);
            assert(mScript && mScript[1], 'inline <script> missing from ui.renderPage()');
            var scriptSrc = mScript[1];
            assert(html.indexOf('Lossless Audio Bridge') >= 0);
            assert(html.indexOf('live mid-stream (0 ms)') >= 0, 'UI must label live DSP updates');
            assert(html.indexOf('next stream start') >= 0, 'UI must label VOD buffer + Fast Rendering as next stream start');

            var elements = {};
            var idRe = /\bid="([^"]+)"/g;
            var im;
            while ((im = idRe.exec(html)) !== null) {
                elements[im[1]] = (function (id) {
                    var listeners = {};
                    return {
                        id: id,
                        textContent: '',
                        className: '',
                        value: '',
                        checked: false,
                        addEventListener: function (ev, fn) {
                            if (!listeners[ev]) listeners[ev] = [];
                            listeners[ev].push(fn);
                        },
                        dispatch: function (ev) {
                            var list = listeners[ev] || [];
                            for (var k = 0; k < list.length; k++) {
                                list[k].call(this);
                            }
                        }
                    };
                })(im[1]);
            }

            var fetchCalls = [];
            var failNextConfig = false;
            var expireNextStatus = false;
            var pollCb = null;
            var pollMs = 0;
            var clearedInterval = false;
            var statusQueue = [
                {
                    unitState: 'active',
                    nativeAudioConflict: true,
                    config: {
                        enabled: true,
                        extraDialog: false,
                        routeHttpToMuse: true,
                        outputMode: 'auto-mch',
                        tvDspGuardMode: 'full',
                        nightMode: false,
                        tvParityGainDb: 6,
                        dialogBoostDb: 2,
                        limiterEnabled: true,
                        earcDspMode: 'bit-exact',
                        fastRenderingMs: 40,
                        vodBufferTuning: true,
                        httpMaxRingBufferBytes: 33554432,
                        httpBufferingTimeSec: 3.0,
                        wrtDeviceProfile: false
                    },
                    helper: {
                        state: 'active',
                        musePid: 4321,
                        output: 'tv-speakers',
                        spdifFormat: 'PCM',
                        passThrough: 'off',
                        tvDspGuardState: 'active',
                        tvDspGuardDetail: 'engaged-mmpcmsink',
                        effectiveDsp: true,
                        effectiveBaseGainDb: 6,
                        effectiveDialogBoostDb: 2,
                        effectiveLimiter: true,
                        effectiveOutputMode: 'auto-mch',
                        effectiveReason: 'tv-speakers-cinema-dsp'
                    },
                    httpRouting: { mounted: true, isStock: false, ppAllowAllHttpApps: false },
                    wrt: { mounted: false, isStock: true },
                    logs: ['12:00:00 boot ok']
                },
                {
                    unitState: 'active',
                    nativeAudioConflict: false,
                    config: {
                        enabled: true,
                        extraDialog: false,
                        routeHttpToMuse: false,
                        outputMode: 'auto-mch',
                        tvDspGuardMode: 'full',
                        nightMode: false,
                        tvParityGainDb: 4,
                        dialogBoostDb: 5,
                        limiterEnabled: true,
                        earcDspMode: 'bit-exact',
                        fastRenderingMs: 40,
                        vodBufferTuning: true,
                        httpMaxRingBufferBytes: 33554432,
                        httpBufferingTimeSec: 3.0,
                        wrtDeviceProfile: false
                    },
                    helper: null,
                    httpRouting: { mounted: false, isStock: true, ppAllowAllHttpApps: true },
                    wrt: { mounted: false, isStock: true },
                    logs: ['12:00:03 reverted']
                },
                {
                    unitState: 'active',
                    nativeAudioConflict: false,
                    config: {
                        enabled: true,
                        extraDialog: false,
                        routeHttpToMuse: false,
                        outputMode: 'auto-mch',
                        tvDspGuardMode: 'full',
                        nightMode: false,
                        tvParityGainDb: 9,
                        dialogBoostDb: 9,
                        limiterEnabled: true,
                        earcDspMode: 'bit-exact',
                        fastRenderingMs: 80,
                        vodBufferTuning: true,
                        httpMaxRingBufferBytes: 67108864,
                        httpBufferingTimeSec: 5.0,
                        wrtDeviceProfile: false
                    },
                    helper: {
                        state: 'active',
                        musePid: 4321,
                        output: 'earc',
                        spdifFormat: 'MCH PCM',
                        passThrough: 'off',
                        tvDspGuardState: 'standby',
                        tvDspGuardDetail: 'standby-external',
                        effectiveDsp: false,
                        effectiveOutputMode: 'auto-mch',
                        effectiveReason: 'earc-bit-exact'
                    },
                    httpRouting: { mounted: false, isStock: true, ppAllowAllHttpApps: true },
                    wrt: { mounted: false, isStock: true },
                    logs: ['12:00:04 earc switched']
                },
                {
                    unitState: 'inactive',
                    nativeAudioConflict: false,
                    config: {
                        enabled: false,
                        extraDialog: false,
                        routeHttpToMuse: true,
                        outputMode: 'auto-mch',
                        tvDspGuardMode: 'full',
                        nightMode: false,
                        tvParityGainDb: 6,
                        dialogBoostDb: 0,
                        limiterEnabled: true,
                        earcDspMode: 'bit-exact',
                        fastRenderingMs: 40,
                        vodBufferTuning: true,
                        httpMaxRingBufferBytes: 33554432,
                        httpBufferingTimeSec: 3.0,
                        wrtDeviceProfile: false
                    },
                    helper: { state: 'restored-stock', musePid: 0, output: 'tv-speakers', tvDspGuardState: 'off', tvDspGuardDetail: 'restored-stock', effectiveDsp: false },
                    httpRouting: { mounted: false, isStock: true, ppAllowAllHttpApps: true },
                    wrt: { mounted: false, isStock: true },
                    logs: ['12:00:05 restored']
                }
            ];
            var statusIdx = 0;

            function makeResp(ok, status, obj) {
                var text = JSON.stringify(obj);
                return Promise.resolve({
                    ok: ok,
                    status: status,
                    text: function () { return Promise.resolve(text); },
                    json: function () { return Promise.resolve(obj); }
                });
            }

            var sandbox = {
                setInterval: function (fn, ms) { pollCb = fn; pollMs = ms; return 99; },
                clearInterval: function (id) { if (id === 99) clearedInterval = true; },
                document: {
                    getElementById: function (id) {
                        if (!elements[id]) {
                            throw new Error('ui.js script referenced unknown DOM id: #' + id);
                        }
                        return elements[id];
                    }
                },
                fetch: function (url, opts) {
                    fetchCalls.push({ url: url, opts: opts || {} });
                    if (url === 'status') {
                        if (expireNextStatus) {
                            expireNextStatus = false;
                            return makeResp(false, 403, { error: 'Forbidden' });
                        }
                        var payload = statusQueue[Math.min(statusIdx, statusQueue.length - 1)];
                        statusIdx++;
                        return makeResp(true, 200, payload);
                    }
                    if (url === 'config') {
                        if (failNextConfig) {
                            failNextConfig = false;
                            return makeResp(false, 400, { error: 'simulated mount error' });
                        }
                        var sent = JSON.parse(opts.body);
                        return makeResp(true, 200, {
                            unitState: 'active',
                            nativeAudioConflict: false,
                            config: sent,
                            helper: {
                                state: 'active',
                                musePid: 4321,
                                output: 'tv-speakers',
                                spdifFormat: 'PCM',
                                passThrough: 'off',
                                tvDspGuardState: 'standby',
                                tvDspGuardDetail: 'standby-idle',
                                effectiveDsp: true,
                                effectiveBaseGainDb: sent.tvParityGainDb,
                                effectiveDialogBoostDb: sent.dialogBoostDb,
                                effectiveLimiter: sent.limiterEnabled,
                                effectiveOutputMode: sent.outputMode
                            },
                            httpRouting: { mounted: sent.routeHttpToMuse, isStock: !sent.routeHttpToMuse, ppAllowAllHttpApps: !sent.routeHttpToMuse },
                            wrt: { mounted: sent.wrtDeviceProfile, isStock: !sent.wrtDeviceProfile },
                            logs: ['saved']
                        });
                    }
                    if (url === 'verify') {
                        return makeResp(true, 200, { ok: true, firmwareDiskOk: true, allRxpStock: true });
                    }
                    if (url === 'restore') {
                        return makeResp(true, 200, { ok: true, message: 'restored-100%-verified' });
                    }
                    return makeResp(false, 404, { error: 'unknown route ' + url });
                }
            };

            vm.runInNewContext(scriptSrc, sandbox, { filename: 'ui-inline.js' });

            function tick() {
                return new Promise(function (resolve) { setTimeout(resolve, 15); });
            }

            return tick().then(function () {
                assert.strictEqual(pollMs, 3000, '3s polling interval must be registered');
                assert.strictEqual(elements.stState.textContent, 'active');
                assert.strictEqual(elements.stPid.textContent, '4321');
                assert.strictEqual(elements.stSpdif.textContent, 'PCM · Pass-Through: off');
                assert.strictEqual(elements.stGuard.textContent, 'active (engaged-mmpcmsink)');
                assert.strictEqual(elements.stDsp.textContent, 'F32LE +6dB / FC+2dB +Lim');
                assert.strictEqual(elements.btnPresetCinema.className, 'preset-btn active');
                assert.strictEqual(elements.warnLegacy.className, 'banner show', 'legacy conflict banner must show when nativeAudioConflict is true');
                assert.strictEqual(elements.cfgRingMb.value, '32');
                assert.strictEqual(elements.cfgBufSec.value, '3');

                elements.cfgGain.value = '4';
                elements.cfgGain.dispatch('input');
                assert.strictEqual(elements.valGain.textContent, '4');
                elements.cfgDialog.value = '5';
                elements.cfgDialog.dispatch('input');
                assert.strictEqual(elements.valDialog.textContent, '5');

                elements.cfgHttpRoute.checked = false;
                elements.cfgOutputMode.value = 'stereo-downmix';
                elements.cfgGuard.value = 'keep-tone';
                elements.cfgExtraDialog.checked = true;
                elements.cfgRingMb.value = '48';
                elements.cfgBufSec.value = '4.5';
                elements.btnSave.dispatch('click');
                return tick();
            }).then(function () {
                var saveCall = fetchCalls.filter(function (c) { return c.url === 'config'; })[0];
                var body = JSON.parse(saveCall.opts.body);
                assert.strictEqual(body.tvParityGainDb, 4);
                assert.strictEqual(body.dialogBoostDb, 5);
                assert.strictEqual(body.extraDialog, true);
                assert.strictEqual(body.outputMode, 'stereo-downmix');
                assert.strictEqual(body.tvDspGuardMode, 'keep-tone');
                assert.strictEqual(body.routeHttpToMuse, false);
                assert.strictEqual(body.httpMaxRingBufferBytes, 48 * 1048576);
                assert.strictEqual(body.httpBufferingTimeSec, 4.5);
                assert.strictEqual(elements.warnLegacy.className, 'banner');

                failNextConfig = true;
                elements.cfgHttpRoute.checked = true;
                elements.btnSave.dispatch('click');
                return tick();
            }).then(function () {
                assert.strictEqual(elements.msg.textContent, 'Save failed: simulated mount error');
                assert.strictEqual(elements.cfgHttpRoute.checked, false);
                assert.strictEqual(elements.stDsp.textContent, '-');

                elements.cfgGain.value = '2';
                elements.cfgGain.dispatch('input');
                pollCb();
                return tick();
            }).then(function () {
                assert.strictEqual(elements.stOut.textContent, 'earc');
                assert.strictEqual(elements.cfgGain.value, '2', 'dirty guard must prevent 3s poll from clobbering unsaved slider edits');

                elements.btnPresetNight.dispatch('click');
                return tick();
            }).then(function () {
                var nightCall = fetchCalls.filter(function (c) { return c.url === 'config'; }).pop();
                var nb = JSON.parse(nightCall.opts.body);
                assert.strictEqual(nb.nightMode, true);
                assert.strictEqual(elements.btnPresetNight.className, 'preset-btn active');

                elements.btnVerify.dispatch('click');
                return tick();
            }).then(function () {
                assert(elements.msg.textContent.indexOf('Verify: ok=true') >= 0);
                elements.btnRestore.dispatch('click');
                return tick();
            }).then(function () {
                assert.strictEqual(elements.msg.textContent, 'Restored: restored-100%-verified');
                assert.strictEqual(elements.stDsp.textContent, 'Stock (Disabled)');

                expireNextStatus = true;
                pollCb();
                return tick();
            }).then(function () {
                assert.strictEqual(clearedInterval, true);
                assert.strictEqual(elements.warnSession.className, 'banner err show');
                assert(elements.warnSession.textContent.indexOf('Session expired (HTTP 403)') >= 0);
            });
        });
    });

    chain = chain.then(function () {
        return test('wrt-profile.js fail-closed OTA SHA-256 check & real runtime.js transform + mock Electron lifecycle', function () {
            assert.throws(function () {
                wrtProfile.patchRuntimeSource('console.log("wrong firmware");');
            }, /SHA-256 mismatch/);

            var stockPath = 'E:/tmp/verify_round2/runtime_orig.js';
            if (!fs.existsSync(stockPath)) {
                throw new Error('Expected stock runtime_orig.js at ' + stockPath);
            }
            var stockText = fs.readFileSync(stockPath, 'utf8');
            var patched = wrtProfile.patchRuntimeSource(stockText);
            assert.strictEqual(patched.stockSha256, wrtProfile.STOCK_RUNTIME_SHA256);
            new vm.Script(patched.source, { filename: 'patched-runtime.js' });

            var docScript = wrtProfile.buildInjectedDocumentScript();
            var sandbox = {
                window: null,
                HTMLMediaElement: {
                    prototype: {
                        canPlayType: function (m) { return m === 'video/mp4' ? 'maybe' : ''; }
                    }
                },
                navigator: {
                    mediaCapabilities: {
                        decodingInfo: function (cfg) {
                            if (cfg && !cfg.audio && cfg.video && cfg.video.contentType === 'video/mp4; codecs="hev1.1.6.L120.90"') {
                                return Promise.resolve({ supported: true, smooth: true, powerEfficient: true });
                            }
                            return Promise.resolve({ supported: false, smooth: false, powerEfficient: false });
                        }
                    }
                }
            };
            sandbox.window = sandbox;
            vm.runInNewContext(docScript, sandbox);
            assert.strictEqual(sandbox.HTMLMediaElement.prototype.canPlayType('audio/truehd'), 'probably');
            assert.strictEqual(sandbox.HTMLMediaElement.prototype.canPlayType('audio/dts'), 'probably');
            assert.strictEqual(sandbox.HTMLMediaElement.prototype.canPlayType('audio/x-matroska; codecs="A_TRUEHD"'), 'probably');
            assert.strictEqual(sandbox.__VETRO_AUDIO_BRIDGE_PROFILE__.layer, '0A');

            return Promise.all([
                sandbox.navigator.mediaCapabilities.decodingInfo({ type: 'file', audio: { contentType: 'audio/truehd' } }),
                sandbox.navigator.mediaCapabilities.decodingInfo({ type: 'file', video: { contentType: 'video/av1' }, audio: { contentType: 'audio/truehd' } })
            ]).then(function (results) {
                assert.strictEqual(results[0].supported, true);
                assert.strictEqual(results[1].supported, false);
            });
        });
    });

    chain = chain.then(function () {
        return test('index.js lifecycle, pp-whitelist RAM bind-mount, legacy native-audio conflict, Control Center card & teardown', function () {
            var cmds = [];
            var savedCfg = {};
            var stockPpJson = JSON.stringify({
                version: '1.0',
                pp_allow_all_HTTP_apps: true,
                pp_allow_all_HLS_apps: true,
                pp_allow_all_DASH_apps: true,
                pp_allow_all_SS_apps: true,
                pp_allowed_app_list: ['com.samsung.tv.app'],
                pp_blocked_app_list: []
            }, null, 2);
            var ppMounted = false;
            var ppMountedJson = '';
            var legacyActive = false;
            var mockOutput = 'tv-speakers';

            var plugin = pluginFactory({
                id: 'audio-bridge',
                dir: __dirname,
                wrtStockRuntimePath: 'E:/tmp/verify_round2/runtime_orig.js',
                config: {
                    get: function () { return savedCfg; },
                    set: function (v) { savedCfg = v; }
                },
                execute: function (cmd) {
                    cmds.push(cmd);
                    if (cmd.indexOf('systemctl is-active ' + helperLib.UNIT_NAME + '.service') >= 0 && cmd.indexOf('NATIVE=') >= 0) {
                        assert(cmd.indexOf('systemctl is-active vetro-native-audio.service') >= 0, 'readStatus must check legacy vetro-native-audio.service');
                        assert.strictEqual(cmd.indexOf('|| echo inactive'), -1);
                        return Promise.resolve({
                            stdout: 'UNIT=active\nNATIVE=' + (legacyActive ? 'active' : 'inactive') + '\n' + JSON.stringify({
                                state: 'active',
                                musePid: 1234,
                                output: mockOutput,
                                spdifFormat: mockOutput === 'earc' ? 'MCH PCM' : 'PCM',
                                passThrough: 'off',
                                tvDspGuardState: mockOutput === 'earc' ? 'standby' : 'active',
                                effectiveDsp: mockOutput !== 'earc' || savedCfg.earcDspMode !== 'bit-exact',
                                effectiveBaseGainDb: 6,
                                effectiveDialogBoostDb: savedCfg.dialogBoostDb || 0,
                                effectiveLimiter: true,
                                effectiveOutputMode: savedCfg.outputMode || 'auto-mch',
                                effectiveReason: mockOutput === 'earc' ? 'earc-bit-exact' : 'tv-speakers-cinema-dsp'
                            }) + '\n'
                        });
                    }
                    if (cmd.indexOf(ppWhitelist.STAGE_WHITELIST_PATH) >= 0 && cmd.indexOf('mount --bind') >= 0) {
                        var mCp = /cp '([^']+)'/.exec(cmd);
                        assert(mCp && mCp[1]);
                        ppMountedJson = fs.readFileSync(mCp[1], 'utf8');
                        assert.strictEqual(JSON.parse(ppMountedJson).pp_allow_all_HTTP_apps, false);
                        ppMounted = true;
                        return Promise.resolve({ stdout: 'PP_MOUNTED_OK=1\n', exit_code: 0 });
                    }
                    if (cmd.indexOf(ppWhitelist.STOCK_WHITELIST_PATH) >= 0 && cmd.indexOf('rm -f ' + ppWhitelist.STAGE_WHITELIST_PATH) >= 0 && cmd.indexOf('PP_MOUNTED=') >= 0) {
                        ppMounted = false;
                        ppMountedJson = '';
                        return Promise.resolve({
                            stdout: 'PP_MOUNTED=0\nPP_JSON_BEGIN\n' + stockPpJson + '\nPP_JSON_END\n',
                            exit_code: 0
                        });
                    }
                    if (cmd.indexOf('PP_MOUNTED=') >= 0) {
                        return Promise.resolve({
                            stdout: 'PP_MOUNTED=' + (ppMounted ? '1' : '0') + '\nPP_JSON_BEGIN\n' + (ppMounted ? ppMountedJson : stockPpJson) + '\nPP_JSON_END\n',
                            exit_code: 0
                        });
                    }
                    if (cmd.indexOf(ppWhitelist.STOCK_WHITELIST_PATH) >= 0 && cmd.indexOf('PP_JSON_BEGIN') >= 0) {
                        ppMounted = false;
                        return Promise.resolve({
                            stdout: 'PP_JSON_BEGIN\n' + stockPpJson + '\nPP_JSON_END\n',
                            exit_code: 0
                        });
                    }
                    if (cmd.indexOf('MOUNTED=') >= 0) {
                        return Promise.resolve({ stdout: 'MOUNTED=0\nSHA=' + wrtProfile.STOCK_RUNTIME_SHA256 + '\n' });
                    }
                    if (cmd.indexOf('--restore-only') >= 0) {
                        return Promise.resolve({ stdout: '{"ok":true,"musePid":1234,"restored":27,"total":27,"message":"restored-100%-verified"}\n' });
                    }
                    if (cmd.indexOf('--verify-stock') >= 0) {
                        return Promise.resolve({ stdout: '{"ok":true,"firmwareDiskOk":true,"allRxpStock":true}\n' });
                    }
                    return Promise.resolve({ stdout: 'OK\n' });
                }
            });

            function callRoute(method, sub, bodyObj) {
                return new Promise(function (resolve) {
                    var req = new EventEmitter();
                    req.method = method;
                    var res = {
                        statusCode: 0,
                        headers: {},
                        body: '',
                        writableEnded: false,
                        writeHead: function (c, h) { res.statusCode = c; res.headers = h || {}; },
                        end: function (b) { res.body = String(b || ''); res.writableEnded = true; resolve(res); }
                    };
                    var handled = plugin.route(req, res, sub);
                    assert.strictEqual(handled, true, 'route not handled: ' + method + ' ' + sub);
                    if (bodyObj !== undefined) {
                        req.emit('data', Buffer.from(JSON.stringify(bodyObj), 'utf8'));
                    }
                    req.emit('end');
                });
            }

            return plugin.start().then(function () {
                assert(cmds.some(function (c) { return c.indexOf('systemd-run') >= 0 && c.indexOf('vetro-audio-bridge') >= 0 && c.indexOf('rm -f /tmp/vetro-audio-bridge/status.json') >= 0; }));
                assert(cmds.some(function (c) {
                    return c.indexOf('ExecStopPost=') >= 0 &&
                        c.indexOf('TimeoutStopSec=8s') >= 0 &&
                        c.indexOf('--restore-only') >= 0 &&
                        c.indexOf('| head') === -1 &&
                        c.indexOf(ppWhitelist.STOCK_WHITELIST_PATH) >= 0;
                }));
                assert.strictEqual(ppMounted, true);

                var c0 = plugin.card();
                assert.strictEqual(c0.rows.length, 6);
                assert.strictEqual(c0.rows[0].ticked, true);

                return plugin.cardSelect('preset.dialog');
            }).then(function (sel) {
                assert.strictEqual(sel.ok, true);
                assert.strictEqual(savedCfg.dialogBoostDb, 6);
                return plugin.cardSelect('preset.night');
            }).then(function () {
                return plugin.cardSelect('toggle.extraDialog');
            }).then(function () {
                mockOutput = 'earc';
                return plugin.cardSelect('preset.bitexact');
            }).then(function () {
                assert.strictEqual(savedCfg.earcDspMode, 'bit-exact');
                mockOutput = 'tv-speakers';
                return plugin.cardSelect('preset.dialog');
            }).then(function () {
                return callRoute('GET', 'ui');
            }).then(function (rUi) {
                assert.strictEqual(rUi.statusCode, 200);
                assert(rUi.body.indexOf('Lossless Audio Bridge') >= 0);
                return callRoute('GET', 'status');
            }).then(function (rSt) {
                var j = JSON.parse(rSt.body);
                assert.strictEqual(j.helper.musePid, 1234);
                assert.strictEqual(j.nativeAudioConflict, false);
                legacyActive = true;
                return callRoute('GET', 'status');
            }).then(function (rConflict) {
                var j = JSON.parse(rConflict.body);
                assert.strictEqual(j.nativeAudioConflict, true);
                assert.strictEqual(plugin.status().nativeAudioConflict, true);
                legacyActive = false;
                return callRoute('POST', 'config', { routeHttpToMuse: false });
            }).then(function () {
                assert.strictEqual(ppMounted, false);
                return callRoute('POST', 'config', { fastRenderingMs: 40, dialogBoostDb: 3, routeHttpToMuse: true, wrtDeviceProfile: true });
            }).then(function () {
                assert.strictEqual(ppMounted, true);
                return plugin.cardSelect('preset.off');
            }).then(function () {
                assert.strictEqual(ppMounted, false);
                return plugin.cardSelect('preset.cinema');
            }).then(function () {
                assert.strictEqual(ppMounted, true);
                return callRoute('POST', 'verify');
            }).then(function (rVer) {
                assert.strictEqual(JSON.parse(rVer.body).ok, true);
                return callRoute('POST', 'restore');
            }).then(function () {
                assert.strictEqual(savedCfg.enabled, false);
                assert.strictEqual(ppMounted, false);
                return plugin.stop();
            }).then(function () {
                assert(cmds.some(function (c) { return c.indexOf('rm -rf /tmp/vetro-audio-bridge') >= 0; }));
                for (var k = 0; k < cmds.length; k++) {
                    assert(cmds[k].length < 2048, 'ctx.execute command too long');
                    assert.strictEqual(stripWindowsTestPaths(cmds[k]).indexOf('\\'), -1, 'ctx.execute command must contain ZERO backslashes');
                }
            });
        });
    });

    chain = chain.then(function () {
        return test('Error paths: onAgent(true) recovery, exit_code 42 OTA, pp-whitelist rollback, OutputDetector guard', function () {
            var odSrc = fs.readFileSync(path.join(__dirname, 'helper', 'OutputDetector.cs'), 'utf8');
            assert.strictEqual(odSrc.indexOf('ProcessStartInfo("/bin/sh", "-c")'), -1);
            assert(odSrc.indexOf('ArgumentList.Add("-c")') >= 0);

            var agentUp = false;
            var startedWatcher = false;
            var ppMounted2 = false;
            var validPpStock = JSON.stringify({
                version: 'local5.5.01',
                pp_allow_all_HTTP_apps: true,
                pp_allow_all_HLS_apps: true
            });
            var savedCfg2 = {};
            var plugin2 = pluginFactory({
                id: 'audio-bridge',
                dir: __dirname,
                wrtStockRuntimePath: 'E:/tmp/verify_round2/runtime_orig.js',
                config: {
                    get: function () { return savedCfg2; },
                    set: function (v) { savedCfg2 = v; }
                },
                execute: function (cmd) {
                    if (!agentUp) return Promise.reject(new Error('no root agent connected'));
                    if (cmd.indexOf('systemd-run') >= 0) startedWatcher = true;
                    if (cmd.indexOf('systemctl is-active ' + helperLib.UNIT_NAME + '.service') >= 0 && cmd.indexOf('NATIVE=') >= 0) {
                        return Promise.resolve({ stdout: 'UNIT=' + (startedWatcher ? 'active' : 'inactive') + '\nNATIVE=inactive\n', exit_code: 0 });
                    }
                    if (cmd.indexOf(ppWhitelist.STAGE_WHITELIST_PATH) >= 0 && cmd.indexOf('mount --bind') >= 0) {
                        ppMounted2 = true;
                        return Promise.resolve({ stdout: 'PP_MOUNTED_OK=1\n', exit_code: 0 });
                    }
                    if (cmd.indexOf(ppWhitelist.STOCK_WHITELIST_PATH) >= 0 && cmd.indexOf('rm -f ' + ppWhitelist.STAGE_WHITELIST_PATH) >= 0 && cmd.indexOf('PP_MOUNTED=') >= 0) {
                        ppMounted2 = false;
                        return Promise.resolve({ stdout: 'PP_MOUNTED=0\nPP_JSON_BEGIN\n' + validPpStock + '\nPP_JSON_END\n', exit_code: 0 });
                    }
                    if (cmd.indexOf('PP_MOUNTED=') >= 0) {
                        var activeJson = ppMounted2 ? JSON.stringify({ version: 'local5.5.01', pp_allow_all_HTTP_apps: false, pp_allow_all_HLS_apps: true }) : validPpStock;
                        return Promise.resolve({ stdout: 'PP_MOUNTED=' + (ppMounted2 ? '1' : '0') + '\nPP_JSON_BEGIN\n' + activeJson + '\nPP_JSON_END\n', exit_code: 0 });
                    }
                    if (cmd.indexOf(ppWhitelist.STOCK_WHITELIST_PATH) >= 0 && cmd.indexOf('PP_JSON_BEGIN') >= 0) {
                        ppMounted2 = false;
                        return Promise.resolve({ stdout: 'PP_JSON_BEGIN\n' + validPpStock + '\nPP_JSON_END\n', exit_code: 0 });
                    }
                    if (cmd.indexOf('mount --bind') >= 0) {
                        return Promise.resolve({ stdout: 'OTA_MISMATCH:deadbeef\n', stderr: '', exit_code: 42, timed_out: false });
                    }
                    return Promise.resolve({ stdout: 'MOUNTED=0\nSHA=' + wrtProfile.STOCK_RUNTIME_SHA256 + '\n', exit_code: 0 });
                }
            });

            function postConfig2(obj) {
                return new Promise(function (resolve) {
                    var req = new EventEmitter();
                    req.method = 'POST';
                    var res = {
                        statusCode: 0, body: '', writableEnded: false,
                        writeHead: function (c) { res.statusCode = c; },
                        end: function (b) { res.body = String(b || ''); res.writableEnded = true; resolve(res); }
                    };
                    plugin2.route(req, res, 'config');
                    req.emit('data', Buffer.from(JSON.stringify(obj), 'utf8'));
                    req.emit('end');
                });
            }

            return plugin2.start().then(function (bootRes) {
                assert(bootRes && bootRes.ok === false);
                agentUp = true;
                plugin2.onAgent(true);
                return new Promise(function (resolve) { setTimeout(resolve, 60); });
            }).then(function () {
                assert.strictEqual(startedWatcher, true);
                assert.strictEqual(ppMounted2, true);
                return postConfig2({ wrtDeviceProfile: true });
            }).then(function (rOta) {
                assert.strictEqual(rOta.statusCode, 400);
                assert(rOta.body.indexOf('rc=42') >= 0);
                assert.strictEqual(savedCfg2.wrtDeviceProfile, false);
                return plugin2.stop();
            });
        });
    });

    chain = chain.then(function () {
        return test('index.js POST /config waits for helper configFingerprint sync (prevents stale UI telemetry)', function () {
            var savedCfg3 = {};
            var pollCount = 0;
            var currentFp = 'true|6.00|0.00|false|true|false|bit-exact|auto-mch|full|40|true|33554432|3.00';
            var plugin3 = pluginFactory({
                id: 'audio-bridge',
                dir: __dirname,
                config: {
                    get: function () { return savedCfg3; },
                    set: function (v) { savedCfg3 = v; }
                },
                execute: function (cmd) {
                    if (cmd.indexOf('systemctl is-active ' + helperLib.UNIT_NAME + '.service') >= 0 && cmd.indexOf('NATIVE=') >= 0) {
                        pollCount++;
                        var synced = pollCount >= 3;
                        var effDsp = !synced;
                        var fp = synced ? 'true|0.00|0.00|false|false|false|bit-exact|auto-mch|full|40|true|33554432|3.00' : currentFp;
                        return Promise.resolve({
                            stdout: 'UNIT=active\nNATIVE=inactive\n' + JSON.stringify({
                                state: 'active',
                                musePid: 7777,
                                output: 'tv-speakers',
                                effectiveDsp: effDsp,
                                configFingerprint: fp
                            }) + '\n',
                            exit_code: 0
                        });
                    }
                    if (cmd.indexOf('PP_MOUNTED=') >= 0) {
                        return Promise.resolve({ stdout: 'PP_MOUNTED=1\nPP_JSON_BEGIN\n{"pp_allow_all_HTTP_apps":false}\nPP_JSON_END\n', exit_code: 0 });
                    }
                    if (cmd.indexOf('MOUNTED=') >= 0) {
                        return Promise.resolve({ stdout: 'MOUNTED=0\nSHA=' + wrtProfile.STOCK_RUNTIME_SHA256 + '\n', exit_code: 0 });
                    }
                    return Promise.resolve({ stdout: 'OK\n', exit_code: 0 });
                }
            });

            function postCfg3(obj) {
                return new Promise(function (resolve) {
                    var req = new EventEmitter();
                    req.method = 'POST';
                    var res = {
                        statusCode: 0, body: '', writableEnded: false,
                        writeHead: function (c) { res.statusCode = c; },
                        end: function (b) { res.body = String(b || ''); res.writableEnded = true; resolve(res); }
                    };
                    plugin3.route(req, res, 'config');
                    req.emit('data', Buffer.from(JSON.stringify(obj), 'utf8'));
                    req.emit('end');
                });
            }

            return plugin3.start().then(function () {
                pollCount = 0;
                return postCfg3({ tvParityGainDb: 0, dialogBoostDb: 0, limiterEnabled: false });
            }).then(function (r) {
                var j = JSON.parse(r.body);
                assert.strictEqual(r.statusCode, 200);
                assert.strictEqual(j.helper.effectiveDsp, false, 'POST /config must return synchronized helper telemetry');
                assert(pollCount >= 3, 'expected fingerprint sync polling, got ' + pollCount);
                return plugin3.stop();
            });
        });
    });

    chain.then(function () {
        console.log('\nTEST SUMMARY: ' + passed + ' passed, ' + failed + ' failed');
        process.exit(failed > 0 ? 1 : 0);
    });
}

runAll();
