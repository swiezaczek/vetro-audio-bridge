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
        return test('manifest.json uses migrated audio-bridge v1.5.3-beta.1-hdmi identity', function () {
            var m = JSON.parse(fs.readFileSync(path.join(__dirname, 'manifest.json'), 'utf8'));
            assert.strictEqual(m.id, 'audio-bridge');
            assert.strictEqual(m.name, 'Lossless Audio Bridge');
            assert.strictEqual(m.version, '1.5.3-beta.1-hdmi');
            assert.strictEqual(m.ui && m.ui.label, 'Audio Bridge');
            assert.strictEqual(m.controlCenter && m.controlCenter.label, 'Audio Bridge');
            assert(ui.renderPage().indexOf('v' + m.version) >= 0, 'ui.js default fallback version must match manifest.json');
            var pVer = pluginFactory({ id: 'audio-bridge', dir: __dirname, config: { get: function () { return {}; }, set: function () {} } });
            assert.strictEqual(pVer.status().version, m.version, 'index.js VERSION must match manifest.json');
        });
    });

    chain = chain.then(function () {
        return test('ES5 Node 4.4.3 syntax & lint check on all Shard JS files', function () {
            var jsFiles = ['index.js', 'config.js', 'helper-manager.js', 'pp-whitelist.js', 'wrt-profile.js', 'diagnostics.js', 'ui.js'];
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
            assert(path.basename(res.outFile) === 'audio-bridge-1.5.3-beta.1-hdmi.vplugin', 'unexpected vplugin filename: ' + res.outFile);
            assert(res.bundleBytes < 512 * 1024, 'bundle exceeds 512 KB Vetro limit: ' + res.bundleBytes);
            assert(528384 - res.bundleBytes > 90 * 1024, 'bundle headroom below 90 KB target: ' + (528384 - res.bundleBytes) + ' B');
            assert(res.fileCount === pack.PLUGIN_FILES.length, 'unexpected file count');
            assert(pack.PLUGIN_FILES.indexOf('scripts/verify_hdmi_dump.py') < 0, 'verify_hdmi_dump.py must stay excluded from .vplugin');
            assert(res.helperInfo && res.helperInfo.dllBytes > 8000, 'helper DLL too small');
        });
    });

    chain = chain.then(function () {
        return test('.NET Core 3.1 (rollForward Major) helper --self-test passes (Trampoline, Breakthrough B, ELF32/64, OutputDetector)', function () {
            var dotnet = pack.resolveDotnetExe();
            var dll = path.join(__dirname, 'helper', 'bin', 'Release', 'netcoreapp3.1', 'audio-bridge.dll');
            var r = childProcess.spawnSync(dotnet, ['--roll-forward', 'Major', dll, '--self-test'], {
                encoding: 'utf8'
            });
            assert.strictEqual(r.status, 0, 'self-test failed: ' + r.stdout + '\n' + r.stderr);
            var m = JSON.parse(fs.readFileSync(path.join(__dirname, 'manifest.json'), 'utf8'));
            var parsed = helperLib.parseJsonLine(r.stdout);
            assert(parsed && parsed.ok === true && parsed.selfTest === 'PASS', 'unexpected self-test JSON: ' + r.stdout);
            assert.strictEqual(parsed.version, m.version, 'helper --self-test version must match manifest.json');
            assert.strictEqual(parsed.patches, 37);
            assert.strictEqual(parsed.regionBytes, 2474);
            assert.strictEqual(parsed.hdrBytes, 1312);
            assert.strictEqual(parsed.mmpcmCaveBytes, 76);
            assert.strictEqual(parsed.singlePageHdr, true);
            assert.strictEqual(parsed.tier1LiveProbe, true);
            assert.strictEqual(parsed.option2a, true);
            assert.strictEqual(parsed.semanticDiscovery, true);
            assert.strictEqual(parsed.hdmiPassthroughFoundation, true);
        });
    });

    chain = chain.then(function () {
        return test('Dedicated host C# test suite (helper-tests/AudioBridge.Tests) passes full unit, mock, auto-HPD, sem-sync & PontusM/RheaL/RheaM tests', function () {
            var dotnet = pack.resolveDotnetExe();
            var csproj = path.join(__dirname, 'helper-tests', 'AudioBridge.Tests.csproj');
            var b = childProcess.spawnSync(dotnet, ['build', csproj, '-c', 'Release', '--nologo'], {
                cwd: __dirname,
                encoding: 'utf8'
            });
            assert.strictEqual(b.status, 0, 'helper-tests build failed:\n' + b.stdout + '\n' + b.stderr);
            var testDll = path.join(__dirname, 'helper-tests', 'bin', 'Release', 'netcoreapp3.1', 'AudioBridge.Tests.dll');
            var r = childProcess.spawnSync(dotnet, ['--roll-forward', 'Major', testDll], {
                encoding: 'utf8'
            });
            assert.strictEqual(r.status, 0, 'helper-tests failed:\n' + r.stdout + '\n' + r.stderr);
            var m = JSON.parse(fs.readFileSync(path.join(__dirname, 'manifest.json'), 'utf8'));
            var parsed = helperLib.parseJsonLine(r.stdout);
            assert(parsed && parsed.ok === true && parsed.selfTest === 'PASS', 'unexpected host test JSON: ' + r.stdout);
            assert.strictEqual(parsed.version, m.version, 'AudioBridge.Tests version must match manifest.json');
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
                '    m = re.search(r"byte\\[\\]\\s+" + name + r"\\s*=\\s*(?:Convert|Compat)\\.FromHexString\\(([^;]+)\\);", src, re.S)',
                '    assert m, f"missing {name}"',
                '    hex_str = "".join(re.findall(r"\\"([0-9A-Fa-f]+)\\"", m.group(1)))',
                '    return bytes.fromhex(hex_str)',
                'md = Cs(CS_ARCH_ARM, CS_MODE_THUMB)',
                'for name, base, expected_len in [("Code3B", 0x1393e0, 186), ("CodeAutoplugAc3", 0x13949c, 68), ("Code3A", 0x1394e0, 56), ("CodeWaitMmpcm", 0x139518, 38), ("CodeIni", 0x139540, 60), ("CodeTrackCap", 0x13957c, 18), ("CodeTrackInfoCap", 0x139590, 12), ("CodeSetArgDup", 0x139ac0, 34), ("Code3BHelper", 0x139ae4, 180), ("AttachProbe", 0x139b9c, 112), ("CodeProbe", 0x139c10, 378)]:',
                '    b = parse_arr(name)',
                '    assert len(b) == expected_len, f"{name} len {len(b)} != {expected_len}"',
                '    code_slice = b[:52] if name == "CodeAutoplugAc3" else b',
                '    insns = list(md.disasm(code_slice, base))',
                '    dec_bytes = sum(i.size for i in insns)',
                '    assert dec_bytes == len(code_slice), f"{name} undecoded bytes {dec_bytes} != {len(code_slice)}"',
                '    txt = "\\n".join(f"{i.address:#x}: {i.mnemonic} {i.op_str}" for i in insns)',
                '    if name == "Code3B":',
                '        assert "addw sb, r7, #0x4e0" in txt, "Code3B must read 5-slot CreateTable at HDR+0x4e0"',
                '    if name == "CodeAutoplugAc3":',
                '        assert txt.count("blx #0x228c8") == 2, "CodeAutoplugAc3 must call strstr@plt twice (x-ac3 & x-eac3)"',
                '        assert txt.count("cmp r1, #0x5f") == 2, "CodeAutoplugAc3 must guard against both audio/x-ac3_tz and audio/x-eac3_tz"',
                '        assert "b.w #0xb85b8" in txt and "b.w #0xb860c" in txt, "CodeAutoplugAc3 must branch back to block/skip"',
                '        assert b[52:60] == b"x-ac3\\x00\\x00\\x00" and b[60:68] == b"x-eac3\\x00\\x00", "CodeAutoplugAc3 string table mismatch"',
                '    if name == "CodeProbe":',
                '        assert txt.count("dmb") >= 2, "CodeProbe must contain >= 2 dmb ish barriers for 3-step seqlock"',
                '        assert "#0x10c" in txt, "CodeProbe must call klass->set_caps at +0x10c"',
                '        assert "pop.w" in txt and "pc" in txt, "CodeProbe must return GST_PAD_PROBE_OK via pop.w {.., pc}"',
                '    if name == "CodeIni":',
                '        assert "str r2, [r3, #0x10]" in txt, "CodeIni must also write http_max_size_bytes at +0x2678 ([r3, #0x10])"',
                '    if name == "Code3BHelper":',
                '        assert "str r6, [r3]" not in txt, "Code3BHelper must not overwrite *swChPtr (leave active-track CodeProbe as sole writer)"',
                '        assert "movs r2, #1" in txt, "Code3BHelper must pass odd initial lastGen=1 to AttachProbe so active-track CodeProbe populates *swChPtr on buffer #1"',
                '    if name == "AttachProbe":',
                '        assert "movs r1, #0x10" in txt, "AttachProbe must pass GST_PAD_PROBE_TYPE_BUFFER == 0x10"',
                '        assert "movs r1, #4" not in txt, "AttachProbe must never pass 0x04 (DATA_DOWNSTREAM)"',
                'retired = parse_arr("CodeProbeRetiredStub")',
                'assert len(retired) == 18, f"CodeProbeRetiredStub len {len(retired)} != 18"',
                'ret_ins = list(md.disasm(retired, 0x139c10))',
                'assert sum(i.size for i in ret_ins) == 18, "CodeProbeRetiredStub undecoded bytes"',
                'ret_txt = "\\n".join(f"{i.address:#x}: {i.mnemonic} {i.op_str}" for i in ret_ins)',
                'assert "nop" in ret_txt and "movs r0, #2" in ret_txt and "bx lr" in ret_txt, f"CodeProbeRetiredStub invalid: {ret_txt}"',
                'm_ap = re.search(r"new\\(\\"mmf_autoplug_truehd_noini\\"[^;]*?H\\(\\"([0-9A-Fa-f]+)\\"\\)\\s*,\\s*H\\(\\"([0-9A-Fa-f]+)\\"\\)\\s*\\)", src, re.S)',
                'assert m_ap, "mmf_autoplug_truehd_noini missing"',
                'ap_rep = bytes.fromhex(m_ap.group(2))',
                'assert len(ap_rep) == 84, f"autoplug replacement len {len(ap_rep)} != 84"',
                'ap_ins = list(md.disasm(ap_rep[:48], 0x0b8564))',
                'assert sum(i.size for i in ap_ins) == 48, "autoplug code undecoded bytes"',
                'ap_txt = "\\n".join(f"{i.address:#x}: {i.mnemonic} {i.op_str}" for i in ap_ins)',
                'assert ap_txt.count("blx #0x228c8") == 1, "autoplug inline must call strstr@plt once (true-hd)"',
                'assert "b.w #0x13949c" in ap_txt, "autoplug inline must branch to CodeAutoplugAc3 @ 0x13949c"',
                'assert ap_rep[48:52] == bytes.fromhex("1C110800"), "HDR+0x104 PC-rel offset mismatch"',
                'assert ap_rep[52:60] == b"true-hd\\x00"',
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
        return test('config.js clamps bounds and handles soundMode, cinemaStyle, presets, external eARC, extraDialog, VOD buffer', function () {
            var c = configLib.normalize({
                soundMode: 'bogus',
                cinemaStyle: 'bogus',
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
            assert.strictEqual(c.soundMode, 'cinema');
            assert.strictEqual(c.cinemaStyle, 'spatial-ai');
            assert.strictEqual(configLib.DEFAULTS.cinemaStyle, 'spatial-ai');
            assert.strictEqual(configLib.DEFAULTS.ac3DialogBoost, true);
            assert.strictEqual(configLib.DEFAULTS.eac3DialogBoost, false);
            assert.strictEqual(configLib.DEFAULTS.fastRenderingMs, 60, 'fastRenderingMs default must be 60 ms (DEC0 pre-buffer with unlimited max-lateness)');
            assert.strictEqual(configLib.DEFAULTS.httpMaxRingBufferBytes, 67108864, 'httpMaxRingBufferBytes default must be 64 MB');
            assert.strictEqual(configLib.DEFAULTS.httpBufferingTimeSec, 5.0, 'httpBufferingTimeSec default must be 5.0 s');
            assert.strictEqual(c.tvParityGainDb, 9);
            assert.strictEqual(c.dialogBoostDb, 0);
            assert.strictEqual(c.extraDialog, false);
            assert.strictEqual(c.nightMode, false);
            assert.strictEqual(c.fastRenderingMs, 80, 'fastRenderingMs must never exceed 80 ms');
            assert.strictEqual(c.earcDspMode, 'bit-exact');
            assert.strictEqual(c.outputMode, 'auto-mch');
            assert.strictEqual(c.tvDspGuardMode, 'full');
            assert.strictEqual(c.httpMaxRingBufferBytes, 5242880);
            assert.strictEqual(c.httpBufferingTimeSec, 5);
            assert.strictEqual(configLib.normalize({ httpMaxRingBufferBytes: 268435456 }).httpMaxRingBufferBytes, 134217728, 'httpMaxRingBufferBytes max clamp must be 128 MB');
            assert.strictEqual(configLib.normalize({ httpBufferingTimeSec: 30 }).httpBufferingTimeSec, 15, 'httpBufferingTimeSec max clamp must be 15.0 s');
            assert.strictEqual(c.routeHttpToMuse, true, 'routeHttpToMuse must default to true');
            assert.strictEqual(configLib.normalize({ routeHttpToMuse: false }).routeHttpToMuse, false);
            assert.strictEqual(configLib.normalize({ outputMode: 'stereo-downmix', tvDspGuardMode: 'keep-tone', cinemaStyle: 'pure' }).cinemaStyle, 'pure');
            assert.strictEqual(configLib.normalize({ cinemaStyle: 'spatial-ai' }).cinemaStyle, 'spatial-ai');
            assert.strictEqual(configLib.normalize({ cinemaStyle: 'spatial-smooth' }).cinemaStyle, 'spatial-smooth');
            assert.strictEqual(configLib.normalize({ cinemaStyle: '3d-surround' }).cinemaStyle, '3d-surround');
            assert.strictEqual(configLib.normalize({ cinemaStyle: 'amplify-3d' }).cinemaStyle, 'amplify-3d');
            assert.deepStrictEqual(configLib.VALID_CINEMA_STYLES, ['spatial-ai', 'spatial-smooth', 'amplify-3d', 'living-room', '3d-surround', 'pure']);
            assert.strictEqual(configLib.normalize({ tvDspGuardMode: 'keep-tone' }).tvDspGuardMode, 'keep-tone');
            assert.strictEqual(c.wrtDeviceProfile, false, 'non-boolean must stay false');
            assert.strictEqual(c.ac3DialogBoost, true, 'ac3DialogBoost must default to true');
            assert.strictEqual(configLib.normalize({ ac3DialogBoost: false }).ac3DialogBoost, false);
            assert.strictEqual(c.eac3DialogBoost, false, 'eac3DialogBoost must default to false');
            assert.strictEqual(configLib.normalize({ eac3DialogBoost: true }).eac3DialogBoost, true);

            // Legacy v1.0.0 migration inference when soundMode is omitted
            assert.strictEqual(configLib.normalize({ nightMode: true }).soundMode, 'night');
            assert.strictEqual(configLib.normalize({ tvParityGainDb: 0, dialogBoostDb: 0, limiterEnabled: false }).soundMode, 'original');
            assert.strictEqual(configLib.normalize({ dialogBoostDb: 6 }).soundMode, 'dialog');

            // SoundMode presets MUST NOT touch enabled (independent axis) & MUST be 100% deterministic
            var pCin = configLib.presetForId('preset.cinema');
            var pDlg = configLib.presetForId('preset.dialog');
            var pMax = configLib.presetForId('preset.maxdialog');
            var pNgt = configLib.presetForId('preset.night');
            var pOrg = configLib.presetForId('preset.original');
            assert.strictEqual(pCin.enabled, undefined);
            assert.strictEqual(pDlg.enabled, undefined);
            assert.strictEqual(pMax.enabled, undefined);
            assert.strictEqual(pNgt.enabled, undefined);
            assert.strictEqual(pOrg.enabled, undefined);
            assert.strictEqual(pCin.extraDialog, false);
            assert.strictEqual(pCin.tvDspGuardMode, undefined, 'presetForId must preserve tvDspGuardMode');
            assert.strictEqual(pDlg.tvDspGuardMode, undefined, 'presetForId must preserve tvDspGuardMode');
            assert.strictEqual(pMax.tvDspGuardMode, undefined, 'presetForId must preserve tvDspGuardMode');
            assert.strictEqual(pNgt.tvDspGuardMode, undefined, 'presetForId must preserve tvDspGuardMode');
            assert.strictEqual(pNgt.tvParityGainDb, 6, 'Night preset must use tvParityGainDb=6 for SW/HW loudness parity');
            assert.strictEqual(pNgt.dialogBoostDb, 3);
            assert.strictEqual(pMax.dialogBoostDb, 9);
            assert.strictEqual(pOrg.soundMode, 'original');
            assert.strictEqual(pOrg.tvParityGainDb, 6);
            assert.strictEqual(configLib.presetForId('preset.bitexact').soundMode, 'original');

            assert.strictEqual(configLib.activePresetId(configLib.normalize(pCin)), 'preset.cinema');
            assert.strictEqual(configLib.activePresetId(configLib.normalize({ enabled: true, soundMode: 'cinema', extraDialog: true })), 'preset.cinema');
            assert.strictEqual(configLib.activePresetId(configLib.normalize(pDlg)), 'preset.dialog');
            assert.strictEqual(configLib.activePresetId(configLib.normalize(pMax)), 'preset.maxdialog');
            assert.strictEqual(configLib.activePresetId(configLib.normalize({ enabled: true, soundMode: 'dialog', dialogBoostDb: 6, extraDialog: true })), 'preset.maxdialog');
            assert.strictEqual(configLib.activePresetId(configLib.normalize(pNgt)), 'preset.night');
            assert.strictEqual(configLib.activePresetId(configLib.normalize(pOrg)), 'preset.original');
            assert.strictEqual(configLib.activePresetId(configLib.normalize(configLib.presetForId('preset.off'))), 'preset.off');

            // External preset determinism: clicking night -> cinema or dialog -> cinema yields identical config
            var earcCin = configLib.normalize(configLib.presetForId('preset.cinema', { output: 'earc' }));
            assert.strictEqual(earcCin.earcDspMode, 'bit-exact');
            var earcDialog = configLib.normalize(configLib.presetForId('preset.dialog', { output: 'earc' }));
            assert.strictEqual(earcDialog.earcDspMode, 'keep-dsp');
            assert.strictEqual(configLib.activePresetId(earcDialog), 'preset.dialog');
            var earcMax = configLib.normalize(configLib.presetForId('preset.maxdialog', { output: 'earc' }));
            assert.strictEqual(earcMax.earcDspMode, 'keep-dsp');
            assert.strictEqual(earcMax.dialogBoostDb, 9);
            assert.strictEqual(configLib.activePresetId(earcMax), 'preset.maxdialog');
            var earcNight = configLib.normalize(configLib.presetForId('preset.night', { output: 'earc' }));
            assert.strictEqual(earcNight.earcDspMode, 'keep-dsp');
            assert.strictEqual(configLib.activePresetId(earcNight), 'preset.night');
            var earcOrig = configLib.normalize(configLib.presetForId('preset.original', { output: 'earc' }));
            assert.strictEqual(earcOrig.earcDspMode, 'bit-exact');
            assert.strictEqual(configLib.activePresetId(earcOrig), 'preset.original');

            // isExternalOutput: authoritative speakerSelection === 0 beats stale ALSA flags; wifi-symphony is external
            assert.strictEqual(configLib.isExternalOutput({ speakerSelection: 0, symphonyOn: true, earcOn: true, arcOn: true, wifiConnected: true, btKernelOut: true, externalSpeaker: true }), false);
            assert.strictEqual(configLib.isExternalOutput({ speakerSelection: 8, symphonyOn: true }), true);
            assert.strictEqual(configLib.isExternalOutput('wifi-symphony'), true);
            assert.strictEqual(configLib.isExternalOutput('tv-speakers'), false);
        });
    });

    chain = chain.then(function () {
        return test('Bug Fix #4 & AVOC Safety: ExecStopPost 7-band EQ snippet uses $* (quote/backslash-free) and ZERO forbidden AVOC calls in codebase', function () {
            var snip = helperLib.buildRestoreTvDspSnippet();
            assert.strictEqual(snip.indexOf('"'), -1, 'ExecStopPost snippet must be double-quote-free');
            assert.strictEqual(snip.indexOf("'"), -1, 'ExecStopPost snippet must be single-quote-free');
            assert.strictEqual(snip.indexOf('\\'), -1, 'ExecStopPost snippet must be backslash-free');
            assert(snip.indexOf('AvOutputControl $*;') >= 0, 'f() must use $* for 4/5-arg Get7bandEqualizer/Set7bandEqualizer');
            assert(snip.indexOf('$(f $*)') >= 0, 'g() must use $* for 4-arg Get7bandEqualizer');
            assert(snip.indexOf('Get7bandEqualizer uu $b 1') >= 0, 'snippet must read stock DB EQ band via uu $b 1');
            assert(snip.indexOf('Get7bandEqualizer uu $b 0') >= 0, 'snippet must read live RAM EQ band via uu $b 0');
            assert(snip.indexOf('Set7bandEqualizer iii $b $de 0') >= 0, 'snippet must restore RAM-only EQ band via iii $b $de 0');
            assert(snip.indexOf('dnse.3d.sound.enable.$') >= 0, 'snippet must anchor dnse 3d sound enable');
            assert(snip.indexOf('dnse.ai.sound.$') >= 0, 'snippet must anchor dnse ai sound (numid=172)');
            assert(snip.indexOf('0,0,0,0,0,0,0,0') >= 0, 'snippet must reset dnse ai sound to 0,0,0,0,0,0,0,0');
            assert(snip.indexOf('dnse.3d.sound.enable.$') < snip.indexOf('SetAiAudioSceneBased'), 'Hard Interlock: 3D=off must run BEFORE SetAiAudioSceneBased');
            var tvGuardSrc = fs.readFileSync(path.join(__dirname, 'helper', 'TvDspGuard.cs'), 'utf8');
            assert(tvGuardSrc.indexOf('(!target3d || willTouchSm || targetAi != 0)') >= 0, 'Hard Interlock: ApplyGuardLocked must force 3D=off before any SoundMode/AI=1 transition');
            assert(tvGuardSrc.indexOf('sb.Append("sleep 0.35; ");') >= 0, 'ApplyGuardLocked must use 0.35s settle delay after SetSoundMode');
            assert(tvGuardSrc.indexOf('IsOutputFreshSinceApply(') >= 0, 'TvDspGuard must gate output drift checks on post-apply probe freshness');
            assert(tvGuardSrc.indexOf('HasLiveAvocDrift(') >= 0, 'TvDspGuard must perform live drift detection for SM, AV, EQ, SCN, 3D');
            assert(tvGuardSrc.indexOf('SetSoundMode uu {targetSm}') < tvGuardSrc.indexOf('SetAutoVolume uu {targetAv}'), 'ApplyGuardLocked must apply SetAutoVolume AFTER SetSoundMode settle');
            assert(tvGuardSrc.indexOf('DescribeLiveAvocDrift(') >= 0, 'TvDspGuard must implement DescribeLiveAvocDrift for ALSA vs AVOC desync detection');
            assert(tvGuardSrc.indexOf('StreamSettleDelayMs = 600') >= 0, 'TvDspGuard must schedule 600ms stream-open settle recheck');
            assert(tvGuardSrc.indexOf('DetectStreamTransition(') >= 0, 'TvDspGuard must detect stream open / path / codec transitions');
            assert(tvGuardSrc.indexOf('BuildApplyPlan(') >= 0, 'TvDspGuard must expose pure BuildApplyPlan for bounce-healing verification');
            assert(tvGuardSrc.indexOf('MaxEvents = 20') >= 0, 'TvDspGuard must maintain 20-entry RAM-only event ring buffer');
            assert(tvGuardSrc.indexOf('exit $err') >= 0, 'TvDspGuard apply/restore shell scripts must propagate busctl/amixer write failures');
            var odSrcCheck = fs.readFileSync(path.join(__dirname, 'helper', 'OutputDetector.cs'), 'utf8');
            assert(odSrcCheck.indexOf("name=dnse auto vol") >= 0 && odSrcCheck.indexOf('AVALSA|') >= 0, 'OutputDetector must probe hardware ALSA dnse auto vol');
            assert(odSrcCheck.indexOf("name=sound mode") >= 0 && odSrcCheck.indexOf('SMALSA|') >= 0, 'OutputDetector must probe hardware ALSA sound mode');
            assert(odSrcCheck.indexOf('RunShellResult(') >= 0 && odSrcCheck.indexOf('record ShellResult(') >= 0, 'OutputDetector must report structured ShellResult timeouts/failures');
            var naSrcCheck = fs.readFileSync(path.join(__dirname, 'helper', 'NativeAlsa.cs'), 'utf8');
            assert(naSrcCheck.indexOf('snd_ctl_elem_value_set_numid') >= 0 && naSrcCheck.indexOf('_elemCache') >= 0, 'NativeAlsa must cache ALSA numids for O(1) zero-malloc reads');
            assert(naSrcCheck.indexOf('enum AlsaWakeKind') >= 0 && naSrcCheck.indexOf('class AlsaWakeCoalescer') >= 0 && naSrcCheck.indexOf('ClassifyControl(') >= 0 && naSrcCheck.indexOf('probeStartedUtc') >= 0, 'NativeAlsa must classify, coalesce, and stale-probe-guard ALSA wake events');
            assert(odSrcCheck.indexOf('NativeReadlink') >= 0 && odSrcCheck.indexOf('FastSpeakerSelectionCacheMs') >= 0, 'OutputDetector must use cached speaker selection and direct libc readlink');
            assert(odSrcCheck.indexOf('BoostHttpStreamingThreads') >= 0 && odSrcCheck.indexOf('NativeSetPriority') >= 0 && odSrcCheck.indexOf('NativeSchedSetScheduler') >= 0 && odSrcCheck.indexOf('SCHED_RR') >= 0, 'OutputDetector must boost mmhttpsrc/http_streaming threads to SCHED_RR with nice fallback');
            assert(tvGuardSrc.indexOf('NativeDriftCheckIntervalMs = 15000') >= 0, 'TvDspGuard must throttle native drift checks to 15s');
            assert(tvGuardSrc.indexOf('if (standalone)\r\n            {\r\n                int? fastSpk = OutputDetector.TryGetFastSpeakerSelection();') >= 0 ||
                   tvGuardSrc.indexOf('if (standalone)\n            {\n                int? fastSpk = OutputDetector.TryGetFastSpeakerSelection();') >= 0,
                   'TvDspGuard.Update hot path must use cached TryGetFastSpeakerSelection() (never forceRefresh: true on every 250 ms tick)');
            var progSrcCheck = fs.readFileSync(path.join(__dirname, 'helper', 'Program.cs'), 'utf8');
            assert(progSrcCheck.indexOf('alsaMonitor.IsActive ? 15000 : 3000') >= 0, 'Program.cs RunWatch must use 15s event-driven probe cadence when ALSA monitor is active');
            assert(progSrcCheck.indexOf('alsaCoalescer.Evaluate(') >= 0 && progSrcCheck.indexOf('alsaDecision.ShouldFullSinkScan') >= 0 && progSrcCheck.indexOf('alsaDecision.ShouldProbe') >= 0, 'Program.cs RunWatch must route ALSA wakes through AlsaWakeCoalescer');
            assert(progSrcCheck.indexOf('else if (needFullSinkScan || prevMmpcmOpen || prevHwComprOpen)') >= 0, 'Program.cs RunWatch must skip idle full /proc/<pid>/fd sink scans between intervals');
            assert(progSrcCheck.indexOf('openMonitor.SupportsEventFdWake ? -1 : 500') >= 0 && progSrcCheck.indexOf('mmpcmWakeEvent') >= 0 && progSrcCheck.indexOf('lastFallbackScanUtc') >= 0, 'Program.cs mmpcm-watch must park on mmpcmWakeEvent / eventfd-backed infinite inotify wait');
            assert(progSrcCheck.indexOf('System.Linq.Expressions') < 0 && progSrcCheck.indexOf('PosixSignalBridge') >= 0, 'Program.cs must register POSIX signals without System.Linq.Expressions/Reflection.Emit');
            assert(odSrcCheck.indexOf('libvconf.so.0') >= 0 && odSrcCheck.indexOf('vconf_get_int') >= 0, 'OutputDetector must prefer libvconf.so.0 over libcapi-media-sound-manager-tv.so.0');
            assert(odSrcCheck.indexOf('NativeReaddir64') >= 0 && odSrcCheck.indexOf('NativeReadlinkAt') >= 0 && odSrcCheck.indexOf('NativeFAccessAt') >= 0, 'OutputDetector must use zero-alloc libc opendir/readdir64/readlinkat/faccessat');
            assert(naSrcCheck.indexOf('snd_ctl_poll_descriptors') >= 0 && naSrcCheck.indexOf('eventfd') >= 0, 'NativeAlsa AlsaEventMonitor must use poll + eventfd for zero idle wakeups');
            assert(helperLib.RUNTIME_CONFIG_JSON.indexOf('"System.GC.ConserveMemory": 9') >= 0 && helperLib.RUNTIME_CONFIG_JSON.indexOf('"System.Runtime.TieredCompilation": false') >= 0, 'helper-manager.js must enable GC.ConserveMemory=9 and disable TieredCompilation');
            var mpSrcCheck = fs.readFileSync(path.join(__dirname, 'helper', 'MusePatcher.cs'), 'utf8');
            assert(mpSrcCheck.indexOf('File.ReadLines($"/proc/{pid}/maps")') >= 0, 'MusePatcher must stream /proc/<pid>/maps with File.ReadLines');
            assert(mpSrcCheck.indexOf('ResolveSymbolsFromFile') >= 0, 'MusePatcher must resolve GStreamer/GLib symbols via zero-LOH ElfInspector.ResolveSymbolsFromFile without dlopen');

            // Execute snippet in real POSIX sh with mock vconftool/amixer/busctl (TV Speakers + External Speaker)
            var shBin = fs.existsSync('/bin/sh') ? '/bin/sh' : 'C:\\Program Files\\Git\\bin\\sh.exe';
            if (fs.existsSync(shBin)) {
                var rSyn = childProcess.spawnSync(shBin, ['-n', '-c', snip], { encoding: 'utf8' });
                assert.strictEqual(rSyn.status, 0, 'ExecStopPost snippet failed POSIX sh -n syntax check: ' + rSyn.stderr);

                var logFile = path.join(os.tmpdir(), 'vab_execstop_' + process.pid + '_' + Date.now() + '.log').replace(/\\/g, '/');
                function runSnipMock(spkVal, aiDbVal, scLiveVal, smLiveVal) {
                    var aiVal = aiDbVal === undefined ? 1 : aiDbVal;
                    var scVal = scLiveVal || 'values=0,0,0,0';
                    var smLive = smLiveVal === undefined ? 1 : smLiveVal;
                    var shScript = [
                        'vconftool(){ echo "file/private/sound/feature/SpeakerSelection, value = ' + spkVal + ' (int)"; }',
                        'amixer(){ if [ "$3" = controls ]; then echo "numid=188,iface=MIXER,name=\'dnse 3d sound enable\'"; echo "numid=173,iface=MIXER,name=\'dnse scene info\'"; echo "numid=172,iface=MIXER,name=\'dnse ai sound\'"; elif [ "$3" = cset ]; then echo "AMIXER_CSET:$4:$5" >> "' + logFile + '"; else echo "  : ' + scVal + '"; fi; }',
                        'busctl(){ shift 5; echo "CALL:$*" >> "' + logFile + '"; case "$1|$2|$3|$4" in',
                        '  "GetSoundMode|u|1|") echo "ui 5 0";;',
                        '  "GetSoundMode|u|0|") echo "ui ' + smLive + ' 0";;',
                        '  "GetAutoVolume|u|1|") echo "ui 0 0";;',
                        '  "GetAutoVolume|u|0|") echo "ui 1 0";;',
                        '  "GetAiAudioSceneBased|||") echo "ii ' + aiVal + ' 0";;',
                        '  "Get7bandEqualizer|uu|3|1") echo "ii 50 0";;',
                        '  "Get7bandEqualizer|uu|3|0") echo "ii 55 0";;',
                        '  "Get7bandEqualizer|uu|4|1") echo "ii 50 0";;',
                        '  "Get7bandEqualizer|uu|4|0") echo "ii 60 0";;',
                        '  "Get7bandEqualizer|uu|5|1") echo "ii 50 0";;',
                        '  "Get7bandEqualizer|uu|5|0") echo "ii 55 0";;',
                        '  Get7bandEqualizer*) echo "ii 50 0";;',
                        '  *) echo "i 0";;',
                        'esac; }',
                        'sleep(){ echo "SLEEP:$1" >> "' + logFile + '"; }',
                        'rm -f "' + logFile + '"',
                        snip,
                        '[ -f "' + logFile + '" ] && cat "' + logFile + '" || true',
                        'rm -f "' + logFile + '"'
                    ].join('\n');
                    var rRun = childProcess.spawnSync(shBin, ['-c', shScript], { encoding: 'utf8' });
                    assert.strictEqual(rRun.status, 0, 'ExecStopPost snippet run failed: ' + rRun.stderr);
                    return String(rRun.stdout || '');
                }

                var outTv = runSnipMock(0, 1);
                var idx3dOff = outTv.indexOf('AMIXER_CSET:numid=188:off');
                var idxAiOn = outTv.indexOf('CALL:SetAiAudioSceneBased ii 1 0');
                assert(idx3dOff >= 0 && idxAiOn > idx3dOff, 'Hard Interlock: ExecStopPost MUST set numid=188 (dnse 3d) off BEFORE SetAiAudioSceneBased ii 1 0');
                assert(outTv.indexOf('CALL:SetSoundMode uu 5 0') >= 0, 'must restore SoundMode');
                assert(outTv.indexOf('CALL:SetAutoVolume uu 0 0') >= 0, 'must restore AutoVolume');
                assert(outTv.indexOf('CALL:SetAiAudioSceneBased ii 1 0') >= 0, 'must restore AiAudioSceneBased=1');
                assert(outTv.indexOf('CALL:Set7bandEqualizer iii 3 50 0') >= 0, 'must restore EQ band 3');
                assert(outTv.indexOf('CALL:Set7bandEqualizer iii 4 50 0') >= 0, 'must restore EQ band 4');
                assert(outTv.indexOf('CALL:Set7bandEqualizer iii 5 50 0') >= 0, 'must restore EQ band 5');
                assert.strictEqual(outTv.indexOf('CALL:Set7bandEqualizer iii 0'), -1, 'must NOT write unchanged EQ band 0');
                assert(outTv.indexOf('AMIXER_CSET:numid=172:0,0,0,0,0,0,0,0') >= 0, 'must reset numid=172 (dnse ai sound) to 0,0,0,0,0,0,0,0');

                // Even when DbAi=0 (stock Standard without AI), live Max Dialog AI (values=1,...) must restore AI=0 both when SM settled (t=1) and when SM was already equal (t=0)
                var outTvAiZeroT0 = runSnipMock(0, 0, 'values=1,294649856,543,0', 5);
                assert(outTvAiZeroT0.indexOf('CALL:SetAiAudioSceneBased ii 0 0') >= 0, 'must restore AiAudioSceneBased=0 when live scene=1 and SM unchanged');

                // Bug F: even when DbAi=0, SetSoundMode must still settle via sleep 0.35 before SetAutoVolume & Set7bandEqualizer
                var outTvNoAi = runSnipMock(0, 0);
                var idxSm = outTvNoAi.indexOf('CALL:SetSoundMode uu 5 0');
                var idxSlp = outTvNoAi.indexOf('SLEEP:0.35');
                var idxAv = outTvNoAi.indexOf('CALL:SetAutoVolume uu 0 0');
                var idxEq = outTvNoAi.indexOf('CALL:Set7bandEqualizer iii 3 50 0');
                assert(idxSm >= 0 && idxSlp > idxSm && idxAv > idxSlp && idxEq > idxSlp, 'SetSoundMode must settle via sleep 0.35 before SetAutoVolume and Set7bandEqualizer when DbAi=0');

                var outExt = runSnipMock(2, 1);
                assert.strictEqual(outExt.indexOf('CALL:'), -1, 'external SpeakerSelection=2 must make ZERO AVOC calls');
                assert.strictEqual(outExt.indexOf('AMIXER_CSET:'), -1, 'external SpeakerSelection=2 must make ZERO DNSE amixer calls');

                var outQsymph = runSnipMock(8, 1);
                assert.strictEqual(outQsymph.indexOf('CALL:'), -1, 'Q-Symphony SpeakerSelection=8 must make ZERO AVOC calls');
                assert.strictEqual(outQsymph.indexOf('AMIXER_CSET:'), -1, 'Q-Symphony SpeakerSelection=8 must NOT touch DNSE 3d or ai sound');
            }

            // Verify ZERO forbidden AVOC/ALSA calls exist anywhere in source code (excluding comments that say NEVER)
            var srcFiles = [
                'index.js', 'config.js', 'helper-manager.js', 'ui.js',
                path.join('helper', 'TvDspGuard.cs'),
                path.join('helper', 'OutputDetector.cs'),
                path.join('helper', 'Program.cs'),
                path.join('helper', 'Trampoline.cs')
            ];
            var forbiddenCalls = ['Reset7bandEqualizer', 'SetDolbyDigitalComp', 'SetDialogClarity', 'numid=179', 'numid=195', 'numid=213', 'numid=76'];
            for (var i = 0; i < srcFiles.length; i++) {
                var txt = fs.readFileSync(path.join(__dirname, srcFiles[i]), 'utf8');
                // Strip single-line comments so explanatory "NEVER call Reset7bandEqualizer" comments don't trigger false positives
                var noComments = txt.replace(/\/\/[^\n]*/g, '');
                for (var j = 0; j < forbiddenCalls.length; j++) {
                    assert.strictEqual(
                        noComments.indexOf(forbiddenCalls[j]),
                        -1,
                        srcFiles[i] + ' must NEVER call ' + forbiddenCalls[j]
                    );
                }
            }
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
            assert.deepStrictEqual(stStock, {
                available: true,
                path: ppWhitelist.STOCK_WHITELIST_PATH,
                mounted: false,
                isStock: true,
                ppAllowAllHttpApps: true,
                reason: ''
            });

            var stMounted = ppWhitelist.parseStatusOutput('PP_PATH=/etc/multimedia/models/plusplayer_whitelist_conf.ini\nPP_MOUNTED=1\nPP_JSON_BEGIN\n' + res.source + '\nPP_JSON_END\n');
            assert.deepStrictEqual(stMounted, {
                available: true,
                path: '/etc/multimedia/models/plusplayer_whitelist_conf.ini',
                mounted: true,
                isStock: false,
                ppAllowAllHttpApps: false,
                reason: ''
            });

            var snippet = ppWhitelist.buildExecStopPostSnippet();
            assert.strictEqual(snippet.indexOf('"'), -1);
            assert.strictEqual(snippet.indexOf("'"), -1);
            assert.strictEqual(snippet.indexOf('\\'), -1);
            assert.strictEqual(snippet.indexOf('${'), -1);
            assert.strictEqual(snippet.indexOf('%%'), -1);
            assert(snippet.indexOf('/opt/usr/apps/multimedia/models') >= 0 && snippet.indexOf('/etc/multimedia/models') >= 0);
            assert(snippet.indexOf('nsenter -t 1 -m -- umount ') >= 0);
            assert(snippet.indexOf('rm -f ' + ppWhitelist.STAGE_WHITELIST_PATH) >= 0);

            var singleSnippet = ppWhitelist.buildExecStopPostSnippet(ppWhitelist.STOCK_WHITELIST_PATH);
            assert.strictEqual(singleSnippet.indexOf('"'), -1);
            assert.strictEqual(singleSnippet.indexOf("'"), -1);
            assert.strictEqual(singleSnippet.indexOf('\\'), -1);
            assert(singleSnippet.indexOf('nsenter -t 1 -m -- umount ' + ppWhitelist.STOCK_WHITELIST_PATH) >= 0);
        });
    });

    chain = chain.then(function () {
        return test('ui.js inline script executes cleanly in mock DOM (live vs next-stream labels, VOD fields, dirty-guard, 403 expiry)', function () {
            var html = ui.renderPage('1.1.0-beta.1');
            var mScript = /<script>([\s\S]*?)<\/script>/.exec(html);
            assert(mScript && mScript[1], 'inline <script> missing from ui.renderPage()');
            var scriptSrc = mScript[1];
            assert(html.indexOf('Lossless Audio Bridge') >= 0);
            assert(html.indexOf('Spatial Cinema (AI=1, Recommended)') >= 0, 'UI must label spatial-ai as Spatial Cinema (AI=1, Recommended)');
            assert(html.indexOf('cfgEac3Boost') >= 0, 'UI must include opt-in E-AC-3 Dialog Boost toggle');
            assert(html.indexOf('cfgKeepTvModes') >= 0, 'UI must include Keep Samsung Standard TV Modes (Pure Unlock Only) checkbox');
            assert(html.indexOf('Keep Samsung Standard TV Modes (Pure Unlock Only)') >= 0, 'UI must label Pure Unlock Only checkbox');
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
                        soundMode: 'cinema',
                        cinemaStyle: 'living-room',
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
                        activePath: 'sw-mmpcmsink',
                        dec0Codec: 'PCM',
                        dec0Channels: 8,
                        atmosPresent: false,
                        spdifFormat: 'PCM',
                        passThrough: 'off',
                        tvDspGuardState: 'active',
                        tvDspGuardDetail: 'engaged-mmpcmsink',
                        tvEqActive: false,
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
                assert.strictEqual(elements.stPath.textContent, 'SW mmpcmsink · PCM · 8ch');
                assert.strictEqual(elements.stSpdif.textContent, 'PCM · Pass-Through: off');
                assert.strictEqual(elements.stGuard.textContent, 'active (engaged-mmpcmsink)');
                assert.strictEqual(elements.stDsp.textContent, 'F32LE +6dB / FC+2dB +Lim');
                assert.strictEqual(elements.btnPresetCinema.className, 'preset-btn active');
                assert.strictEqual(elements.cfgCinemaStyle.value, 'living-room');
                assert.strictEqual(elements.warnLegacy.className, 'banner show', 'legacy conflict banner must show when nativeAudioConflict is true');
                assert.strictEqual(elements.cfgRingMb.value, '32');
                assert.strictEqual(elements.cfgBufSec.value, '3');

                elements.cfgGain.value = '4';
                elements.cfgGain.dispatch('input');
                assert.strictEqual(elements.valGain.textContent, '4');
                elements.cfgDialog.value = '5';
                elements.cfgDialog.dispatch('input');
                assert.strictEqual(elements.valDialog.textContent, '5');

                elements.cfgCinemaStyle.value = 'pure';
                elements.cfgHttpRoute.checked = false;
                elements.cfgOutputMode.value = 'stereo-downmix';
                elements.cfgGuard.value = 'keep-tone';
                elements.cfgRingMb.value = '48';
                elements.cfgBufSec.value = '4.5';
                elements.btnSave.dispatch('click');
                return tick();
            }).then(function () {
                var saveCall = fetchCalls.filter(function (c) { return c.url === 'config'; })[0];
                var body = JSON.parse(saveCall.opts.body);
                assert.strictEqual(body.cinemaStyle, 'pure');
                assert.strictEqual(body.tvParityGainDb, 4);
                assert.strictEqual(body.dialogBoostDb, 5);
                assert.strictEqual(body.extraDialog, false);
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

                elements.btnPresetMaxDialog.dispatch('click');
                return tick();
            }).then(function () {
                var maxCall = fetchCalls.filter(function (c) { return c.url === 'config'; }).pop();
                var mb = JSON.parse(maxCall.opts.body);
                assert.strictEqual(mb.soundMode, 'dialog');
                assert.strictEqual(mb.dialogBoostDb, 9);
                assert.strictEqual(elements.btnPresetMaxDialog.className, 'preset-btn active');
                assert.strictEqual(elements.cfgCinemaStyle.disabled, true, 'Cinema Style must be disabled when soundMode != cinema');

                elements.btnPresetNight.dispatch('click');
                return tick();
            }).then(function () {
                var nightCall = fetchCalls.filter(function (c) { return c.url === 'config'; }).pop();
                var nb = JSON.parse(nightCall.opts.body);
                assert.strictEqual(nb.soundMode, 'night');
                assert.strictEqual(nb.nightMode, true);
                assert.strictEqual(nb.tvParityGainDb, 6, 'UI Night preset must send tvParityGainDb=6');
                assert.strictEqual(nb.dialogBoostDb, 3);
                assert.strictEqual(nb.enabled, undefined, 'sound mode preset must NOT touch enabled axis');
                assert.strictEqual(elements.btnPresetNight.className, 'preset-btn active');

                elements.btnPresetOriginal.dispatch('click');
                return tick();
            }).then(function () {
                var origCall = fetchCalls.filter(function (c) { return c.url === 'config'; }).pop();
                var ob = JSON.parse(origCall.opts.body);
                assert.strictEqual(ob.soundMode, 'original');
                assert.strictEqual(ob.enabled, undefined, 'Original mode must NOT disable Layer 0A engine');
                assert.strictEqual(elements.btnPresetOriginal.className, 'preset-btn active');
                assert.strictEqual(elements.cfgDialog.disabled, true, 'Dialog Boost must be disabled in Original mode');
                assert.strictEqual(elements.cfgGuard.disabled, true, 'Samsung Amplify handling must be disabled in Original mode');
                assert.strictEqual(elements.cfgLimiter.disabled, true, 'Soft Limiter must be disabled in Original mode');

                // Saving unrelated VOD settings while in Original mode must preserve Original (no hijack!)
                elements.cfgVod.checked = false;
                elements.btnSave.dispatch('click');
                return tick();
            }).then(function () {
                var saveOrigCall = fetchCalls.filter(function (c) { return c.url === 'config'; }).pop();
                var sob = JSON.parse(saveOrigCall.opts.body);
                assert.strictEqual(sob.soundMode, 'original', 'Apply Settings must preserve Original mode');
                assert.strictEqual(sob.vodBufferTuning, false);

                // Toggle Keep Samsung Standard TV Modes (Pure Unlock Only) ON -> live POST config
                elements.cfgKeepTvModes.checked = true;
                elements.cfgKeepTvModes.dispatch('change');
                return tick();
            }).then(function () {
                var keepOnCall = fetchCalls.filter(function (c) { return c.url === 'config'; }).pop();
                var kob = JSON.parse(keepOnCall.opts.body);
                assert.strictEqual(kob.soundMode, 'original', 'Pure Unlock Only ON must set soundMode=original');
                assert.strictEqual(kob.tvDspGuardMode, 'off', 'Pure Unlock Only ON must set tvDspGuardMode=off');
                assert.strictEqual(kob.ac3DialogBoost, false, 'Pure Unlock Only ON must disable ac3DialogBoost');
                assert.strictEqual(kob.eac3DialogBoost, false, 'Pure Unlock Only ON must disable eac3DialogBoost');
                assert.strictEqual(elements.cfgKeepTvModes.checked, true, 'Pure Unlock Only checkbox must stay synced ON');
                assert.strictEqual(elements.btnPresetOriginal.className, 'preset-btn active');

                // Toggle Keep Samsung Standard TV Modes (Pure Unlock Only) OFF -> restores Cinema + Full Guard + AC-3 boost
                elements.cfgKeepTvModes.checked = false;
                elements.cfgKeepTvModes.dispatch('change');
                return tick();
            }).then(function () {
                var keepOffCall = fetchCalls.filter(function (c) { return c.url === 'config'; }).pop();
                var kfb = JSON.parse(keepOffCall.opts.body);
                assert.strictEqual(kfb.soundMode, 'cinema', 'Pure Unlock Only OFF must restore soundMode=cinema');
                assert.strictEqual(kfb.tvDspGuardMode, 'full', 'Pure Unlock Only OFF must restore tvDspGuardMode=full');
                assert.strictEqual(kfb.ac3DialogBoost, true, 'Pure Unlock Only OFF must restore ac3DialogBoost=true');
                assert.strictEqual(elements.cfgKeepTvModes.checked, false, 'Pure Unlock Only checkbox must stay synced OFF');
                assert.strictEqual(elements.btnPresetCinema.className, 'preset-btn active');

                elements.btnVerify.dispatch('click');
                return tick();
            }).then(function () {
                assert(elements.msg.textContent.indexOf('Verify: ok=true') >= 0);
                elements.btnRestore.dispatch('click');
                return tick();
            }).then(function () {
                assert.strictEqual(elements.msg.textContent, 'Restored: restored-100%-verified');
                assert.strictEqual(elements.stDsp.textContent, 'Stock (Engine Off)');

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
                        var mCp = /(?:cp|<) '([^']+)'/.exec(cmd);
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
                        c.indexOf('/opt/usr/apps/multimedia/models') >= 0 &&
                        c.indexOf('plusplayer_whitelist_conf') >= 0;
                }));
                assert.strictEqual(ppMounted, true);

                var c0 = plugin.card();
                assert.strictEqual(c0.choosable, true);
                assert.strictEqual(c0.rows.length, 5);
                assert.strictEqual(c0.rows[0].id, 'preset.cinema');
                assert.strictEqual(c0.rows[1].id, 'preset.dialog');
                assert.strictEqual(c0.rows[2].id, 'preset.maxdialog');
                assert.strictEqual(c0.rows[3].id, 'preset.night');
                assert.strictEqual(c0.rows[4].id, 'preset.original');
                assert.strictEqual(c0.rows[4].label, 'Original (TV Stock)', 'Row 5 must be labeled Original (TV Stock)');
                var tickedCount0 = 0;
                for (var ri = 0; ri < c0.rows.length; ri++) {
                    assert.strictEqual(c0.rows[ri].value, '', 'Preset rows must have clean empty value');
                    if (c0.rows[ri].ticked) tickedCount0++;
                }
                assert.strictEqual(tickedCount0, 1, 'Strictly 1 radio row must be ticked');
                assert(c0.note && c0.note.length <= 22, 'card note must be non-empty and <= 22 chars: ' + c0.note);

                return plugin.cardSelect('preset.dialog');
            }).then(function (sel) {
                assert.strictEqual(sel.ok, true);
                assert(typeof sel.note === 'string' && sel.note.length > 0 && sel.note.length <= 22, 'Bug Fix #2: cardSelect must return short note');
                assert.strictEqual(sel.choosable, true, 'Bug Fix #2: cardSelect must return choosable=true');
                assert.strictEqual(savedCfg.soundMode, 'dialog');
                assert.strictEqual(savedCfg.dialogBoostDb, 6);
                assert.strictEqual(sel.rows[1].ticked, true);
                return plugin.cardSelect('preset.maxdialog');
            }).then(function (selMax) {
                assert.strictEqual(savedCfg.soundMode, 'dialog');
                assert.strictEqual(savedCfg.dialogBoostDb, 9);
                assert.strictEqual(selMax.rows[2].ticked, true);
                assert.strictEqual(selMax.rows[1].ticked, false);
                return plugin.cardSelect('preset.night');
            }).then(function (selNight) {
                assert.strictEqual(savedCfg.soundMode, 'night');
                assert.strictEqual(selNight.rows[3].ticked, true);
                return plugin.cardSelect('toggle.amplify');
            }).then(function (selAmp1) {
                assert.strictEqual(selAmp1.ok, true);
                assert.strictEqual(savedCfg.tvDspGuardMode, 'keep-tone');
                assert.strictEqual(savedCfg.soundMode, 'night', 'toggle.amplify backwards-compat must not change soundMode');
                assert.strictEqual(selAmp1.rows.length, 5, 'Card shows 5 pure presets only');
                assert.strictEqual(selAmp1.rows[3].ticked, true, 'toggle.amplify must keep Night ticked');
                return plugin.cardSelect('preset.night');
            }).then(function (selNightForceFull) {
                assert.strictEqual(savedCfg.tvDspGuardMode, 'keep-tone', 'Preset click preserves tvDspGuardMode');
                assert.strictEqual(selNightForceFull.rows[3].ticked, true);
                mockOutput = 'earc';
                return plugin.cardSelect('preset.original');
            }).then(function (selOrig) {
                assert.strictEqual(selOrig.ok, true);
                assert.strictEqual(savedCfg.soundMode, 'original');
                assert.strictEqual(savedCfg.enabled, true, 'Original must NOT disable Layer 0A engine');
                assert.strictEqual(ppMounted, true, 'Original must keep HTTP routing / Layer 0A alive');
                assert.strictEqual(savedCfg.earcDspMode, 'bit-exact');
                assert.strictEqual(selOrig.rows.length, 5, 'External output must show 5 clean presets only (no Amplify row)');
                assert.strictEqual(selOrig.rows[4].ticked, true);
                return plugin.cardSelect('preset.cinema');
            }).then(function (selExtCin) {
                assert.strictEqual(savedCfg.earcDspMode, 'bit-exact');
                assert.strictEqual(savedCfg.limiterEnabled, true);
                assert.strictEqual(selExtCin.rows.length, 5);
                assert.strictEqual(selExtCin.rows[0].ticked, true);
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
                return callRoute('POST', 'config', { enabled: false });
            }).then(function () {
                assert.strictEqual(ppMounted, false);
                var cOff = plugin.card();
                assert.strictEqual(cOff.choosable, false, 'Card must be choosable=false when Engine Off');
                assert.strictEqual(cOff.note, 'Open Web UI');
                assert.strictEqual(cOff.rows.length, 1);
                assert.strictEqual(cOff.rows[0].label, 'Engine Off');
                return plugin.cardSelect('preset.cinema');
            }).then(function (selOff) {
                assert.strictEqual(selOff.ok, true);
                assert.strictEqual(savedCfg.enabled, false, 'soundMode selection must remain independent of enabled=false');
                assert.strictEqual(ppMounted, false);
                assert.strictEqual(selOff.choosable, false);
                return callRoute('POST', 'config', { enabled: true });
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
                    assert(cmds[k].length < 2010, 'ctx.execute command too close to 2048 B limit: ' + cmds[k].length);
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
        return test('Bug Fix #3: card() & status() read live status.json directly from disk (fresh output/path/Pass-Through without refreshLiveStatus)', function () {
            var tmpStatus = path.join(os.tmpdir(), 'vab-test-status-' + process.pid + '-' + Date.now() + '.json');
            var cfgStore = { enabled: true, soundMode: 'cinema', cinemaStyle: 'living-room', tvDspGuardMode: 'full', limiterEnabled: true };
            var pluginFresh = pluginFactory({
                id: 'audio-bridge',
                dir: __dirname,
                statusPath: tmpStatus,
                config: {
                    get: function () { return cfgStore; },
                    set: function (v) { cfgStore = v; }
                }
            });
            try {
                fs.writeFileSync(tmpStatus, JSON.stringify({
                    state: 'active',
                    output: 'tv-speakers',
                    activePath: 'hw-mmaudiosink',
                    dec0Locked: true,
                    dec0Codec: 'EAC3',
                    atmosPresent: true,
                    passThrough: 'off',
                    tvDspGuardState: 'active',
                    tvEqActive: true,
                    tvEqBands: [50, 50, 50, 55, 60, 55, 50],
                    alsaAutoVol: 1,
                    alsaSoundMode: 1,
                    tvDspGuardEvents: [
                        { tsUtc: '2026-12-10T01:15:37.000Z', kind: 'stream-recheck-drift', detail: 'mmpcm-open alsaAv=0!=1' },
                        { tsUtc: '2026-12-10T01:15:37.500Z', kind: 'apply', detail: 'reason=stream-recheck(alsaAv=0!=1) mode=full sm=1 av=1 ai=0 3d=0 eq=1 bounceAv' }
                    ]
                }), 'utf8');

                var cTv = pluginFresh.card();
                assert.strictEqual(cTv.choosable, true);
                assert.strictEqual(cTv.rows.length, 5);
                assert.strictEqual(cTv.rows[0].id, 'preset.cinema');
                assert.strictEqual(cTv.note, 'TV · Dolby Atmos', 'card note must reflect live TV Dolby Atmos <= 22 chars: ' + cTv.note);
                assert(cTv.note.length <= 22, 'card note > 22 chars: ' + cTv.note);
                var stTv = pluginFresh.status();
                assert.strictEqual(stTv.activePath, 'hw-mmaudiosink');
                assert.strictEqual(stTv.dec0Codec, 'EAC3');
                assert.strictEqual(stTv.atmosPresent, true);
                assert.strictEqual(stTv.tvEqActive, true);
                assert.strictEqual(stTv.alsaAutoVol, 1, 'status() must expose live alsaAutoVol telemetry');
                assert.strictEqual(stTv.alsaSoundMode, 1, 'status() must expose live alsaSoundMode telemetry');
                assert(Array.isArray(stTv.tvDspGuardEvents) && stTv.tvDspGuardEvents.length === 2, 'status() must expose tvDspGuardEvents ring buffer');
                assert.strictEqual(stTv.tvDspGuardEvents[1].kind, 'apply');

                // Mutate status.json on disk directly (eARC Pass-Through) without calling any refresh method
                fs.writeFileSync(tmpStatus, JSON.stringify({
                    state: 'active',
                    output: 'earc',
                    activePath: 'plusplayer',
                    dec0Locked: true,
                    dec0Codec: 'EAC3',
                    atmosPresent: true,
                    passThrough: 'on',
                    spdifFormat: 'MAT',
                    tvDspGuardState: 'standby'
                }), 'utf8');

                var cPt = pluginFresh.card();
                assert.strictEqual(cPt.choosable, false, 'eARC Pass-Through must set choosable=false');
                assert.strictEqual(cPt.note, 'eARC · Pass-Through');
                assert(cPt.note.length <= 22);
                assert.strictEqual(cPt.rows.length, 1);
                assert.strictEqual(cPt.rows[0].label, 'Pass-Through');
                assert.strictEqual(cPt.rows[0].value, 'Bitstream');

                // Bug A: Bluetooth with lingering HDMI passThrough=on MUST NOT be treated as Pass-Through!
                cfgStore = { enabled: true, soundMode: 'night', nightMode: true, earcDspMode: 'keep-dsp', limiterEnabled: true };
                fs.writeFileSync(tmpStatus, JSON.stringify({
                    state: 'active',
                    output: 'bluetooth',
                    activePath: 'sw-mmpcmsink',
                    dec0Locked: true,
                    dec0Codec: 'PCM',
                    passThrough: 'on',
                    tvDspGuardState: 'standby'
                }), 'utf8');
                var cBt = pluginFresh.card();
                assert.strictEqual(cBt.choosable, true);
                assert.strictEqual(cBt.rows.length, 5, 'Bluetooth must show 5 presets only');
                assert.strictEqual(cBt.rows[3].id, 'preset.night');
                assert.strictEqual(cBt.rows[3].ticked, true);
                assert.strictEqual(cBt.note, 'BT · Lossless');
                assert(cBt.note.length <= 22);

                // Verify Cinema Style short tags on row 1 (empty for default spatial-ai; 'Smooth'/'Loud'/'Warm'/'3D'/'Pure' for non-default)
                cfgStore = { enabled: true, soundMode: 'cinema', cinemaStyle: 'spatial-ai' };
                assert.strictEqual(pluginFresh.card().rows[0].value, '', 'spatial-ai (default) card row value == empty');
                cfgStore = { enabled: true, soundMode: 'cinema', cinemaStyle: 'spatial-smooth' };
                assert.strictEqual(pluginFresh.card().rows[0].value, 'Smooth', 'spatial-smooth card row value == Smooth');
                cfgStore = { enabled: true, soundMode: 'cinema', cinemaStyle: 'amplify-3d' };
                assert.strictEqual(pluginFresh.card().rows[0].value, 'Loud', 'amplify-3d card row value == Loud');
                cfgStore = { enabled: true, soundMode: 'cinema', cinemaStyle: '3d-surround' };
                assert.strictEqual(pluginFresh.card().rows[0].value, '3D', '3d-surround card row value == 3D');
                cfgStore = { enabled: true, soundMode: 'cinema', cinemaStyle: 'living-room' };
                assert.strictEqual(pluginFresh.card().rows[0].value, 'Warm', 'living-room card row value == Warm');
                cfgStore = { enabled: true, soundMode: 'cinema', cinemaStyle: 'pure' };
                assert.strictEqual(pluginFresh.card().rows[0].value, 'Pure', 'pure card row value == Pure');

                // Defensive Atmos label hygiene: NEVER show Dolby Atmos on sw-mmpcmsink or non-Atmos codecs (e.g. PCM/AC3/DTS)
                fs.writeFileSync(tmpStatus, JSON.stringify({
                    state: 'active',
                    output: 'tv-speakers',
                    activePath: 'sw-mmpcmsink',
                    dec0Locked: true,
                    dec0Codec: 'MCH PCM',
                    atmosPresent: true,
                    passThrough: 'off'
                }), 'utf8');
                assert.strictEqual(pluginFresh.card().note, 'TV · Lossless', 'sw-mmpcmsink with stale atmosPresent=true must NOT show Dolby Atmos');

                fs.writeFileSync(tmpStatus, JSON.stringify({
                    state: 'active',
                    output: 'tv-speakers',
                    activePath: 'hw-mmaudiosink',
                    dec0Locked: true,
                    dec0Codec: 'AC3',
                    atmosPresent: true,
                    passThrough: 'off'
                }), 'utf8');
                assert.strictEqual(pluginFresh.card().note, 'TV · Dolby', 'Plain AC3 with stale atmosPresent=true must NOT show Dolby Atmos');

                // TV DD+ non-Atmos check (<= 22 chars)
                cfgStore = { enabled: true, soundMode: 'cinema' };
                fs.writeFileSync(tmpStatus, JSON.stringify({
                    state: 'active',
                    output: 'tv-speakers',
                    activePath: 'hw-mmaudiosink',
                    dec0Locked: true,
                    dec0Codec: 'EAC3',
                    atmosPresent: false,
                    passThrough: 'off'
                }), 'utf8');
                var cDd = pluginFresh.card();
                assert.strictEqual(cDd.note, 'TV · DD+');
                assert(cDd.note.length <= 22);

                // Idle TV check
                fs.writeFileSync(tmpStatus, JSON.stringify({
                    state: 'active',
                    output: 'tv-speakers',
                    activePath: 'idle',
                    passThrough: 'off'
                }), 'utf8');
                var cIdle = pluginFresh.card();
                assert.strictEqual(cIdle.note, 'TV Speakers');
                assert(cIdle.note.length <= 22);
            } finally {
                try { if (fs.existsSync(tmpStatus)) fs.unlinkSync(tmpStatus); } catch (e) {}
            }
        });
    });

    chain = chain.then(function () {
        return test('index.js POST /config waits for helper configFingerprint sync (prevents stale UI telemetry)', function () {
            var savedCfg3 = {};
            var pollCount = 0;
            var currentFp = 'true|cinema|spatial-ai|6.00|0.00|false|true|false|bit-exact|auto-mch|full|60|true|67108864|5.00|true|false|false|true';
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
                        var fp = synced ? 'true|original|spatial-ai|6.00|0.00|false|false|false|bit-exact|auto-mch|full|60|true|67108864|5.00|true|false|false|true' : currentFp;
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
                return postCfg3({ soundMode: 'original', dialogBoostDb: 0, limiterEnabled: false });
            }).then(function (r) {
                var j = JSON.parse(r.body);
                assert.strictEqual(r.statusCode, 200);
                assert.strictEqual(j.helper.effectiveDsp, false, 'POST /config must return synchronized helper telemetry');
                assert(pollCount >= 3, 'expected fingerprint sync polling, got ' + pollCount);
                return plugin3.stop();
            });
        });
    });

    chain = chain.then(function () {
        return test('Phase 5: stop() enforces 9000 ms budget under stalled ctx.execute & helper writes parent.pid with >= 45 s grace', function () {
            var tmpDir4 = fs.mkdtempSync(path.join(os.tmpdir(), 'ab-phase5-'));
            var cmds = [];
            var stallCleanup = false;
            var stallTimers = [];
            var plugin4 = pluginFactory({
                id: 'audio-bridge',
                name: 'Lossless Audio Bridge',
                dataDir: tmpDir4,
                agentConnected: true,
                log: function () {},
                execute: function (cmd) {
                    cmds.push(cmd);
                    if (stallCleanup) {
                        return new Promise(function (resolve) {
                            var t = setTimeout(function () {
                                resolve({ stdout: 'LATE\n', exit_code: 0 });
                            }, 11000);
                            stallTimers.push(t);
                        });
                    }
                    if (cmd.indexOf('PP_MOUNTED=') >= 0) {
                        return Promise.resolve({ stdout: 'PP_MOUNTED=0\nPP_JSON_BEGIN\n{"pp_allow_all_HTTP_apps":false}\nPP_JSON_END\n', exit_code: 0 });
                    }
                    if (cmd.indexOf('MOUNTED=') >= 0) {
                        return Promise.resolve({ stdout: 'MOUNTED=0\nSHA=' + wrtProfile.STOCK_RUNTIME_SHA256 + '\n', exit_code: 0 });
                    }
                    return Promise.resolve({ stdout: 'OK\n', exit_code: 0 });
                }
            });

            return plugin4.start().then(function () {
                var wroteParentPid = cmds.some(function (c) {
                    return c.indexOf('/tmp/vetro-audio-bridge/parent.pid') >= 0;
                });
                assert.strictEqual(wroteParentPid, true, 'start() must write /tmp/vetro-audio-bridge/parent.pid');
                stallCleanup = true;
                var t0 = Date.now();
                return plugin4.stop().then(function () {
                    for (var si = 0; si < stallTimers.length; si++) clearTimeout(stallTimers[si]);
                    var elapsed = Date.now() - t0;
                    assert(elapsed >= 8500 && elapsed < 10000, 'stop() must resolve within 9000 ms budget (got ' + elapsed + ' ms)');
                }, function (err) {
                    for (var si = 0; si < stallTimers.length; si++) clearTimeout(stallTimers[si]);
                    throw err;
                });
            });
        });
    });

    chain = chain.then(function () {
        return test('diagnostics.js commands, routes (POST/GET report & bundle, 404, Content-Disposition) & UI wiring', function () {
            var diag = require('./diagnostics.js');
            var sysCmd = diag.buildSystemProbeCommand();
            var audCmd = diag.buildAudioProbeCommand();
            var arcDefault = diag.buildArchiveCommand({});
            var arcSdp = diag.buildArchiveCommand({ includeSdpAlsa: true });
            var cleanCmd = diag.buildCleanupCommand();

            assert(Buffer.byteLength(sysCmd, 'utf8') < 1500, 'system probe command must be < 1500 B: ' + Buffer.byteLength(sysCmd, 'utf8'));
            assert(Buffer.byteLength(audCmd, 'utf8') < 1500, 'audio probe command must be < 1500 B: ' + Buffer.byteLength(audCmd, 'utf8'));
            assert(Buffer.byteLength(arcDefault, 'utf8') < 1500, 'archive command must be < 1500 B: ' + Buffer.byteLength(arcDefault, 'utf8'));
            assert(Buffer.byteLength(arcSdp, 'utf8') < 1500, 'archive+sdp command must be < 1500 B: ' + Buffer.byteLength(arcSdp, 'utf8'));
            assert(arcDefault.indexOf('tar -h') < 0 && arcDefault.indexOf('tar -ch') < 0, 'archive must not use tar -h');
            assert(arcSdp.indexOf('tar -h') < 0 && arcSdp.indexOf('tar -ch') < 0, 'archive+sdp must not use tar -h');
            assert(arcSdp.indexOf('head') < 0, 'archive+sdp must not pipe to head (SIGPIPE risk)');
            assert(arcDefault.indexOf('sdp_alsa.ko') < 0, 'default archive must not include sdp_alsa.ko');
            assert(arcSdp.indexOf('sdp_alsa.ko') >= 0 && arcSdp.indexOf("awk 'NR==1") >= 0, 'sdp archive must use awk NR==1');
            assert(arcDefault.indexOf('tar -czf') >= 0 && arcDefault.indexOf('|| { rm -f') >= 0, 'archive must fail-closed on tar error');
            assert(cleanCmd.indexOf(diag.BUNDLE_PATH) >= 0, 'cleanup must remove BUNDLE_PATH');

            var hugeUtf8 = new Array(100000).join('ąęćłńóśźż');
            var capped = diag.formatFullReport({ version: '1.5.0-beta.3', systemProbe: hugeUtf8 });
            assert(Buffer.byteLength(capped, 'utf8') <= diag.MAX_REPORT_BYTES, 'formatFullReport must strictly cap UTF-8 byte length <= 256 KB');

            var parsed = diag.parseArchiveOutput('BYTES=12345\nSHA256=abcdef0123\nFILES= /usr/lib/libmmfplayer.so.0.1 /etc/mmfw_player.ini\n');
            assert.strictEqual(parsed.bytes, 12345);
            assert.strictEqual(parsed.sha256, 'abcdef0123');
            assert.strictEqual(parsed.files.length, 2);

            var tmpDirDiag = fs.mkdtempSync(path.join(os.tmpdir(), 'ab-diag-'));
            var fakeBundlePath = path.join(tmpDirDiag, 'tizen-audio-bins.tar.gz');
            var diagCmds = [];
            var pluginDiag = pluginFactory({
                id: 'audio-bridge',
                name: 'Lossless Audio Bridge',
                dataDir: tmpDirDiag,
                bundlePath: fakeBundlePath,
                agentConnected: true,
                log: function () {},
                execute: function (cmd) {
                    diagCmds.push(cmd);
                    if (cmd.indexOf('ARCH & TIZEN') >= 0) {
                        return Promise.resolve({ stdout: 'armv7l\nTizen 9.0\n', exit_code: 0 });
                    }
                    if (cmd.indexOf('GSTREAMER') >= 0) {
                        return Promise.resolve({ stdout: 'ffdec_truehd\nc0: Main Out\n', exit_code: 0 });
                    }
                    if (cmd.indexOf('tar -czf') >= 0) {
                        fs.writeFileSync(fakeBundlePath, Buffer.from([0x1f, 0x8b, 0x08, 0x00, 0x01, 0x02, 0x03, 0x04]));
                        var hasSdp = cmd.indexOf('sdp_alsa.ko') >= 0;
                        return Promise.resolve({
                            stdout: 'BYTES=8\nSHA256=deadbeef\nFILES= /etc/mmfw_player.ini' + (hasSdp ? ' /lib/modules/sdp_alsa.ko' : '') + '\n',
                            exit_code: 0
                        });
                    }
                    return Promise.resolve({ stdout: 'OK\n', exit_code: 0 });
                }
            });

            function callRoute(method, sub, bodyObj) {
                return new Promise(function (resolve) {
                    var EventEmitter = require('events');
                    var req = new EventEmitter();
                    req.method = method;
                    var res = new EventEmitter();
                    res.statusCode = 0;
                    res.headers = {};
                    res.chunks = [];
                    res.writableEnded = false;
                    res.finished = false;
                    res.writeHead = function (code, headers) {
                        res.statusCode = code;
                        res.headers = headers || {};
                    };
                    res.write = function (chunk) {
                        res.chunks.push(Buffer.isBuffer(chunk) ? chunk : Buffer.from(String(chunk), 'utf8'));
                        return true;
                    };
                    res.end = function (chunk) {
                        if (chunk !== undefined) res.write(chunk);
                        res.writableEnded = true;
                        res.finished = true;
                        resolve({
                            status: res.statusCode,
                            headers: res.headers,
                            body: Buffer.concat(res.chunks)
                        });
                    };
                    var handled = pluginDiag.route(req, res, sub);
                    assert.strictEqual(handled, true, 'route not handled: ' + method + ' ' + sub);
                    setImmediate(function () {
                        if (bodyObj !== undefined) {
                            req.emit('data', Buffer.from(JSON.stringify(bodyObj), 'utf8'));
                        }
                        req.emit('end');
                    });
                });
            }

            return callRoute('GET', 'diagnostics/report.txt').then(function (r404) {
                assert.strictEqual(r404.status, 404, 'GET diagnostics/report.txt must 404 before generation');
                return callRoute('GET', 'diagnostics/bundle');
            }).then(function (b404) {
                assert.strictEqual(b404.status, 404, 'GET diagnostics/bundle must 404 before generation');
                return callRoute('POST', 'diagnostics/report');
            }).then(function (rPost) {
                assert.strictEqual(rPost.status, 200);
                var j = JSON.parse(rPost.body.toString('utf8'));
                assert.strictEqual(j.ok, true);
                assert(j.report.indexOf('armv7l') >= 0 && j.report.indexOf('ffdec_truehd') >= 0, 'report must contain probe outputs');
                return callRoute('GET', 'diagnostics/report.txt');
            }).then(function (rGet) {
                assert.strictEqual(rGet.status, 200);
                assert.strictEqual(rGet.headers['Content-Disposition'], 'attachment; filename="audio-bridge-diagnostics.txt"');
                assert(rGet.body.toString('utf8').indexOf('Lossless Audio Bridge Diagnostics') >= 0);
                return callRoute('POST', 'diagnostics/bundle', { includeSdpAlsa: true });
            }).then(function (bPost) {
                assert.strictEqual(bPost.status, 200);
                var j = JSON.parse(bPost.body.toString('utf8'));
                assert.strictEqual(j.ok, true);
                assert.strictEqual(j.includeSdpAlsa, true);
                assert.strictEqual(j.files.length, 2);
                return callRoute('GET', 'diagnostics/bundle');
            }).then(function (bGet) {
                assert.strictEqual(bGet.status, 200);
                assert.strictEqual(bGet.headers['Content-Type'], 'application/gzip');
                assert.strictEqual(bGet.headers['Content-Disposition'], 'attachment; filename="tizen-audio-bins.tar.gz"');
                assert.strictEqual(bGet.body.length, 8);

                // Mock DOM UI verification for Cross-Tizen Support buttons & tokenized URLs
                var html = ui.renderPage('1.5.0-beta.3');
                assert(html.indexOf('id="btnDiagReport"') >= 0, 'UI missing btnDiagReport');
                assert(html.indexOf('id="btnDiagBundle"') >= 0, 'UI missing btnDiagBundle');
                assert(html.indexOf('id="cfgIncludeSdpAlsa"') >= 0, 'UI missing cfgIncludeSdpAlsa');
                assert(html.indexOf('id="diagBox"') >= 0, 'UI missing diagBox');
                assert(html.indexOf('id="bundleUrl"') >= 0, 'UI missing bundleUrl');
                assert(html.indexOf('id="bundleCurl"') >= 0, 'UI missing bundleCurl');
                var scriptMatch = html.match(/<script>([\s\S]*?)<\/script>/);
                assert(scriptMatch, 'UI inline script missing');
                var els = {};
                function mkEl(id) {
                    if (!els[id]) {
                        els[id] = {
                            id: id, value: '', textContent: '', checked: false, disabled: false,
                            className: '', style: { display: '' }, listeners: {},
                            addEventListener: function (ev, fn) { this.listeners[ev] = fn; },
                            focus: function () {}, select: function () {}
                        };
                    }
                    return els[id];
                }
                var fetches = [];
                var sandbox = {
                    document: {
                        getElementById: function (id) { return mkEl(id); },
                        execCommand: function () { return true; }
                    },
                    window: { location: { href: 'http://192.168.1.10:8080/p/audio-bridge/ui?token=abc123#top' } },
                    fetch: function (url, opts) {
                        fetches.push({ url: url, opts: opts || {} });
                        if (url === 'diagnostics/report') {
                            return Promise.resolve({ ok: true, status: 200, text: function () { return Promise.resolve(JSON.stringify({ ok: true, report: 'DIAG_OK', bytes: 7 })); } });
                        }
                        if (url === 'diagnostics/bundle') {
                            return Promise.resolve({ ok: true, status: 200, text: function () { return Promise.resolve(JSON.stringify({ ok: true, bytes: 1024, sha256: 'abc', files: ['/etc/mmfw_player.ini'] })); } });
                        }
                        return Promise.resolve({ ok: true, status: 200, text: function () { return Promise.resolve(JSON.stringify({ helper: { state: 'tv-dsp-only', fingerprint: 'arch=aarch64' }, config: {} })); } });
                    },
                    setInterval: null, clearInterval: null, Promise: Promise
                };
                vm.runInNewContext(scriptMatch[1], sandbox);
                return new Promise(function (resolve) { setTimeout(resolve, 20); }).then(function () {
                    assert.strictEqual(els.cardSupport.className, 'card highlight', 'cardSupport must highlight in tv-dsp-only');
                    els.btnDiagReport.listeners.click();
                    mkEl('cfgIncludeSdpAlsa').checked = true;
                    els.btnDiagBundle.listeners.click();
                    return new Promise(function (resolve) { setTimeout(resolve, 20); });
                }).then(function () {
                    assert.strictEqual(els.diagBox.value, 'DIAG_OK');
                    assert.strictEqual(els.diagUrl.value, 'http://192.168.1.10:8080/p/audio-bridge/diagnostics/report.txt?token=abc123');
                    assert.strictEqual(els.bundleUrl.value, 'http://192.168.1.10:8080/p/audio-bridge/diagnostics/bundle?token=abc123');
                    assert(els.bundleCurl.value.indexOf('curl -fLo tizen-audio-bins.tar.gz "http://192.168.1.10:8080/p/audio-bridge/diagnostics/bundle?token=abc123"') >= 0);
                });
            });
        });
    });

    chain = chain.then(function () {
        return test('Safe live teardown: MusePatcher uses TEARDOWN_DRAIN_MS, multi-thread SIGSTOP, retired probe stub, and clean-stopped skips redundant restoreNow', function () {
            var mpSrc = fs.readFileSync(path.join(__dirname, 'helper', 'MusePatcher.cs'), 'utf8');
            var progSrc = fs.readFileSync(path.join(__dirname, 'helper', 'Program.cs'), 'utf8');
            assert(mpSrc.indexOf('Thread.Sleep(50)') < 0, 'MusePatcher.cs must not use 50 ms drain (< CodeWaitMmpcm 150 ms)');
            assert(mpSrc.indexOf('BreakthroughB.TEARDOWN_DRAIN_MS') >= 0, 'MusePatcher.cs must use BreakthroughB.TEARDOWN_DRAIN_MS');
            assert(mpSrc.indexOf('AreAllThreadsStopped') >= 0 && mpSrc.indexOf('/task') >= 0, 'RunUnderSigStopBracket must check /proc/<pid>/task/*/stat');
            assert(mpSrc.indexOf('CodeProbeRetiredStub') >= 0 && mpSrc.indexOf('CodeProbeRetirePatch') >= 0, 'MusePatcher.cs must retire/preserve CodeProbe stub when mmpcm is mapped');
            assert(progSrc.indexOf('AreCoreMuseMapsReady') >= 0, 'Program.cs must cheaply gate waiting-mmfplayer with AreCoreMuseMapsReady');
            assert(progSrc.indexOf('CLEAN_STOP_SENTINEL') >= 0, 'Program.cs must write clean-stopped sentinel on clean teardown');

            var cmds = [];
            var mgr = helperLib.createHelperManager({
                pluginDir: __dirname,
                execute: function (cmd) {
                    cmds.push(cmd);
                    if (cmd.indexOf('UNIT_STOPPED=') >= 0) {
                        return Promise.resolve({ stdout: 'UNIT_STOPPED=inactive CLEAN_STOP=1\n', exit_code: 0 });
                    }
                    return Promise.resolve({ stdout: '', exit_code: 0 });
                },
                log: function () {}
            });
            return mgr.stopAndCleanup().then(function (res) {
                assert.strictEqual(res.ok, true);
                assert.strictEqual(res.message, 'clean-stopped-by-watcher');
                assert.strictEqual(cmds.some(function (c) { return c.indexOf('--restore-only') >= 0; }), false, 'stopAndCleanup must skip redundant restoreNow when clean-stopped');
                assert.strictEqual(cmds.some(function (c) { return c.indexOf('rm -rf ') >= 0; }), true, 'stopAndCleanup must clean WORK_DIR');
            });
        });
    });

    chain = chain.then(function () {
        return test('v1.5.1-beta: multi-path pp-whitelist (S95H /etc/multimedia/models, absent, unsupported schema) & startWatcher < 2010 B', function () {
            assert(ppWhitelist.WHITELIST_CANDIDATE_PATHS.indexOf('/opt/usr/apps/multimedia/models/plusplayer_whitelist_conf.ini') === 0);
            assert(ppWhitelist.WHITELIST_CANDIDATE_PATHS.indexOf('/etc/multimedia/models/plusplayer_whitelist_conf.ini') === 1);
            assert(ppWhitelist.WHITELIST_CANDIDATE_PATHS.length >= 6);

            var stMissing = ppWhitelist.parseStatusOutput('PP_PATH=\nPP_MOUNTED=0\nPP_JSON_BEGIN\nPP_JSON_END\n');
            assert.deepStrictEqual(stMissing, {
                available: false,
                path: '',
                mounted: false,
                isStock: false,
                ppAllowAllHttpApps: null,
                reason: 'not-found'
            });

            var stBadSchema = ppWhitelist.parseStatusOutput('PP_PATH=/etc/multimedia/models/plusplayer_whitelist_conf.ini\nPP_MOUNTED=0\nPP_JSON_BEGIN\n{"unrelated":true}\nPP_JSON_END\n');
            assert.deepStrictEqual(stBadSchema, {
                available: false,
                path: '/etc/multimedia/models/plusplayer_whitelist_conf.ini',
                mounted: false,
                isStock: false,
                ppAllowAllHttpApps: null,
                reason: 'unsupported-schema'
            });

            var s95hPath = '/etc/multimedia/models/plusplayer_whitelist_conf.ini';
            var snLoop = ppWhitelist.buildExecStopPostSnippet();
            var snSingle = ppWhitelist.buildExecStopPostSnippet(s95hPath);
            [snLoop, snSingle].forEach(function (sn) {
                assert.strictEqual(sn.indexOf('"'), -1);
                assert.strictEqual(sn.indexOf("'"), -1);
                assert.strictEqual(sn.indexOf('\\'), -1);
                assert.strictEqual(sn.indexOf('${'), -1);
                assert.strictEqual(sn.indexOf('%%'), -1);
            });
            assert(snSingle.indexOf(s95hPath) >= 0);

            var watchCmds = [];
            var mgr = helperLib.createHelperManager({
                pluginDir: __dirname,
                execute: function (cmd) {
                    watchCmds.push(cmd);
                    return Promise.resolve({ stdout: 'UNIT_STOPPED=inactive CLEAN_STOP=1\n', exit_code: 0 });
                },
                log: function () {}
            });
            var cfg = configLib.normalize({});
            return mgr.startWatcher(cfg, { parentGraceSec: 45 }).then(function () {
                return mgr.startWatcher(cfg, { parentGraceSec: 45, ppWhitelistPath: s95hPath });
            }).then(function () {
                return mgr.startWatcher(cfg, { parentGraceSec: 90 });
            }).then(function () {
                var srCmds = watchCmds.filter(function (c) { return c.indexOf('systemd-run') >= 0; });
                assert.strictEqual(srCmds.length, 3);
                for (var i = 0; i < srCmds.length; i++) {
                    // Reserve +12 B headroom for 10-digit Linux /proc/pid/stat starttime ticks vs host -1
                    assert(Buffer.byteLength(srCmds[i], 'utf8') + 12 < 2010, 'startWatcher command must leave >=12 B headroom below 2010 B, got ' + Buffer.byteLength(srCmds[i], 'utf8'));
                    assert.strictEqual(srCmds[i].indexOf('\\'), -1, 'startWatcher must contain zero backslashes');
                }
                assert(srCmds[0].indexOf('/etc/multimedia/models') >= 0, 'cold-boot ExecStopPost must cover /etc/multimedia/models');
                assert(srCmds[1].indexOf(s95hPath) >= 0, 'targeted ExecStopPost must unmount resolved S95H path');
                assert(srCmds[2].indexOf('--parent-grace-sec 90') >= 0, 'custom parentGraceSec must still stay within budget');
            });
        });
    });

    chain = chain.then(function () {
        return test('v1.5.1-beta: non-fatal syncHttpRouting when whitelist absent preserves routeHttpToMuse & allows WRT hook', function () {
            var tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), 'ab-nohttp-'));
            var wrtProfile = require('./wrt-profile.js');
            var savedCfg = configLib.normalize({ enabled: true, routeHttpToMuse: true, wrtDeviceProfile: false });
            var wrtStatusChecks = 0;
            var ppReadCalls = 0;
            var plugin = pluginFactory({
                dir: __dirname,
                config: {
                    get: function () { return savedCfg; },
                    set: function (v) { savedCfg = v; }
                },
                execute: function (cmd) {
                    if (cmd.indexOf('PP_JSON_BEGIN') >= 0) {
                        ppReadCalls++;
                        return Promise.resolve({ stdout: 'PP_PATH=\nPP_MOUNTED=0\nPP_JSON_BEGIN\nPP_JSON_END\n', exit_code: 0 });
                    }
                    if (cmd.indexOf(wrtProfile.STOCK_RUNTIME_PATH) >= 0) {
                        wrtStatusChecks++;
                        return Promise.resolve({ stdout: 'MOUNTED=0\nSHA=' + wrtProfile.STOCK_RUNTIME_SHA256 + '\n', exit_code: 0 });
                    }
                    if (cmd.indexOf('UNIT_STOPPED=') >= 0) {
                        return Promise.resolve({ stdout: 'UNIT_STOPPED=inactive CLEAN_STOP=1\n', exit_code: 0 });
                    }
                    if (cmd.indexOf('UNIT=') >= 0) {
                        return Promise.resolve({ stdout: 'UNIT=active\nNATIVE=inactive\n{"state":"active","output":"earc"}\n', exit_code: 0 });
                    }
                    return Promise.resolve({ stdout: '', exit_code: 0 });
                }
            });

            function postCfg(bodyObj) {
                return new Promise(function (resolve) {
                    var req = new EventEmitter();
                    req.method = 'POST';
                    var res = {
                        statusCode: 0,
                        headers: {},
                        body: '',
                        writableEnded: false,
                        writeHead: function (c, h) { res.statusCode = c; res.headers = h || {}; },
                        end: function (b) { res.body = String(b || ''); res.writableEnded = true; resolve(res); }
                    };
                    assert.strictEqual(plugin.route(req, res, 'config'), true);
                    req.emit('data', Buffer.from(JSON.stringify(bodyObj), 'utf8'));
                    req.emit('end');
                });
            }

            return plugin.start().then(function () {
                var st = plugin.status();
                assert.strictEqual(st.lastError, null, 'missing whitelist must NOT set lastError on start');
                assert.strictEqual(savedCfg.routeHttpToMuse, true, 'missing whitelist must NOT roll back routeHttpToMuse on start');
                assert.strictEqual(st.httpRouting.available, false);
                assert.strictEqual(st.httpRouting.reason, 'not-found');
                assert(wrtStatusChecks > 0, 'WRT status refresh must still run after unavailable whitelist');
                return postCfg({ soundMode: 'dialog', dialogBoostDb: 6 });
            }).then(function (res) {
                assert.strictEqual(res.statusCode, 200, 'POST /config must succeed when whitelist is absent: ' + res.body);
                var st2 = plugin.status();
                assert.strictEqual(st2.lastError, null, 'POST /config must NOT set lastError when whitelist is absent');
                assert.strictEqual(savedCfg.routeHttpToMuse, true, 'POST /config must NOT roll back routeHttpToMuse');
                assert.strictEqual(savedCfg.soundMode, 'dialog');
                plugin.onAgent(true);
                return new Promise(function (resolve) { setTimeout(resolve, 40); });
            }).then(function () {
                var st3 = plugin.status();
                assert.strictEqual(st3.lastError, null, 'onAgent(true) must NOT set lastError when whitelist is absent');
                assert.strictEqual(savedCfg.routeHttpToMuse, true, 'onAgent(true) must NOT roll back routeHttpToMuse');
                assert(ppReadCalls >= 1);
                return plugin.stop();
            }).then(function () {
                try { fs.rmSync(tmpDir, { recursive: true, force: true }); } catch (e) {}
            });
        });
    });

    chain = chain.then(function () {
        return test('v1.5.1-beta: read-only mchPcmOutCh & firmwareProfile telemetry (status, UI, diagnostics, zero ALSA writes)', function () {
            var diag = require('./diagnostics.js');
            var sysCmd = diag.buildSystemProbeCommand();
            var audCmd = diag.buildAudioProbeCommand();
            var arcCmd = diag.buildArchiveCommand({});
            assert(sysCmd.indexOf('/etc/multimedia/models/plusplayer_whitelist_conf.ini') >= 0);
            assert(sysCmd.indexOf('/hal/etc/multimedia/mmfw_player.ini') >= 0);
            assert(sysCmd.indexOf('libgstaudiobuffersplit.so') >= 0);
            assert(audCmd.indexOf('mch pcm output channel') >= 0 && audCmd.indexOf('cget') >= 0);
            assert(arcCmd.indexOf('/etc/multimedia/models/plusplayer_whitelist_conf.ini') >= 0);
            assert(Buffer.byteLength(sysCmd, 'utf8') < 1500);
            assert(Buffer.byteLength(audCmd, 'utf8') < 1500);
            assert(Buffer.byteLength(arcCmd, 'utf8') < 1500);

            // Strictly enforce read-only constraint: ZERO ALSA writes to 'mch pcm output channel' anywhere in helper or JS!
            var alsaFiles = [
                path.join(__dirname, 'helper', 'NativeAlsa.cs'),
                path.join(__dirname, 'helper', 'OutputDetector.cs'),
                path.join(__dirname, 'helper', 'TvDspGuard.cs'),
                path.join(__dirname, 'helper', 'Program.cs'),
                path.join(__dirname, 'diagnostics.js'),
                path.join(__dirname, 'helper-manager.js')
            ];
            for (var fi = 0; fi < alsaFiles.length; fi++) {
                var txt = fs.readFileSync(alsaFiles[fi], 'utf8');
                assert(!/cset[^\r\n]*mch\s+pcm/i.test(txt), alsaFiles[fi] + ' must NEVER cset mch pcm output channel');
                assert(!/Write[A-Za-z]*\s*\([^\)]*mch\s+pcm/i.test(txt), alsaFiles[fi] + ' must NEVER write mch pcm output channel via NativeAlsa');
            }

            // Status passthrough from status.json
            var tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), 'ab-mch-'));
            var stPath = path.join(tmpDir, 'status.json');
            fs.writeFileSync(stPath, JSON.stringify({
                state: 'active',
                output: 'earc',
                mmpcmPatched: true,
                spdifFormat: 'MCH PCM',
                passThrough: 'off',
                mchPcmOutCh: '7.1ch',
                firmwareProfile: 's95h-tizen9',
                discoveryMode: 'verified-baseline'
            }), 'utf8');
            var plugin = pluginFactory({ statusPath: stPath });
            var st = plugin.status();
            assert.strictEqual(st.mmpcmPatched, true, 'status() must expose mmpcmPatched from status.json');
            assert.strictEqual(st.mchPcmOutCh, '7.1ch');
            assert.strictEqual(st.firmwareProfile, 's95h-tizen9');
            assert.strictEqual(st.discoveryMode, 'verified-baseline');
            try { fs.rmSync(tmpDir, { recursive: true, force: true }); } catch (e) {}

            // UI mock DOM check for mchPcmOutCh, firmwareProfile, and unavailable httpRouting
            var html = ui.renderPage('1.5.1-beta');
            var scriptMatch = html.match(/<script>([\s\S]*?)<\/script>/);
            var els = {};
            function mkEl(id) {
                if (!els[id]) {
                    els[id] = { id: id, value: '', textContent: '', checked: false, disabled: false, className: '', style: { display: '' }, addEventListener: function () {} };
                }
                return els[id];
            }
            var sandbox = {
                document: { getElementById: mkEl, execCommand: function () { return true; } },
                window: { location: { href: 'http://192.168.1.10:8080/p/audio-bridge/ui' } },
                fetch: function () {
                    return Promise.resolve({
                        ok: true,
                        status: 200,
                        text: function () {
                            return Promise.resolve(JSON.stringify({
                                helper: {
                                    state: 'active',
                                    output: 'earc',
                                    spdifFormat: 'MCH PCM',
                                    passThrough: 'off',
                                    mchPcmOutCh: '7.1ch',
                                    firmwareProfile: 's95h-tizen9',
                                    capabilities: { arch: 'armv7l', patchMode: 'native-layer0a' }
                                },
                                httpRouting: { available: false, reason: 'not-found', mounted: false },
                                config: { enabled: true }
                            }));
                        }
                    });
                },
                setInterval: null, clearInterval: null, Promise: Promise
            };
            vm.runInNewContext(scriptMatch[1], sandbox);
            return new Promise(function (resolve) { setTimeout(resolve, 20); }).then(function () {
                assert(els.stSpdif.textContent.indexOf('MCH PCM: 7.1ch') >= 0, 'stSpdif must display read-only MCH PCM: 7.1ch, got: ' + els.stSpdif.textContent);
                assert(els.stCaps.textContent.indexOf('s95h-tizen9') >= 0, 'stCaps must display firmwareProfile, got: ' + els.stCaps.textContent);
                assert(els.stHttp.textContent.indexOf('Unavailable (not-found)') >= 0, 'stHttp must display Unavailable (not-found), got: ' + els.stHttp.textContent);
            });
        });
    });

    chain = chain.then(function () {
        return test('v1.5.1-beta: SemanticPatcher --discover-check verifies S90C & S95H retail binaries when present', function () {
            var s90c = ['E:\\tmp\\vna_live_re\\libmmfplayer.so.0.0.0', 'E:\\tmp\\vna_live_re\\libgstffmpeg.so', 'E:\\tmp\\verify_round3\\libgstmmpcmsink.so'];
            var s95h = [
                'E:\\tmp\\s95h-issue1\\rootfs\\usr\\lib\\libmmfplayer.so.0.0.0',
                'E:\\tmp\\s95h-issue1\\rootfs\\usr\\lib\\gstreamer-1.0\\libgstffmpeg.so',
                'E:\\tmp\\s95h-issue1\\rootfs\\usr\\lib\\gstreamer-1.0\\libgstmmpcmsink.so'
            ];
            var haveS90c = s90c.every(function (p) { return fs.existsSync(p); });
            var haveS95h = s95h.every(function (p) { return fs.existsSync(p); });
            if (!haveS90c && !haveS95h) return;

            var dotnet = pack.resolveDotnetExe();
            var dll = path.join(__dirname, 'helper', 'bin', 'Release', 'netcoreapp3.1', 'audio-bridge.dll');
            function runDiscover(paths) {
                var r = childProcess.spawnSync(dotnet, ['--roll-forward', 'Major', dll, '--discover-check'].concat(paths), { encoding: 'utf8' });
                assert.strictEqual(r.status, 0, '--discover-check failed: ' + r.stdout + '\n' + r.stderr);
                return JSON.parse(r.stdout);
            }
            if (haveS90c) {
                var d90 = runDiscover(s90c);
                assert.strictEqual(d90.ok, true);
                assert.strictEqual(d90.firmwareId, 's90c-tizen9');
                assert.strictEqual(d90.patchCount, 37);
                assert.strictEqual(d90.degradedOptional.length, 0);
                assert.strictEqual(d90.mmpcmCaveLength, 76);
                assert.strictEqual(d90.swChannelsStackOffset, '0x1c');
            }
            if (haveS95h) {
                var d95 = runDiscover(s95h);
                assert.strictEqual(d95.ok, true);
                assert.strictEqual(d95.firmwareId, 's95h-tizen9');
                assert.strictEqual(d95.patchCount, 37);
                assert.strictEqual(d95.degradedOptional.length, 0);
                assert.strictEqual(d95.mmpcmCaveOffset, '0xbd78');
                assert.strictEqual(d95.mmpcmCaveLength, 76);
                assert.strictEqual(d95.swChannelsStackOffset, '0x24');
                var retCh = d95.patches.filter(function (p) { return p.label === 'mmf_ret_channels'; })[0];
                assert.strictEqual(retCh.fileOffset, '0x63fc8');
                assert.strictEqual(retCh.replacementHex, '0998');
                var initMl = d95.patches.filter(function (p) { return p.label === 'mmpcm_no_maxlat_init'; })[0];
                assert.strictEqual(initMl.fileOffset, '0x5840');
                assert.strictEqual(initMl.replacementHex, '00bf00bf');
            }
        });
    });

    chain = chain.then(function () {
        return test('Post-stop auto stock verification: Program.cs persists receipt, stopAndCleanup logs fresh receipt, rejects stale/wrong-source/missing-ts, & UI/start() surfaces it', function () {
            var progSrc = fs.readFileSync(path.join(__dirname, 'helper', 'Program.cs'), 'utf8');
            var mpSrc = fs.readFileSync(path.join(__dirname, 'helper', 'MusePatcher.cs'), 'utf8');
            assert(mpSrc.indexOf('public static bool IsLiveMuseServer(int pid)') >= 0, 'MusePatcher must define IsLiveMuseServer(pid)');
            assert(progSrc.indexOf('LAST_VERIFY_PATH = "/tmp/vetro-audio-bridge-last-verify.json"') >= 0, 'Program.cs must define LAST_VERIFY_PATH');
            assert(progSrc.indexOf('BuildVerifyStockReport(verifyPid, "watcher-stop")') >= 0, 'RunWatch teardown must call BuildVerifyStockReport');
            assert(progSrc.indexOf('BuildVerifyStockReport(pid, "restore-only")') >= 0, 'RunRestoreOnly must call BuildVerifyStockReport');
            assert(progSrc.indexOf('BuildVerifyStockReport(pid, "verify-stock")') >= 0, 'RunVerifyStock must call BuildVerifyStockReport');
            assert(progSrc.indexOf('!MusePatcher.IsLiveMuseServer(pid)') >= 0, 'BuildVerifyStockReport must validate live non-zombie muse-server PID');
            assert(progSrc.indexOf('bool verifyClean = !shouldRestore || (stopVerify != null && stopVerify.AllRxpStock);') >= 0, 'RunWatch must gate CLEAN_STOP_SENTINEL on post-stop verifyClean when patches were applied');
            assert(progSrc.indexOf('$"{target}.{Compat.ProcessId}.tmp"') >= 0, 'PersistVerifyStockReport must use per-PID temp file');
            assert.strictEqual(helperLib.LAST_VERIFY_PATH, '/tmp/vetro-audio-bridge-last-verify.json');

            // 1. Fresh post-stop receipt attached & logged by stopAndCleanup, stopUnitOnly consumes /tmp/vab.ok, WORK_DIR is removed and LAST_VERIFY_PATH is preserved
            var freshLogs = [];
            var stopUnitCmdSeen = '';
            var cleanCmdSeen = '';
            var freshReceipt = {
                ok: true,
                musePid: 22328,
                firmwareDiskOk: true,
                firmwareDetail: 's95h-tizen9:verified-baseline',
                allRxpStock: true,
                mappedCount: 3,
                entries: [{ library: '/usr/lib/libmmfplayer.so.0.0.0[r-xp@0x0]', bytes: 1024, diskSha256: 'deadbeef', memSha256: 'deadbeef', match: true }],
                source: 'watcher-stop',
                timestamp: new Date().toISOString()
            };
            var mgrFresh = helperLib.createHelperManager({
                pluginDir: __dirname,
                execute: function (cmd) {
                    if (cmd.indexOf('UNIT_STOPPED=') >= 0) {
                        stopUnitCmdSeen = cmd;
                        return Promise.resolve({ stdout: 'UNIT_STOPPED=inactive CLEAN_STOP=1\n', exit_code: 0 });
                    }
                    if (cmd.indexOf('rm -rf ') >= 0) {
                        cleanCmdSeen = cmd;
                        return Promise.resolve({ stdout: JSON.stringify(freshReceipt) + '\n', exit_code: 0 });
                    }
                    return Promise.resolve({ stdout: '', exit_code: 0 });
                },
                log: function (m) { freshLogs.push(m); }
            });

            // 2. Stale receipt, missing timestamp, and pre-stop verify-stock receipt must all be rejected by stopAndCleanup
            function makeStopMgr(receiptObj, logArr) {
                return helperLib.createHelperManager({
                    pluginDir: __dirname,
                    execute: function (cmd) {
                        if (cmd.indexOf('UNIT_STOPPED=') >= 0) {
                            return Promise.resolve({ stdout: 'UNIT_STOPPED=inactive CLEAN_STOP=1\n', exit_code: 0 });
                        }
                        if (cmd.indexOf('rm -rf ') >= 0) {
                            return Promise.resolve({ stdout: JSON.stringify(receiptObj) + '\n', exit_code: 0 });
                        }
                        return Promise.resolve({ stdout: '', exit_code: 0 });
                    },
                    log: function (m) { logArr.push(m); }
                });
            }
            var staleLogs = [];
            var mgrStale = makeStopMgr({
                ok: true, musePid: 1111, firmwareDiskOk: true, allRxpStock: true,
                source: 'watcher-stop', timestamp: new Date(Date.now() - 600000).toISOString()
            }, staleLogs);
            var badTsLogs = [];
            var mgrBadTs = makeStopMgr({
                ok: true, musePid: 1111, firmwareDiskOk: true, allRxpStock: true,
                source: 'watcher-stop', timestamp: ''
            }, badTsLogs);
            var wrongSrcLogs = [];
            var mgrWrongSrc = makeStopMgr({
                ok: false, musePid: 22328, firmwareDiskOk: true, allRxpStock: false,
                source: 'verify-stock', timestamp: new Date().toISOString()
            }, wrongSrcLogs);
            var mgrNoExec = helperLib.createHelperManager({ pluginDir: __dirname, log: function () {} });

            return mgrFresh.stopAndCleanup().then(function (r1) {
                assert.strictEqual(r1.ok, true);
                assert.strictEqual(r1.message, 'clean-stopped-by-watcher');
                assert(stopUnitCmdSeen.indexOf('rm -f /tmp/vab.ok') >= 0, 'stopUnitOnly must consume /tmp/vab.ok after reading CLEAN_STOP=1');
                assert(r1.verify && r1.verify.allRxpStock === true && r1.verify.musePid === 22328, 'fresh post-stop verify must be attached');
                assert(cleanCmdSeen.indexOf('rm -rf ' + helperLib.WORK_DIR + ' /tmp/vab.ok') >= 0, 'cleanup must remove WORK_DIR and /tmp/vab.ok');
                assert(cleanCmdSeen.indexOf('cat ' + helperLib.LAST_VERIFY_PATH) >= 0, 'cleanup must read LAST_VERIFY_PATH without deleting it');
                assert(freshLogs.some(function (l) { return l.indexOf('post-stop verify (watcher-stop): ok=true') >= 0 && l.indexOf('allRxpStock=true') >= 0; }), 'stopAndCleanup must log fresh verify summary');
                return mgrStale.stopAndCleanup();
            }).then(function (r2) {
                assert.strictEqual(r2.ok, true);
                assert.strictEqual(r2.verify, undefined, 'stale receipt older than stopStartedMs must NOT be attached');
                assert.strictEqual(staleLogs.some(function (l) { return l.indexOf('post-stop verify') >= 0; }), false, 'stale receipt must NOT be logged');
                return mgrBadTs.stopAndCleanup();
            }).then(function (r3) {
                assert.strictEqual(r3.verify, undefined, 'receipt with missing/invalid timestamp must NOT be attached');
                assert.strictEqual(badTsLogs.some(function (l) { return l.indexOf('post-stop verify') >= 0; }), false);
                return mgrWrongSrc.stopAndCleanup();
            }).then(function (r4) {
                assert.strictEqual(r4.verify, undefined, 'pre-stop verify-stock receipt must NOT be attached as post-stop verify');
                assert.strictEqual(wrongSrcLogs.some(function (l) { return l.indexOf('post-stop verify') >= 0; }), false);
                return mgrNoExec.stopAndCleanup();
            }).then(function (rNoExec) {
                assert.strictEqual(rNoExec.ok, false, 'stopAndCleanup without execute must resolve cleanly instead of throwing TypeError');

                // 3. index.js rejects invalid JSON shapes in lastVerifyPath, and start()/status()/GET /status/UI surface valid receipt cleanly
                var tmpDirV = fs.mkdtempSync(path.join(os.tmpdir(), 'ab-lastv-'));
                var lvPath = path.join(tmpDirV, 'last-verify.json');
                fs.writeFileSync(lvPath, '[]', 'utf8');
                var pluginBad = pluginFactory({ dir: __dirname, lastVerifyPath: lvPath });
                assert.strictEqual(pluginBad.status().lastVerify, null, 'tryReadLastVerify must reject JSON array');
                fs.writeFileSync(lvPath, '{"foo":1}', 'utf8');
                assert.strictEqual(pluginBad.status().lastVerify, null, 'tryReadLastVerify must reject object missing allRxpStock boolean');

                fs.writeFileSync(lvPath, JSON.stringify(freshReceipt), 'utf8');
                var pluginV = pluginFactory({
                    dir: __dirname,
                    lastVerifyPath: lvPath,
                    config: { get: function () { return { enabled: false }; }, set: function () {} },
                    execute: function (cmd) {
                        if (cmd.indexOf('UNIT_STOPPED=') >= 0) return Promise.resolve({ stdout: 'UNIT_STOPPED=inactive CLEAN_STOP=1\n', exit_code: 0 });
                        if (cmd.indexOf('rm -rf ') >= 0) return Promise.resolve({ stdout: JSON.stringify(freshReceipt) + '\n', exit_code: 0 });
                        if (cmd.indexOf('PP_MOUNTED=') >= 0) return Promise.resolve({ stdout: 'PP_PATH=\nPP_MOUNTED=0\nPP_JSON_BEGIN\nPP_JSON_END\n', exit_code: 0 });
                        if (cmd.indexOf('MOUNTED=') >= 0) return Promise.resolve({ stdout: 'MOUNTED=0\nSHA=' + wrtProfile.STOCK_RUNTIME_SHA256 + '\n', exit_code: 0 });
                        return Promise.resolve({ stdout: '{"ok":true,"message":"helper-not-staged"}\n', exit_code: 0 });
                    }
                });
                return pluginV.start().then(function () {
                    var st = pluginV.status();
                    assert.strictEqual(st.mmpcmPatched, false, 'mmpcmPatched defaults to false when helper inactive');
                    assert(st.lastVerify && st.lastVerify.allRxpStock === true && st.lastVerify.musePid === 22328, 'status() must expose lastVerify receipt');
                    return new Promise(function (resolve) {
                        var req = new EventEmitter();
                        req.method = 'GET';
                        var res = {
                            statusCode: 0, body: '', writableEnded: false,
                            writeHead: function (c) { res.statusCode = c; },
                            end: function (b) { res.body = String(b || ''); res.writableEnded = true; resolve(res); }
                        };
                        pluginV.route(req, res, 'status');
                    });
                }).then(function (rGet) {
                    var body = JSON.parse(rGet.body);
                    assert(body.lastVerify && body.lastVerify.allRxpStock === true, 'GET /status must expose lastVerify');
                    assert(Array.isArray(body.logs) && body.logs.some(function (l) { return l.indexOf('last stock verify (watcher-stop') >= 0 && l.indexOf('allRxpStock=true') >= 0; }), 'start() must log previous stock verify receipt in Recent Events');

                    // 4. UI renders Last Stock Verify chip from d.lastVerify
                    var htmlV = ui.renderPage('1.5.3-beta.1-hdmi');
                    assert(htmlV.indexOf('id="stVerify"') >= 0, 'UI must contain stVerify row');
                    var scriptMatchV = htmlV.match(/<script>([\s\S]*?)<\/script>/);
                    var elsV = {};
                    function mkElV(id) {
                        if (!elsV[id]) {
                            elsV[id] = { id: id, value: '', textContent: '', title: '', checked: false, disabled: false, className: '', style: { display: '' }, addEventListener: function () {} };
                        }
                        return elsV[id];
                    }
                    var sandboxV = {
                        document: { getElementById: mkElV, execCommand: function () { return true; } },
                        window: { location: { href: 'http://tv.local:8099/plugins/audio-bridge/s/test/api/ui' } },
                        fetch: function () {
                            return Promise.resolve({
                                ok: true,
                                status: 200,
                                text: function () { return Promise.resolve(JSON.stringify(body)); }
                            });
                        },
                        setInterval: null, clearInterval: null, Promise: Promise
                    };
                    vm.runInNewContext(scriptMatchV[1], sandboxV);
                    return new Promise(function (resolve) { setTimeout(resolve, 20); }).then(function () {
                        assert.strictEqual(elsV.stVerify.textContent, 'OK · watcher-stop · pid 22328', 'UI stVerify chip must show last stock verify result');
                        assert.strictEqual(elsV.stVerify.className, 'chip ok');
                        return pluginV.stop();
                    });
                }).then(function () {
                    try { fs.rmSync(tmpDirV, { recursive: true, force: true }); } catch (e) {}
                });
            });
        });
    });

    chain = chain.then(function () {
        return test('Issue #2 HdmiPassthrough foundation: config defaults, ExecStopPost safety/budget, diagnostics, UI Experimental controls & restore reset', function () {
            // 1. config.js defaults & strict boolean normalization
            assert.strictEqual(configLib.DEFAULTS.hdmiPassthrough, false, 'hdmiPassthrough MUST default to false (zero ring-0 by default)');
            assert.strictEqual(configLib.DEFAULTS.hdmiPassthroughEdid, true, 'hdmiPassthroughEdid MUST default to true');
            var cDef = configLib.normalize({});
            assert.strictEqual(cDef.hdmiPassthrough, false);
            assert.strictEqual(cDef.hdmiPassthroughEdid, true);
            assert.strictEqual(configLib.normalize({ hdmiPassthrough: 'true', hdmiPassthroughEdid: 'false' }).hdmiPassthrough, false, 'non-boolean hdmiPassthrough must stay false');
            assert.strictEqual(configLib.normalize({ hdmiPassthrough: true, hdmiPassthroughEdid: false }).hdmiPassthrough, true);
            assert.strictEqual(configLib.normalize({ hdmiPassthrough: true, hdmiPassthroughEdid: false }).hdmiPassthroughEdid, false);

            // 2. diagnostics.js read-only HDMI probe & includeHdmiModules archive option
            var diag = require('./diagnostics.js');
            var sysCmd = diag.buildSystemProbeCommand();
            assert(sysCmd.indexOf('=== HDMI ===') >= 0, 'system probe must include HDMI section');
            assert(sysCmd.indexOf('/sys/class/video4linux/video*/name') >= 0, 'system probe must scan video4linux hdmi_switch');
            assert(sysCmd.indexOf('sdp-hdmi') >= 0, 'system probe must check sdp-hdmi pm sysfs');
            var arcDefault = diag.buildArchiveCommand({});
            assert.strictEqual(arcDefault.indexOf('sdp_hdmi.ko'), -1, 'default diagnostics archive must NOT bundle HDMI modules');
            var arcHdmi = diag.buildArchiveCommand({ includeHdmiModules: true });
            assert(arcHdmi.indexOf('cmac.ko') >= 0 && arcHdmi.indexOf('sdp_hdmi.ko') >= 0 && arcHdmi.indexOf('tztv_hdmi_switch_api.ko') >= 0 && arcHdmi.indexOf('/lib/firmware/hdmiedid/4K_1/2.1FS/hdmi*') >= 0,
                'includeHdmiModules archive must pack cmac.ko, sdp_hdmi.ko, tztv_hdmi_switch_api.ko and 2.0/2.1FS EDIDs');
            var arcBoth = diag.buildArchiveCommand({ includeSdpAlsa: true, includeHdmiModules: true });
            assert(arcBoth.length < 1900, 'combined diagnostics archive command must stay well below 2010 B root-agent limit: ' + arcBoth.length);

            // 3. helper-manager.js ExecStopPost budget (< 2010 B) & quote/backslash-free rmmod vab_edid fallback
            var startCmds = [];
            var hm = helperLib.createHelperManager({
                pluginDir: __dirname,
                execute: function (cmd) {
                    startCmds.push(cmd);
                    return Promise.resolve({ stdout: 'UNIT_STOPPED=inactive CLEAN_STOP=0\n', exit_code: 0 });
                }
            });
            return hm.startWatcher(configLib.normalize({ hdmiPassthrough: false }), { ppWhitelistPath: ppWhitelist.STOCK_WHITELIST_PATH }).then(function () {
                var runCmd = startCmds.filter(function (c) { return c.indexOf('systemd-run') >= 0; })[0] || '';
                assert(runCmd.length > 0, 'systemd-run command missing');
                assert(runCmd.length < 2010, 'systemd-run command exceeds 2010 B SamsungTvRootAgent limit: ' + runCmd.length);
                assert(runCmd.indexOf('rmmod vab_edid') >= 0, 'ExecStopPost fallback must include rmmod vab_edid');
                var cfgCmd = startCmds.filter(function (c) { return c.indexOf('config.json.tmp') >= 0; })[0] || '';
                assert(cfgCmd.length > 0, 'writeHelperConfig command missing');

                // 4. UI rendering: Experimental section, status chips, sub-option disabled when main toggle OFF
                var html = ui.renderPage('1.5.3-beta.1-hdmi');
                assert(html.indexOf('id="cfgHdmiPassthrough"') >= 0, 'UI must contain cfgHdmiPassthrough toggle');
                assert(html.indexOf('id="cfgHdmiPassthroughEdid"') >= 0, 'UI must contain cfgHdmiPassthroughEdid sub-option');
                assert(html.indexOf('id="stHdmiPt"') >= 0 && html.indexOf('id="stHdmiPtDetail"') >= 0, 'UI must contain HDMI passthrough status chips');
                assert(html.indexOf('id="cfgIncludeHdmiModules"') >= 0, 'UI must contain includeHdmiModules diagnostics checkbox');
                var scriptMatch = html.match(/<script>([\s\S]*?)<\/script>/);
                var els = {};
                function mkEl(id) {
                    if (!els[id]) {
                        els[id] = { id: id, value: '', textContent: '', title: '', checked: false, disabled: false, className: '', style: { display: '' }, addEventListener: function () {} };
                    }
                    return els[id];
                }
                var mockStatus = {
                    version: '1.5.3-beta.1-hdmi',
                    running: true,
                    config: configLib.normalize({ hdmiPassthrough: true, hdmiPassthroughEdid: true }),
                    unitState: 'active',
                    helper: {
                        state: 'active',
                        musePid: 1234,
                        output: 'earc',
                        hdmiPassthrough: {
                            enabled: true,
                            state: 'loopback-active',
                            reason: 'hdmi4',
                            loopbackActive: true,
                            edidHooked: true,
                            activePort: 4,
                            pmState: 1,
                            vermagic: '13432690',
                            failClosedReason: ''
                        }
                    },
                    logs: []
                };
                var sandbox = {
                    document: { getElementById: mkEl, execCommand: function () { return true; } },
                    window: { location: { href: 'http://tv.local:8099/plugins/audio-bridge/s/test/api/ui' } },
                    fetch: function () {
                        return Promise.resolve({
                            ok: true,
                            status: 200,
                            text: function () { return Promise.resolve(JSON.stringify(mockStatus)); }
                        });
                    },
                    setInterval: null, clearInterval: null, Promise: Promise
                };
                vm.runInNewContext(scriptMatch[1], sandbox);
                return new Promise(function (resolve) { setTimeout(resolve, 20); }).then(function () {
                    assert.strictEqual(els.cfgHdmiPassthrough.checked, true);
                    assert.strictEqual(els.cfgHdmiPassthroughEdid.checked, true);
                    assert.strictEqual(els.cfgHdmiPassthroughEdid.disabled, false);
                    assert.strictEqual(els.stHdmiPt.textContent, 'loopback-active (HDMI 4) · EDID hooked');
                    assert.strictEqual(els.stHdmiPt.className, 'chip ok');
                });
            }).then(function () {
                // 5. POST /restore must reset hdmiPassthrough back to false
                var savedCfgH = { enabled: true, hdmiPassthrough: true, hdmiPassthroughEdid: true };
                var pluginH = pluginFactory({
                    id: 'audio-bridge',
                    dir: __dirname,
                    config: {
                        get: function () { return savedCfgH; },
                        set: function (v) { savedCfgH = v; }
                    },
                    execute: function () {
                        return Promise.resolve({ stdout: '{"ok":true,"allRxpStock":true}\n', exit_code: 0 });
                    }
                });
                return new Promise(function (resolve) {
                    var req = new EventEmitter();
                    req.method = 'POST';
                    var res = {
                        statusCode: 0, body: '', writableEnded: false,
                        writeHead: function (c) { res.statusCode = c; },
                        end: function (b) { res.body = String(b || ''); res.writableEnded = true; resolve(res); }
                    };
                    pluginH.route(req, res, 'restore');
                    req.emit('end');
                }).then(function (r) {
                    assert.strictEqual(r.statusCode, 200);
                    assert.strictEqual(savedCfgH.hdmiPassthrough, false, 'POST /restore must reset hdmiPassthrough to false');
                });
            });
        });
    });

    chain = chain.then(function () {
        return test('scripts/verify_hdmi_dump.py verifies S90C modules & ARMv7 CTA-861 EDID simulation when reference dump is present', function () {
            var scriptPath = path.join(__dirname, 'scripts', 'verify_hdmi_dump.py');
            assert(fs.existsSync(scriptPath), 'scripts/verify_hdmi_dump.py missing');
            var pyCompile = childProcess.spawnSync('python', ['-m', 'py_compile', scriptPath], { encoding: 'utf8' });
            assert.strictEqual(pyCompile.status, 0, 'verify_hdmi_dump.py syntax error: ' + pyCompile.stderr);
            var refDir = 'E:\\tmp\\hdmi_ref';
            if (fs.existsSync(path.join(refDir, 'sdp_hdmi.ko'))) {
                var r = childProcess.spawnSync('python', [scriptPath, refDir, '--json'], { encoding: 'utf8' });
                assert.strictEqual(r.status, 0, 'verify_hdmi_dump.py failed:\n' + r.stdout + '\n' + r.stderr);
                var rep = JSON.parse(r.stdout);
                assert.strictEqual(rep.verdict, 'PASS');
                assert.strictEqual(rep.discovery.socTopology, 'pontusm-hrx');
                assert.strictEqual(rep.discovery.hasStateMachineSem, true);
                assert.strictEqual(rep.discovery.hasEarcPortGuard, true);
                assert.strictEqual(rep.modules.length, 4);
                assert.strictEqual(rep.edidSim.length, 8);
                assert.strictEqual(rep.edgeGuards.nullPtr.ok, true);
                assert.strictEqual(rep.edgeGuards['numBlocks=0'].ok, true);
                assert.strictEqual(rep.edgeGuards['numBlocks=1'].ok, true);
            }
        });
    });

    chain.then(function () {
        console.log('\nTEST SUMMARY: ' + passed + ' passed, ' + failed + ' failed');
        process.exit(failed > 0 ? 1 : 0);
    });
}

runAll();
