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
        return test('manifest.json uses migrated audio-bridge v1.5.10-beta identity', function () {
            var m = JSON.parse(fs.readFileSync(path.join(__dirname, 'manifest.json'), 'utf8'));
            assert.strictEqual(m.id, 'audio-bridge');
            assert.strictEqual(m.name, 'Lossless Audio Bridge');
            assert.strictEqual(m.version, '1.5.10-beta');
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
            assert(path.basename(res.outFile) === 'audio-bridge-1.5.10-beta.vplugin', 'unexpected vplugin filename: ' + res.outFile);
            assert(res.bundleBytes < 512 * 1024, 'bundle exceeds 512 KB Vetro limit: ' + res.bundleBytes);
            assert(res.fileCount === pack.PLUGIN_FILES.length, 'unexpected file count');
            assert(pack.PLUGIN_FILES.indexOf('scripts/verify_hdmi_dump.py') < 0, 'verify_hdmi_dump.py must stay excluded from .vplugin');
            assert(res.helperInfo && res.helperInfo.dllBytes > 8000, 'helper DLL too small');
        });
    });

    var _devCliDllCache = '';
    function ensureDevCliDll() {
        if (_devCliDllCache && fs.existsSync(_devCliDllCache)) return _devCliDllCache;
        var dotnet = pack.resolveDotnetExe();
        var csproj = path.join(__dirname, 'helper', 'AudioBridge.csproj');
        var outDir = path.join(__dirname, 'helper', 'bin', 'DevCli');
        var b = childProcess.spawnSync(dotnet, ['build', csproj, '-c', 'Release', '-p:DevCli=true', '-o', outDir, '--nologo'], {
            cwd: __dirname,
            encoding: 'utf8'
        });
        assert.strictEqual(b.status, 0, 'DEV_CLI dotnet build failed:\n' + b.stdout + '\n' + b.stderr);
        var dll = path.join(outDir, 'audio-bridge.dll');
        assert(fs.existsSync(dll), 'DEV_CLI audio-bridge.dll missing at ' + dll);
        _devCliDllCache = dll;
        return dll;
    }

    chain = chain.then(function () {
        return test('.NET Core 3.1 (rollForward Major) helper DEV_CLI --self-test passes & prod Release excludes DEV_CLI flags', function () {
            var dotnet = pack.resolveDotnetExe();
            var prodDll = path.join(__dirname, 'helper', 'bin', 'Release', 'netcoreapp3.1', 'audio-bridge.dll');
            var devFlags = ['--self-test', '--smoke-play', '--bench-native', '--discover-check', '--hdmi-discover-check'];
            for (var fi = 0; fi < devFlags.length; fi++) {
                var rp = childProcess.spawnSync(dotnet, ['--roll-forward', 'Major', prodDll, devFlags[fi]], { encoding: 'utf8' });
                assert.strictEqual(rp.status, 2, 'prod Release DLL must reject ' + devFlags[fi] + ' with exit code 2, got ' + rp.status);
            }
            var rEmpty = childProcess.spawnSync(dotnet, ['--roll-forward', 'Major', prodDll], { encoding: 'utf8' });
            assert.strictEqual(rEmpty.status, 2, 'prod Release DLL with no args must exit 2, got ' + rEmpty.status);

            var devDll = ensureDevCliDll();
            var prodSz = fs.statSync(prodDll).size;
            var devSz = fs.statSync(devDll).size;
            assert(devSz - prodSz >= 50000, 'prod Release DLL should be >= 50 KB smaller than DEV_CLI DLL (prod=' + prodSz + ', dev=' + devSz + ')');

            var r = childProcess.spawnSync(dotnet, ['--roll-forward', 'Major', devDll, '--self-test'], {
                encoding: 'utf8'
            });
            assert.strictEqual(r.status, 0, 'self-test failed: ' + r.stdout + '\n' + r.stderr);
            var m = JSON.parse(fs.readFileSync(path.join(__dirname, 'manifest.json'), 'utf8'));
            var parsed = helperLib.parseJsonLine(r.stdout);
            assert(parsed && parsed.ok === true && parsed.selfTest === 'PASS', 'unexpected self-test JSON: ' + r.stdout);
            assert.strictEqual(parsed.version, m.version, 'helper --self-test version must match manifest.json');
            assert.strictEqual(parsed.patches, 37);
            assert.strictEqual(parsed.regionBytes, 2502);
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
                'for name, base, expected_len in [("Code3B", 0x1393e0, 168), ("CodeSetArgDup", 0x139488, 34), ("CodeAutoplugAc3", 0x1394ac, 68), ("Code3A", 0x1394f0, 52), ("CodeWaitMmpcm", 0x139524, 38), ("CodeIni", 0x13954c, 52), ("CodeTrackCap", 0x139580, 18), ("CodeTrackInfoCap", 0x139594, 12), ("Code3BHelper", 0x139ac0, 266), ("AttachProbe", 0x139bcc, 112), ("CodeProbe", 0x139c3c, 362), ("CodeSpatialCave", 0x0e6020, 980)]:',
                '    b = parse_arr(name)',
                '    assert len(b) == expected_len, f"{name} len {len(b)} != {expected_len}"',
                '    code_slice = b[:52] if name == "CodeAutoplugAc3" else b',
                '    insns = list(md.disasm(code_slice, base))',
                '    dec_bytes = sum(i.size for i in insns)',
                '    assert dec_bytes == len(code_slice), f"{name} undecoded bytes {dec_bytes} != {len(code_slice)}"',
                '    txt = "\\n".join(f"{i.address:#x}: {i.mnemonic} {i.op_str}" for i in insns)',
                '    if name == "Code3B":',
                '        assert "addw sb, r7, #0x4e0" in txt, "Code3B must read 5-slot CreateTable at HDR+0x4e0"',
                '        assert "bl #0x139488" in txt and "bl #0x139ac0" in txt, "Code3B must branch to relocated CodeSetArgDup @ 0x139488 and Code3BHelper @ 0x139ac0"',
                '        assert "ldr r3, [r7, #0x7c]" in txt and "blx r3" in txt, "Code3B must conditionally call HDR+0x7c spatialAttachFnAddr"',
                '    if name == "Code3A":',
                '        assert "ldr r3, [r7, #0x7c]" in txt and "blx r3" in txt, "Code3A must conditionally call HDR+0x7c spatialAttachFnAddr"',
                '    if name == "CodeSpatialCave":',
                '        assert "movt r2, #0x3150" in txt or "0x3150" in txt, "CodeSpatialCave must check VSP1 LE magic 0x31505356"',
                '        assert "movw r1, #0x150" in txt and "tst.w r0, #0x140" in txt, "CodeSpatialCave must enable BUFFER|EVENT_DOWNSTREAM|EVENT_FLUSH (0x150)"',
                '        assert "dmb ish" in txt, "CodeSpatialCave must use dmb ish around SHM wp/rp"',
                '    if name == "CodeAutoplugAc3":',
                '        assert txt.count("blx #0x228c8") == 2, "CodeAutoplugAc3 must call strstr@plt twice (x-ac3 & x-eac3)"',
                '        assert txt.count("cmp r1, #0x5f") == 2, "CodeAutoplugAc3 must guard against both audio/x-ac3_tz and audio/x-eac3_tz"',
                '        assert "b.w #0xb85b8" in txt and "b.w #0xb860c" in txt, "CodeAutoplugAc3 must branch back to block/skip"',
                '        assert b[52:60] == b"x-ac3\\x00\\x00\\x00" and b[60:68] == b"x-eac3\\x00\\x00", "CodeAutoplugAc3 string table mismatch"',
                '    if name == "CodeProbe":',
                '        assert txt.count("dmb") >= 2, "CodeProbe must contain >= 2 dmb ish barriers for 3-step seqlock"',
                '        assert "#0x10c" in txt, "CodeProbe must call klass->set_caps at +0x10c"',
                '        assert "ldm.w" in txt and "stm.w" in txt, "[M6] CodeProbe must use LDM/STM HDR snapshot"',
                '        assert "ldr.w r8, [r7, #0x84]" in txt, "[M2] CodeProbe must force rglimiter enabled=false (HDR+0x84) for 1.0/2.0 streams"',
                '        assert "pop.w" in txt and "pc" in txt, "CodeProbe must return GST_PAD_PROBE_OK via pop.w {.., pc}"',
                '    if name == "CodeIni":',
                '        assert "str r2, [r3, #0x10]" in txt, "CodeIni must also write http_max_size_bytes at +0x2678 ([r3, #0x10])"',
                '    if name == "Code3BHelper":',
                '        assert "str r6, [r3]" not in txt, "Code3BHelper must not overwrite *swChPtr (leave active-track CodeProbe as sole writer)"',
                '        assert "addw r1, r4, #0x68" in txt and "addw r2, r4, #0x38" in txt, "[M1] Code3BHelper must locate slots[13] (+0x68) and slots[7] (+0x38) for GList splice"',
                '        assert "ldrls.w r2, [r5, #0x84]" in txt, "[M2] Code3BHelper must force rglimiter enabled=false (HDR+0x84) for 1.0/2.0 streams"',
                '        assert "movs r2, #1" in txt, "Code3BHelper must pass odd initial lastGen=1 to AttachProbe so active-track CodeProbe populates *swChPtr on buffer #1"',
                '    if name == "AttachProbe":',
                '        assert "movs r1, #0x10" in txt, "AttachProbe must pass GST_PAD_PROBE_TYPE_BUFFER == 0x10"',
                '        assert "movs r1, #4" not in txt, "AttachProbe must never pass 0x04 (DATA_DOWNSTREAM)"',
                'retired = parse_arr("CodeProbeRetiredStub")',
                'assert len(retired) == 18, f"CodeProbeRetiredStub len {len(retired)} != 18"',
                'ret_ins = list(md.disasm(retired, 0x139c3c))',
                'assert sum(i.size for i in ret_ins) == 18, "CodeProbeRetiredStub undecoded bytes"',
                'ret_txt = "\\n".join(f"{i.address:#x}: {i.mnemonic} {i.op_str}" for i in ret_ins)',
                'assert "nop" in ret_txt and "movs r0, #2" in ret_txt and "bx lr" in ret_txt, f"CodeProbeRetiredStub invalid: {ret_txt}"',
                'sp_ret = parse_arr("CodeSpatialTapRetiredStub")',
                'assert len(sp_ret) == 4, f"CodeSpatialTapRetiredStub len {len(sp_ret)} != 4"',
                'sp_ins = list(md.disasm(sp_ret, 0x0e6280))',
                'assert sum(i.size for i in sp_ins) == 4, "CodeSpatialTapRetiredStub undecoded bytes"',
                'sp_txt = "\\n".join(f"{i.mnemonic} {i.op_str}" for i in sp_ins)',
                'assert sp_txt == "movs r0, #2\\nbx lr", f"CodeSpatialTapRetiredStub invalid: {sp_txt}"',
                'm_ap = re.search(r"new\\(\\"mmf_autoplug_truehd_noini\\"[^;]*?H\\(\\"([0-9A-Fa-f]+)\\"\\)\\s*,\\s*H\\(\\"([0-9A-Fa-f]+)\\"\\)\\s*\\)", src, re.S)',
                'assert m_ap, "mmf_autoplug_truehd_noini missing"',
                'ap_rep = bytes.fromhex(m_ap.group(2))',
                'assert len(ap_rep) == 84, f"autoplug replacement len {len(ap_rep)} != 84"',
                'ap_ins = list(md.disasm(ap_rep[:68], 0x0b8564))',
                'assert sum(i.size for i in ap_ins) == 68, "autoplug code undecoded bytes"',
                'ap_txt = "\\n".join(f"{i.address:#x}: {i.mnemonic} {i.op_str}" for i in ap_ins)',
                'assert "ldr r3, [r7, #0x7c]" in ap_txt and "blx r3" in ap_txt, "autoplug inline must call HDR+0x7c spatialAttachFnAddr"',
                'assert ap_txt.count("blx #0x228c8") == 1, "autoplug inline must call strstr@plt once (true-hd)"',
                'assert "b.w #0x1394ac" in ap_txt, "autoplug inline must branch to CodeAutoplugAc3 @ 0x1394ac"',
                'assert ap_rep[68:72] == bytes.fromhex("36100800"), "HDR PC-rel offset mismatch"',
                'assert ap_rep[72:80] == b"true-hd\\x00"',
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
            assert.strictEqual(pNgt.dialogBoostDb, 5);
            assert.strictEqual(pNgt.nightStyle, undefined, 'presetForId must preserve nightStyle');
            assert.strictEqual(pNgt.nightVolumeGuard, undefined, 'presetForId must preserve nightVolumeGuard');
            assert.strictEqual(configLib.DEFAULTS.nightStyle, 'deep');
            assert.strictEqual(configLib.DEFAULTS.nightVolumeGuard, true);
            assert.deepStrictEqual(configLib.VALID_NIGHT_STYLES, ['deep', 'spatial', 'gentle']);
            assert.strictEqual(configLib.normalize({ nightStyle: 'spatial' }).nightStyle, 'spatial');
            assert.strictEqual(configLib.normalize({ nightStyle: 'gentle' }).nightStyle, 'gentle');
            assert.strictEqual(configLib.normalize({ nightStyle: 'bogus' }).nightStyle, 'deep');
            assert.strictEqual(configLib.normalize({ nightVolumeGuard: false }).nightVolumeGuard, false);
            assert.strictEqual(configLib.normalize({}).nightVolumeGuard, true);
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
                assert.strictEqual(nb.dialogBoostDb, 5);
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
            var currentFp = 'true|cinema|spatial-ai|deep|6.00|0.00|false|true|false|bit-exact|auto-mch|full|60|true|67108864|5.00|true|false|false|true';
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
                        var fp = synced ? 'true|original|spatial-ai|deep|6.00|0.00|false|false|false|bit-exact|auto-mch|full|60|true|67108864|5.00|true|false|false|true' : currentFp;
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
            var dll = ensureDevCliDll();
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
                    var htmlV = ui.renderPage('1.5.7-beta');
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
return test('Wave 1 [CM1]: dedicated helper-tests/AudioBridge.Tests passes (including [D1]/[D2]/[D7]) & .vplugin compaction is ES5/CSP-safe and excludes helper-tests', function () {
            var dotnet = pack.resolveDotnetExe();
            var csproj = path.join(__dirname, 'helper-tests', 'AudioBridge.Tests.csproj');
            var b = childProcess.spawnSync(dotnet, ['build', csproj, '-c', 'Release', '--nologo'], {
                cwd: __dirname,
                encoding: 'utf8'
            });
            assert.strictEqual(b.status, 0, 'helper-tests build failed:\n' + b.stdout + '\n' + b.stderr);
            var testDll = path.join(__dirname, 'helper-tests', 'bin', 'Release', 'netcoreapp3.1', 'AudioBridge.Tests.dll');
            var r = childProcess.spawnSync(dotnet, ['--roll-forward', 'Major', testDll], { encoding: 'utf8' });
            assert.strictEqual(r.status, 0, 'helper-tests failed:\n' + r.stdout + '\n' + r.stderr);
            var mT = JSON.parse(fs.readFileSync(path.join(__dirname, 'manifest.json'), 'utf8'));
            var parsed = helperLib.parseJsonLine(r.stdout);
            assert(parsed && parsed.ok === true && parsed.selfTest === 'PASS', 'unexpected helper-tests JSON: ' + r.stdout);
            assert.strictEqual(parsed.version, mT.version, 'AudioBridge.Tests version must match manifest.json');
            assert.strictEqual(parsed.hdmiPassthroughFoundation, true);
            assert.strictEqual(parsed.patches, 37);

            // Verify pack.PLUGIN_FILES excludes helper-tests & .vplugin has compacted LF-only ES5 JS
            for (var pi = 0; pi < pack.PLUGIN_FILES.length; pi++) {
                assert.strictEqual(pack.PLUGIN_FILES[pi].indexOf('helper-tests'), -1, 'pack must never include helper-tests');
            }
            var bundlePath = path.join(__dirname, 'dist', 'audio-bridge-1.5.10-beta.vplugin');
            var bundleRaw = fs.readFileSync(bundlePath, 'utf8');
            var bundleObj = JSON.parse(bundleRaw);
            var bundledNames = Object.keys(bundleObj.files);
            assert.strictEqual(bundledNames.some(function (n) { return n.indexOf('helper-tests') >= 0; }), false, 'bundle must not contain helper-tests');
            assert(Buffer.byteLength(bundleRaw, 'utf8') < 471040, 'Optimized bundle should stay below 460 KB (vs 528 KB limit), got ' + Buffer.byteLength(bundleRaw, 'utf8'));
            for (var bi = 0; bi < bundledNames.length; bi++) {
                var bn = bundledNames[bi];
                var btxt = bundleObj.files[bn];
                assert.strictEqual(btxt.indexOf('\r'), -1, bn + ' inside .vplugin must be LF-normalized (no CR)');
                if (/\.js$/i.test(bn)) {
                    new vm.Script(btxt, { filename: 'bundled:' + bn });
                }
            }
            // Verify minified ui.js renders valid, strictly smaller HTML whose inline <script> parses cleanly as ES5 and matches source DOM behavior
            var uiMod = { exports: {} };
            vm.runInNewContext('(function(module, exports, require){' + bundleObj.files['ui.js'] + '})', { Buffer: Buffer })(uiMod, uiMod.exports, require);
            var minHtml = uiMod.exports.renderPage('1.5.7-beta');
            var srcHtml = ui.renderPage('1.5.7-beta');
            assert(minHtml.length < srcHtml.length, 'minified ui.js HTML must be strictly smaller than source HTML');
            assert(minHtml.indexOf('id="cfgEnabled"') >= 0 && minHtml.indexOf('id="cfgHdmiPassthrough"') >= 0 && minHtml.indexOf('<style>') >= 0,
                'minified ui.js HTML missing expected controls/style');
            var minScriptM = minHtml.match(/<script>([\s\S]*?)<\/script>/);
            assert(minScriptM && minScriptM[1].length > 500, 'minified ui.js missing inline <script>');
            new vm.Script(minScriptM[1], { filename: 'bundled:ui.js:inline-script' });

            // compactJsForBundle edge cases: strings with // and /* */, regex literals with \/ and /*, division, return /re/,
            // regex after if (...), dot-property keyword division (obj.in / 2), multiline string preservation, block comment newlines
            var edgeSrc = [
                "'use strict';",
                '  // top comment',
                '  var url = "http://192.168.1.10:8099/api/*keep*/"; // trailing',
                '  var re1 = /foo\\/bar\\/*baz/gi;',
                '  var div = (10 / 2) / 5; /* inline comment */',
                '  var obj = { "in": 12 };',
                '  var dotDiv = obj.in / 2; var quoteStar = "/*"; // strip-dot-comment',
                '  var mlStr = "a \\\n  b";',
                '  function f(x) {',
                '    if (x) return /a[//]b/.test(x) && /a[/*]b/.test("a*b");',
                '    return false;',
                '  }',
                '  var ifRe = false; if (url) /a[//]b/.test("a/b") && (ifRe = true);',
                '  var a = 1/*\n*/var b = 2;'
            ].join('\r\n');
            var compactedEdge = pack.compactJsForBundle(edgeSrc, 'edge.js');
            assert.strictEqual(compactedEdge.indexOf('\r'), -1);
            assert(compactedEdge.indexOf('http://192.168.1.10:8099/api/*keep*/') >= 0, 'string literal with // and /* must be preserved');
            assert(compactedEdge.indexOf('/foo\\/bar\\/*baz/gi') >= 0, 'regex literal must be preserved');
            assert.strictEqual(compactedEdge.indexOf('top comment'), -1, 'line comment must be stripped');
            assert.strictEqual(compactedEdge.indexOf('strip-dot-comment'), -1, 'line comment after obj.in / 2 must be stripped');
            var edgeSandbox = {};
            vm.runInNewContext(compactedEdge + '\nthis.res = JSON.stringify([url, re1.test("foo/barbaz"), div, dotDiv, quoteStar, mlStr, f("a/b"), ifRe, a, b]);', edgeSandbox);
            assert.deepStrictEqual(JSON.parse(edgeSandbox.res), ['http://192.168.1.10:8099/api/*keep*/', true, 1, 6, '/*', 'a   b', true, true, 1, 2]);
        });
    });

    chain = chain.then(function () {
        return test('Wave 1 [H3]: buildRestoreTvDspSnippet calls amixer controls ONCE, cleans temp file, handles failures, & gives >=170 B startWatcher headroom', function () {
            var snip = helperLib.buildRestoreTvDspSnippet();
            assert(Buffer.byteLength(snip, 'utf8') <= 1030, 'buildRestoreTvDspSnippet must be <= 1030 B, got ' + Buffer.byteLength(snip, 'utf8'));
            var ppUnknown = ppWhitelist.buildExecStopPostSnippet('');
            var ppKnown = ppWhitelist.buildExecStopPostSnippet('/usr/etc/plusplayer_whitelist_conf.ini');
            assert(ppUnknown.indexOf('for i in 1 2 3 4 5') >= 0 && ppUnknown.indexOf('while grep') === -1, 'pp-whitelist ExecStopPost (unknown) must keep bounded 5-iteration loop');
            assert(ppKnown.indexOf('for i in 1 2 3 4 5') >= 0 && ppKnown.indexOf('while grep') === -1, 'pp-whitelist ExecStopPost (known) must keep bounded 5-iteration loop');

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
                return mgr.startWatcher(cfg, { parentGraceSec: 90 });
            }).then(function () {
                var srCmds = watchCmds.filter(function (c) { return c.indexOf('systemd-run') >= 0; });
                assert.strictEqual(srCmds.length, 2);
                assert(srCmds[0].indexOf('--unit=' + helperLib.UNIT_NAME) >= 0 && srCmds[0].indexOf(' -u ') === -1, 'startWatcher(45) must use Tizen-verified --unit=' + helperLib.UNIT_NAME + ' (not -u)');
                assert(srCmds[1].indexOf('--unit=' + helperLib.UNIT_NAME) >= 0 && srCmds[1].indexOf(' -u ') === -1, 'startWatcher(90) must use Tizen-verified --unit=' + helperLib.UNIT_NAME + ' (not -u)');
                assert(Buffer.byteLength(srCmds[0], 'utf8') <= 1845, 'startWatcher(45,empty) must be <= 1845 B (>=152 B headroom), got ' + Buffer.byteLength(srCmds[0], 'utf8'));
                assert(Buffer.byteLength(srCmds[1], 'utf8') <= 1865, 'startWatcher(90,empty) must be <= 1865 B (>=132 B headroom), got ' + Buffer.byteLength(srCmds[1], 'utf8'));

                var shBin = fs.existsSync('/bin/sh') ? '/bin/sh' : 'C:\\Program Files\\Git\\bin\\sh.exe';
                if (fs.existsSync(shBin)) {
                    var logFile = path.join(os.tmpdir(), 'vab_h3_' + process.pid + '_' + Date.now() + '.log').replace(/\\/g, '/');
                    function runCounted(spkVal, failBusctl) {
                        var shScript = [
                            'vconftool(){ echo "file/private/sound/feature/SpeakerSelection, value = ' + spkVal + ' (int)"; }',
                            'amixer(){ if [ "$3" = controls ]; then echo "CONTROLS_CALL" >> "' + logFile + '"; echo "numid=188,iface=MIXER,name=\'dnse 3d sound enable\'"; echo "numid=173,iface=MIXER,name=\'dnse scene info\'"; echo "numid=172,iface=MIXER,name=\'dnse ai sound\'"; elif [ "$3" = cset ]; then echo "CSET:$4:$5" >> "' + logFile + '"; else echo "  : values=0,0,0,0"; fi; }',
                            failBusctl
                                ? 'busctl(){ return 1; }'
                                : 'busctl(){ shift 5; echo "CALL:$*" >> "' + logFile + '"; case "$1|$2|$3|$4" in "GetSoundMode|u|1|") echo "ui 5 0";; "GetSoundMode|u|0|") echo "ui 1 0";; "GetAutoVolume|u|1|") echo "ui 0 0";; "GetAutoVolume|u|0|") echo "ui 1 0";; "GetAiAudioSceneBased|||") echo "ii 1 0";; Get7bandEqualizer*) echo "ii 50 0";; *) echo "i 0";; esac; }',
                            'sleep(){ echo "SLEEP:$1" >> "' + logFile + '"; }',
                            'rm -f "' + logFile + '"',
                            snip,
                            'rc=$?',
                            'ls /tmp/vab.$$ >/dev/null 2>&1 && echo "LEFTOVER_TMP" >> "' + logFile + '" || true',
                            '[ -f "' + logFile + '" ] && cat "' + logFile + '" || true',
                            'rm -f "' + logFile + '"',
                            'exit $rc'
                        ].join('\n');
                        var r = childProcess.spawnSync(shBin, ['-c', shScript], { encoding: 'utf8' });
                        assert.strictEqual(r.status, 0, 'H3 mock sh failed: ' + r.stderr);
                        return String(r.stdout || '');
                    }
                    var tvOut = runCounted(0, false);
                    var ctrlMatches = tvOut.match(/CONTROLS_CALL/g) || [];
                    assert.strictEqual(ctrlMatches.length, 1, 'buildRestoreTvDspSnippet must call amixer controls EXACTLY once on TV speakers, got ' + ctrlMatches.length);
                    assert.strictEqual(tvOut.indexOf('LEFTOVER_TMP'), -1, 'temp file /tmp/vab.$$ must be removed');
                    assert(tvOut.indexOf('CSET:numid=188:off') >= 0 && tvOut.indexOf('CSET:numid=188:off') < tvOut.indexOf('CALL:SetSoundMode uu 5 0'), 'Hard Interlock 3D=off before SetSoundMode');

                    var extOut = runCounted(2, false);
                    assert.strictEqual((extOut.match(/CONTROLS_CALL/g) || []).length, 0, 'external speaker must make 0 amixer controls calls');

                    // Failure path: busctl returns error 1 -> snippet must not crash with syntax error and must still clean temp file
                    var errOut = runCounted(0, true);
                    assert.strictEqual(errOut.indexOf('LEFTOVER_TMP'), -1, 'temp file must be cleaned even when busctl fails');
                    assert(errOut.indexOf('CSET:numid=188:off') >= 0, 'Hard Interlock 3D=off must still run even when busctl fails');
                }
            });
        });
    });

    chain = chain.then(function () {
        return test('Wave 1 [N1]: stop() calls stopUnitOnly first, skips redundant diagnostics cleanup & WRT sha256sum, and wrtUninstall only respawns idle wrt-loader when unmounted', function () {
            var uFull = wrtProfile.buildUninstallCommand();
            var uFast = wrtProfile.buildUninstallCommand({ skipSha: true });
            var ppFull = ppWhitelist.buildUninstallCommand(ppWhitelist.STOCK_WHITELIST_PATH);
            var ppFastKnown = ppWhitelist.buildUninstallCommand(ppWhitelist.STOCK_WHITELIST_PATH, { skipStatus: true });
            var ppFastUnknown = ppWhitelist.buildUninstallCommand('', { skipStatus: true });
            assert.strictEqual(ppFull.indexOf('PP_JSON_BEGIN') >= 0, true, 'default ppWhitelist uninstall keeps full status JSON');
            [ppFastKnown, ppFastUnknown].forEach(function (cmd) {
                assert.strictEqual(cmd.indexOf('\\'), -1, 'ppUninstall(skipStatus) must have zero backslashes');
                assert.strictEqual(cmd.indexOf('PP_JSON_BEGIN'), -1, 'ppUninstall(skipStatus) must skip cat/JSON status');
                assert.strictEqual(cmd.indexOf('cat '), -1, 'ppUninstall(skipStatus) must not invoke cat');
                assert(cmd.indexOf('PP_MOUNTED=') >= 0, 'ppUninstall(skipStatus) must still emit PP_MOUNTED=');
            });
            assert.strictEqual(uFull.indexOf('\\'), -1, 'wrtUninstall must have zero backslashes');
            assert.strictEqual(uFast.indexOf('\\'), -1, 'wrtUninstall(skipSha) must have zero backslashes');
            assert.strictEqual(uFast.indexOf('sha256sum'), -1, 'wrtUninstall(skipSha) must skip sha256sum');
            assert(uFull.indexOf('pidof /usr/bin/wrt-loader') >= 0 && uFull.indexOf('pidof wrt-loader') >= 0, 'wrtUninstall must try full-path and basename pidof wrt-loader');
            assert(uFull.indexOf('for _d in /proc/[0-9]*') >= 0, 'wrtUninstall must keep safe /proc/[0-9]* fallback when pidof unavailable or misses');
            assert(uFull.indexOf('[ -r "/proc/$_p/cmdline" ] || return 0') >= 0, 'wrtUninstall must guard /proc/<pid>/cmdline readability');
            assert(uFull.indexOf('pidof wrt-loader') < uFull.indexOf('fi; rm -f'), 'RESPAWN_IDLE_WRT_SNIPPET must live strictly inside if grep -q mountinfo branch');

            var shBin = fs.existsSync('/bin/sh') ? '/bin/sh' : 'C:\\Program Files\\Git\\bin\\sh.exe';
            if (fs.existsSync(shBin)) {
                assert.strictEqual(childProcess.spawnSync(shBin, ['-n', '-c', uFull], { encoding: 'utf8' }).status, 0, 'uFull sh -n failed');
                assert.strictEqual(childProcess.spawnSync(shBin, ['-n', '-c', uFast], { encoding: 'utf8' }).status, 0, 'uFast sh -n failed');
                assert.strictEqual(childProcess.spawnSync(shBin, ['-n', '-c', ppFastKnown], { encoding: 'utf8' }).status, 0, 'ppFastKnown sh -n failed');
                assert.strictEqual(childProcess.spawnSync(shBin, ['-n', '-c', ppFastUnknown], { encoding: 'utf8' }).status, 0, 'ppFastUnknown sh -n failed');
                // Simulate unmounted pp-whitelist with skipStatus -> zero nsenter calls & PP_MOUNTED=0
                [ppFastKnown, ppFastUnknown].forEach(function (ppCmd) {
                    var ppMock = [
                        'grep(){ if [ "$1" = "-c" ]; then echo 0; fi; return 1; }',
                        'nsenter(){ echo "PP_NSENTER_CALLED:$*"; }',
                        ppCmd
                    ].join('\n');
                    var rPp = childProcess.spawnSync(shBin, ['-c', ppMock], { encoding: 'utf8' });
                    assert.strictEqual(rPp.status, 0, 'ppFast mock failed: ' + rPp.stderr);
                    assert.strictEqual(rPp.stdout.indexOf('PP_NSENTER_CALLED'), -1, 'unmounted ppUninstall(skipStatus) must invoke 0 nsenter calls');
                    assert(rPp.stdout.indexOf('PP_MOUNTED=0') >= 0, 'unmounted ppUninstall(skipStatus) must output PP_MOUNTED=0, got: ' + rPp.stdout);
                });
                // Simulate unmounted /proc/1/mountinfo -> pidof & kill must NEVER be called!
                var logF = path.join(os.tmpdir(), 'vab_n1_' + process.pid + '_' + Date.now() + '.log').replace(/\\/g, '/');
                var mockScript = [
                    'grep(){ return 1; }',
                    'pidof(){ echo "PIDOF_CALLED" >> "' + logF + '"; echo 9999; }',
                    'nsenter(){ echo "NSENTER_CALLED:$*" >> "' + logF + '"; }',
                    'rm -f "' + logF + '"',
                    uFast,
                    '[ -f "' + logF + '" ] && cat "' + logF + '" || true',
                    'rm -f "' + logF + '"'
                ].join('\n');
                var rMock = childProcess.spawnSync(shBin, ['-c', mockScript], { encoding: 'utf8' });
                assert.strictEqual(rMock.status, 0, 'uFast mock failed: ' + rMock.stderr);
                assert.strictEqual(rMock.stdout.indexOf('PIDOF_CALLED'), -1, 'unmounted WRT must NOT invoke pidof/respawn wrt-loader');
                assert.strictEqual(rMock.stdout.indexOf('NSENTER_CALLED'), -1, 'unmounted WRT with skipSha must NOT invoke nsenter/sha256sum');
            }

            // Verify plugin.stop() ordering: stopUnitOnly BEFORE wrtUninstall/ppWhitelistUninstall, zero diagnostics cleanup, zero sha256sum
            var stopCmds = [];
            var saved = { enabled: true, routeHttpToMuse: true, wrtDeviceProfile: false };
            var pl = pluginFactory({
                id: 'audio-bridge',
                dir: __dirname,
                config: { get: function () { return saved; }, set: function (v) { saved = v; } },
                execute: function (cmd) {
                    stopCmds.push(cmd);
                    if (cmd.indexOf('UNIT_STOPPED=') >= 0) return Promise.resolve({ stdout: 'UNIT_STOPPED=inactive CLEAN_STOP=1\n', exit_code: 0 });
                    if (cmd.indexOf('PP_MOUNTED=') >= 0) return Promise.resolve({ stdout: 'PP_PATH=\nPP_MOUNTED=0\nPP_JSON_BEGIN\nPP_JSON_END\n', exit_code: 0 });
                    if (cmd.indexOf('MOUNTED=') >= 0) return Promise.resolve({ stdout: 'MOUNTED=0\n', exit_code: 0 });
                    return Promise.resolve({ stdout: 'OK\n', exit_code: 0 });
                }
            });
            return pl.start().then(function () {
                stopCmds = [];
                return pl.stop();
            }).then(function () {
                var idxStopUnit = -1, idxRmWork = -1, idxWrt = -1, idxDiagClean = -1;
                for (var i = 0; i < stopCmds.length; i++) {
                    if (idxStopUnit < 0 && stopCmds[i].indexOf('UNIT_STOPPED=') >= 0) idxStopUnit = i;
                    if (idxRmWork < 0 && stopCmds[i].indexOf('rm -rf /tmp/vetro-audio-bridge') >= 0) idxRmWork = i;
                    if (idxWrt < 0 && stopCmds[i].indexOf(wrtProfile.STOCK_RUNTIME_PATH) >= 0) idxWrt = i;
                    if (stopCmds[i].indexOf('tizen-audio-bins.tar.gz') >= 0) idxDiagClean = i;
                }
                assert.strictEqual(idxStopUnit, 0, 'stop() must call stopUnitOnly FIRST (idx=0), got ' + idxStopUnit);
                assert(idxRmWork > idxStopUnit, 'stop() must rm -rf WORK_DIR after stopUnitOnly');
                assert.strictEqual(idxDiagClean, -1, 'stop() must NOT run redundant diagnostics.buildCleanupCommand() before rm -rf WORK_DIR');
                assert(idxWrt > idxStopUnit, 'wrtUninstall must run after stopUnitOnly');
                assert.strictEqual(stopCmds[idxWrt].indexOf('sha256sum'), -1, 'stop() wrtUninstall must skip sha256sum');
                // Also verify stop() with active pp-whitelist passes skipStatus: true (zero cat/PP_JSON_BEGIN) and preserves available/isStock
                var ppStopCmds = [];
                var stockPp = JSON.stringify({ version: 'local5.5.01', pp_allow_all_HTTP_apps: true, pp_allow_all_HLS_apps: true });
                var plPp = pluginFactory({
                    id: 'audio-bridge',
                    dir: __dirname,
                    config: { get: function () { return { enabled: true, routeHttpToMuse: true, wrtDeviceProfile: false }; }, set: function () {} },
                    execute: function (cmd) {
                        ppStopCmds.push(cmd);
                        if (cmd.indexOf('UNIT_STOPPED=') >= 0) return Promise.resolve({ stdout: 'UNIT_STOPPED=inactive CLEAN_STOP=1\n', exit_code: 0 });
                        if (cmd.indexOf('mount --bind') >= 0) return Promise.resolve({ stdout: 'PP_PATH=' + ppWhitelist.STOCK_WHITELIST_PATH + '\nPP_MOUNTED_OK=1\n', exit_code: 0 });
                        if (cmd.indexOf('rm -f ' + ppWhitelist.STAGE_WHITELIST_PATH) >= 0 && cmd.indexOf('PP_MOUNTED=') >= 0) {
                            return Promise.resolve({ stdout: 'PP_PATH=' + ppWhitelist.STOCK_WHITELIST_PATH + '\nPP_MOUNTED=0\n', exit_code: 0 });
                        }
                        if (cmd.indexOf('PP_MOUNTED=') >= 0) {
                            return Promise.resolve({ stdout: 'PP_PATH=' + ppWhitelist.STOCK_WHITELIST_PATH + '\nPP_MOUNTED=1\nPP_JSON_BEGIN\n{"pp_allow_all_HTTP_apps":false}\nPP_JSON_END\n', exit_code: 0 });
                        }
                        if (cmd.indexOf('PP_JSON_BEGIN') >= 0) {
                            return Promise.resolve({ stdout: 'PP_PATH=' + ppWhitelist.STOCK_WHITELIST_PATH + '\nPP_JSON_BEGIN\n' + stockPp + '\nPP_JSON_END\n', exit_code: 0 });
                        }
                        if (cmd.indexOf('MOUNTED=') >= 0) return Promise.resolve({ stdout: 'MOUNTED=0\n', exit_code: 0 });
                        return Promise.resolve({ stdout: 'OK\n', exit_code: 0 });
                    }
                });
                return plPp.start().then(function () {
                    ppStopCmds = [];
                    return plPp.stop();
                }).then(function () {
                    var ppU = ppStopCmds.filter(function (c) { return c.indexOf('rm -f ' + ppWhitelist.STAGE_WHITELIST_PATH) >= 0; });
                    assert.strictEqual(ppU.length, 1, 'stop() with mounted pp-whitelist must run ppWhitelistUninstall once');
                    assert.strictEqual(ppU[0].indexOf('PP_JSON_BEGIN'), -1, 'stop() ppWhitelistUninstall must pass skipStatus:true (no PP_JSON_BEGIN/cat)');
                    assert.strictEqual(ppU[0].indexOf('cat '), -1, 'stop() ppWhitelistUninstall must not call cat');
                    var stAfter = plPp.status();
                    assert.strictEqual(stAfter.httpRouting.mounted, false);
                    assert.strictEqual(stAfter.httpRouting.available, true, 'stop() skipStatus must preserve httpRouting.available=true');
                    assert.strictEqual(stAfter.httpRouting.isStock, true, 'stop() skipStatus must mark httpRouting.isStock=true when unmounted');
                });
            });
        });
    });

    chain = chain.then(function () {
        return test('Wave 1 [N2]: refreshLiveStatus caches Engine Off (inactive) across TTL, coalesces concurrent GET /status, skips WRT sha256sum when unmounted, & invalidates on mutations', function () {
            var execCalls = [];
            var saved = { enabled: false, routeHttpToMuse: true, wrtDeviceProfile: false };
            var unitSt = 'inactive';
            var pl = pluginFactory({
                id: 'audio-bridge',
                dir: __dirname,
                config: { get: function () { return saved; }, set: function (v) { saved = v; } },
                execute: function (cmd) {
                    execCalls.push(cmd);
                    return new Promise(function (resolve) {
                        setTimeout(function () {
                            if (cmd.indexOf('UNIT_STOPPED=') >= 0) {
                                unitSt = 'inactive';
                                resolve({ stdout: 'UNIT_STOPPED=inactive CLEAN_STOP=1\n', exit_code: 0 });
                            } else if (cmd.indexOf('systemd-run') >= 0) {
                                unitSt = 'active';
                                resolve({ stdout: 'OK\n', exit_code: 0 });
                            } else if (cmd.indexOf('UNIT=') >= 0) {
                                resolve({ stdout: 'UNIT=' + unitSt + '\nNATIVE=inactive\n', exit_code: 0 });
                            } else if (cmd.indexOf('PP_MOUNTED=') >= 0) {
                                resolve({ stdout: 'PP_PATH=\nPP_MOUNTED=0\nPP_JSON_BEGIN\nPP_JSON_END\n', exit_code: 0 });
                            } else if (cmd.indexOf('MOUNTED=') >= 0) {
                                var hasShaCmd = cmd.indexOf('if [ "${MOUNTED:-0}" -gt 0 ]') < 0;
                                resolve({ stdout: 'MOUNTED=0\nSHA=' + (hasShaCmd ? wrtProfile.STOCK_RUNTIME_SHA256 : '') + '\n', exit_code: 0 });
                            } else {
                                resolve({ stdout: '{"ok":true}\n', exit_code: 0 });
                            }
                        }, 10);
                    });
                }
            });

            function callRoute(method, sub, bodyObj) {
                return new Promise(function (resolve) {
                    var req = new EventEmitter();
                    req.method = method;
                    var res = {
                        statusCode: 0, body: '', writableEnded: false,
                        writeHead: function (c) { res.statusCode = c; },
                        end: function (b) { res.body = String(b || ''); res.writableEnded = true; resolve(res); }
                    };
                    pl.route(req, res, sub);
                    if (bodyObj !== undefined) req.emit('data', Buffer.from(JSON.stringify(bodyObj), 'utf8'));
                    req.emit('end');
                });
            }

            return pl.start().then(function () {
                // 1. Engine Off (unitState=inactive): 5 sequential GET /status must trigger ZERO root FIFO calls!
                execCalls = [];
                return callRoute('GET', 'status')
                    .then(function () { return callRoute('GET', 'status'); })
                    .then(function () { return callRoute('GET', 'status'); })
                    .then(function () { return callRoute('GET', 'status'); })
                    .then(function () { return callRoute('GET', 'status'); });
            }).then(function (r5) {
                var body5 = JSON.parse(r5.body);
                assert.strictEqual(body5.unitState, 'inactive');
                assert.strictEqual(execCalls.length, 0, 'Engine Off GET /status within TTL must execute 0 root FIFO commands, got ' + execCalls.length);

                // 2. Mutation (POST /restore) invalidates cache -> concurrent 4x GET /status must coalesce into a single 3-command refresh!
                return callRoute('POST', 'restore');
            }).then(function () {
                execCalls = [];
                return Promise.all([
                    callRoute('GET', 'status'),
                    callRoute('GET', 'status'),
                    callRoute('GET', 'status'),
                    callRoute('GET', 'status')
                ]);
            }).then(function (allRes) {
                assert.strictEqual(allRes.length, 4);
                var readStatusCalls = execCalls.filter(function (c) { return c.indexOf('UNIT=') >= 0; });
                assert.strictEqual(readStatusCalls.length, 1, '4 concurrent GET /status must coalesce into 1 readStatus() FIFO, got ' + readStatusCalls.length);
                assert.strictEqual(execCalls.length, 3, 'Coalesced refresh must issue 3 FIFO calls total (not 12), got ' + execCalls.length);
                // Verify WRT status skipped unconditional sha256sum once stock SHA was already known
                var wrtCmd = execCalls.filter(function (c) { return c.indexOf(wrtProfile.STOCK_RUNTIME_PATH) >= 0; })[0];
                assert(wrtCmd && wrtCmd.indexOf('if [ "${MOUNTED:-0}" -gt 0 ]') >= 0, 'WRT periodic status must guard sha256sum on MOUNTED > 0 when unmounted');
                var parsed = JSON.parse(allRes[0].body);
                assert.strictEqual(parsed.wrt.isStock, true, 'cached stock SHA must be preserved when unmounted sha256sum is skipped');
                return pl.stop();
            }).then(function () {
                // 3. Stale in-flight refresh race: slow GET /status started BEFORE POST /restore MUST NOT overwrite post-restore inactive/restored-stock state or fire extra FIFO!
                var releaseSlowRead = null;
                var extraFifoAfterRestore = 0;
                var restoredDone = false;
                var raceSaved = { enabled: true, routeHttpToMuse: true, wrtDeviceProfile: false };
                var racePl = pluginFactory({
                    id: 'audio-bridge',
                    dir: __dirname,
                    config: { get: function () { return raceSaved; }, set: function (v) { raceSaved = v; } },
                    execute: function (cmd) {
                        if (cmd.indexOf('UNIT=') >= 0) {
                            return new Promise(function (resolve) {
                                releaseSlowRead = function () {
                                    resolve({ stdout: 'UNIT=active\nNATIVE=inactive\n{"state":"patched","musePid":999}\n', exit_code: 0 });
                                };
                            });
                        }
                        if (restoredDone) extraFifoAfterRestore++;
                        if (cmd.indexOf('UNIT_STOPPED=') >= 0) return Promise.resolve({ stdout: 'UNIT_STOPPED=inactive CLEAN_STOP=1\n', exit_code: 0 });
                        if (cmd.indexOf('PP_MOUNTED=') >= 0) return Promise.resolve({ stdout: 'PP_PATH=\nPP_MOUNTED=0\nPP_JSON_BEGIN\nPP_JSON_END\n', exit_code: 0 });
                        if (cmd.indexOf('MOUNTED=') >= 0) return Promise.resolve({ stdout: 'MOUNTED=0\nSHA=' + wrtProfile.STOCK_RUNTIME_SHA256 + '\n', exit_code: 0 });
                        return Promise.resolve({ stdout: '{"ok":true}\n', exit_code: 0 });
                    }
                });
                function callRace(method, sub) {
                    return new Promise(function (resolve) {
                        var req = new EventEmitter();
                        req.method = method;
                        var res = {
                            statusCode: 0, body: '', writableEnded: false,
                            writeHead: function (c) { res.statusCode = c; },
                            end: function (b) { res.body = String(b || ''); res.writableEnded = true; resolve(res); }
                        };
                        racePl.route(req, res, sub);
                        req.emit('end');
                    });
                }
                var slowStatusPromise = callRace('GET', 'status');
                return new Promise(function (r) { setTimeout(r, 15); }).then(function () {
                    assert(typeof releaseSlowRead === 'function', 'expected slow GET /status readStatus to be in flight');
                    return callRace('POST', 'restore');
                }).then(function () {
                    restoredDone = true;
                    releaseSlowRead();
                    return slowStatusPromise;
                }).then(function (slowRes) {
                    var payload = JSON.parse(slowRes.body);
                    assert.strictEqual(payload.unitState, 'inactive', 'stale in-flight GET /status must NOT overwrite post-restore unitState=inactive, got ' + payload.unitState);
                    assert.strictEqual(racePl.status().state, 'restored-stock', 'stale in-flight GET /status must NOT overwrite restored-stock state, got ' + racePl.status().state);
                    assert.strictEqual(extraFifoAfterRestore, 0, 'stale invalidated refresh must short-circuit remaining FIFO calls, got ' + extraFifoAfterRestore);
                });
            });
        });
    });

    chain = chain.then(function () {
        return test('SIGABRT disable fix & systemd reset-failed recovery ([SG1]/[SG2]/[SG3]): WatchShutdownScope, atomic show state machine, shared join deadline & <2010B budget', function () {
            // 1. Verify Program.cs eliminates ALC.Default.Unloading ObjectDisposedException (SIGABRT) & uses shared [SG2] 1500ms join deadline
            var progSrc = fs.readFileSync(path.join(__dirname, 'helper', 'Program.cs'), 'utf8');
            assert(progSrc.indexOf('internal sealed class WatchShutdownScope') >= 0, 'Program.cs must encapsulate signal/exit lifecycle in WatchShutdownScope');
            assert(progSrc.indexOf('AssemblyLoadContext.Default.Unloading -= _unloadingHandler') >= 0, 'WatchShutdownScope must unsubscribe AssemblyLoadContext.Default.Unloading');
            assert(progSrc.indexOf('catch (ObjectDisposedException)') >= 0, 'WatchShutdownScope must guard teardownDone.Wait against ObjectDisposedException');
            assert(progSrc.indexOf('if (alsaJoined)') >= 0 && progSrc.indexOf('if (mmpcmJoined)') >= 0, 'RunWatch teardown must only dispose native monitors when background threads joined');
            assert(progSrc.indexOf('joinDeadlineUtc') >= 0, '[SG2] RunWatch.finally must share a single 1500 ms join deadline across alsaThread/mmpcmThread/probeTask');
            assert(progSrc.indexOf('AssemblyLoadContext.Default.Unloading += _ =>') === -1, 'Program.cs must NOT leave anonymous un-unsubscribable ALC.Unloading lambdas');

            // 2. Verify [SG1] buildStopUnitCommand() & buildStopCleanupCommand() syntax, length, backslash-freedom, and real POSIX sh execution against mock systemctl
            var stopCmd = helperLib.buildStopUnitCommand();
            var cleanupCmd = helperLib.buildStopCleanupCommand();
            assert(Buffer.byteLength(stopCmd, 'utf8') < 1200, 'stopUnitOnly command unexpectedly long: ' + stopCmd.length);
            assert.strictEqual(stopCmd.indexOf('\\'), -1, 'stopUnitOnly command must contain ZERO backslashes');
            assert.strictEqual(cleanupCmd.indexOf('\\'), -1, 'stopCleanup command must contain ZERO backslashes');
            assert(stopCmd.indexOf('systemctl reset-failed') >= 0, 'stopUnitOnly must invoke systemctl reset-failed');
            assert(stopCmd.indexOf('systemctl show -p ActiveState -p LoadState') >= 0, '[SG1] stopUnitOnly must use atomic systemctl show -p ActiveState -p LoadState');
            assert(stopCmd.indexOf('-ge 3') >= 0, '[SG1] sticky GC cap must be <= 3 ticks');
            assert(stopCmd.indexOf('-lt 30') >= 0, 'stopUnitOnly loop must stay bounded at <= 30 ticks');

            var shBin = fs.existsSync('/bin/sh') ? '/bin/sh' : 'C:\\Program Files\\Git\\bin\\sh.exe';
            if (fs.existsSync(shBin)) {
                var rSyn = childProcess.spawnSync(shBin, ['-n', '-c', stopCmd], { encoding: 'utf8' });
                assert.strictEqual(rSyn.status, 0, 'stopUnitOnly failed POSIX sh -n check: ' + rSyn.stderr);
                var rCleanSyn = childProcess.spawnSync(shBin, ['-n', '-c', cleanupCmd], { encoding: 'utf8' });
                assert.strictEqual(rCleanSyn.status, 0, 'stopCleanup failed POSIX sh -n check: ' + rCleanSyn.stderr);

                var shDir = fs.mkdtempSync(path.join(os.tmpdir(), 'ab-stopunit-'));
                try {
                    var shDirPosix = shDir.replace(/\\/g, '/');
                    function runStopMock(name, opts) {
                        var stateFile = shDirPosix + '/' + name + '.state';
                        var loadFile = shDirPosix + '/' + name + '.load';
                        var stepFile = shDirPosix + '/' + name + '.step';
                        var logFile = shDirPosix + '/' + name + '.log';
                        var okFile = shDirPosix + '/' + name + '.ok';
                        fs.writeFileSync(path.join(shDir, name + '.state'), opts.initialState + '\n', 'utf8');
                        fs.writeFileSync(path.join(shDir, name + '.load'), opts.initialLoad + '\n', 'utf8');
                        fs.writeFileSync(path.join(shDir, name + '.step'), '0\n', 'utf8');
                        if (opts.hasOkSentinel) fs.writeFileSync(path.join(shDir, name + '.ok'), 'ok\n', 'utf8');

                        var testCmd = stopCmd.split('/tmp/vab.ok').join(okFile);
                        var script = [
                            'STATE_F="' + stateFile + '"',
                            'LOAD_F="' + loadFile + '"',
                            'STEP_F="' + stepFile + '"',
                            'LOG_F="' + logFile + '"',
                            'sleep(){ :; }',
                            'systemctl(){',
                            '  echo "SC:$*" >> "$LOG_F"',
                            '  case "$1" in',
                            '    reset-failed)',
                            '      cur=$(cat "$STATE_F")',
                            '      if [ "$cur" = "failed" ]; then',
                            '        echo inactive > "$STATE_F"',
                            '        echo "' + (opts.loadAfterReset || 'LoadState=not-found') + '" > "$LOAD_F"',
                            '        return 0',
                            '      elif [ "$cur" = "inactive" ] && [ "$(cat "$LOAD_F")" = "LoadState=loaded" ]; then',
                            '        s=$(cat "$STEP_F"); s=$((s+1)); echo "$s" > "$STEP_F"',
                            '        if [ "$s" -ge ' + (opts.gcTicks || 1) + ' ]; then echo "LoadState=not-found" > "$LOAD_F"; fi',
                            '        return 0',
                            '      fi',
                            '      return 1 ;;',
                            '    stop)',
                            '      cur=$(cat "$STATE_F")',
                            '      if [ "$cur" = "active" ]; then',
                            '        echo "' + (opts.stateAfterStop || 'inactive') + '" > "$STATE_F"',
                            '        echo "' + (opts.loadAfterStop || 'LoadState=not-found') + '" > "$LOAD_F"',
                            '      fi',
                            '      return 0 ;;',
                            '    show)',
                            '      cur=$(cat "$STATE_F")',
                            '      if [ "$cur" = "deactivating" ] && [ -n "' + (opts.deactivatingTo || '') + '" ]; then',
                            '        s=$(cat "$STEP_F"); s=$((s+1)); echo "$s" > "$STEP_F"',
                            '        if [ "$s" -ge ' + (opts.deactivatingTicks || 2) + ' ]; then',
                            '          cur="' + (opts.deactivatingTo || '') + '"',
                            '          echo "$cur" > "$STATE_F"',
                            '        fi',
                            '      fi',
                            '      echo "ActiveState=$cur"',
                            '      cat "$LOAD_F"',
                            '      return 0 ;;',
                            '  esac',
                            '}',
                            testCmd
                        ].join('\n');
                        var r = childProcess.spawnSync(shBin, ['-c', script], { encoding: 'utf8' });
                        assert.strictEqual(r.status, 0, 'mock stopUnitOnly (' + name + ') failed: ' + r.stderr);
                        return {
                            stdout: String(r.stdout || ''),
                            log: fs.existsSync(path.join(shDir, name + '.log')) ? fs.readFileSync(path.join(shDir, name + '.log'), 'utf8') : '',
                            okExists: fs.existsSync(path.join(shDir, name + '.ok'))
                        };
                    }

                    // 0 [SG1]: Already-stopped unit (inactive + not-found) MUST exit in 1 single systemctl fork!
                    var rAlready = runStopMock('already', { initialState: 'inactive', initialLoad: 'LoadState=not-found', hasOkSentinel: true });
                    assert(rAlready.stdout.indexOf('UNIT_STOPPED=inactive LOAD_STATE=not-found CLEAN_STOP=1') >= 0, 'already-stopped unit must report inactive+not-found+CLEAN_STOP=1: ' + rAlready.stdout);
                    var alreadyCalls = rAlready.log.split('\n').filter(Boolean);
                    assert.strictEqual(alreadyCalls.length, 1, '[SG1] already-stopped unit must invoke exactly 1 systemctl call, got ' + alreadyCalls.length + ': ' + rAlready.log);
                    assert.strictEqual(rAlready.okExists, false, 'already-stopped unit must consume /tmp/vab.ok');

                    // A: Already-failed transient unit is reset-failed and cleared to inactive + not-found
                    var rFailed = runStopMock('failed', { initialState: 'failed', initialLoad: 'LoadState=loaded', hasOkSentinel: false });
                    assert(rFailed.stdout.indexOf('UNIT_STOPPED=inactive LOAD_STATE=not-found CLEAN_STOP=0') >= 0, 'failed unit must clear to inactive+not-found: ' + rFailed.stdout);
                    assert(rFailed.log.indexOf('SC:reset-failed vetro-audio-bridge.service') >= 0, 'must invoke reset-failed');

                    // B: Deactivating -> failed (signal crash during stop) -> loop calls reset-failed -> inactive + not-found
                    var rDeactFail = runStopMock('deact_fail', {
                        initialState: 'deactivating',
                        initialLoad: 'LoadState=loaded',
                        deactivatingTicks: 2,
                        deactivatingTo: 'failed',
                        hasOkSentinel: true
                    });
                    assert(rDeactFail.stdout.indexOf('UNIT_STOPPED=inactive LOAD_STATE=not-found CLEAN_STOP=1') >= 0, 'deactivating->failed must reset-failed to inactive+not-found: ' + rDeactFail.stdout);
                    assert.strictEqual(rDeactFail.okExists, false, 'terminal stopped state must consume /tmp/vab.ok');

                    // C: Inactive with LoadState=loaded GC lag -> waits and resets until LoadState=not-found
                    var rGcLag = runStopMock('gclag', {
                        initialState: 'inactive',
                        initialLoad: 'LoadState=loaded',
                        gcTicks: 2,
                        hasOkSentinel: false
                    });
                    assert(rGcLag.stdout.indexOf('UNIT_STOPPED=inactive LOAD_STATE=not-found CLEAN_STOP=0') >= 0, 'GC lag must clear cleanly: ' + rGcLag.stdout);
                    var showCalls = rGcLag.log.split('\n').filter(function (l) { return l.indexOf('SC:show -p ActiveState -p LoadState') >= 0; }).length;
                    assert(showCalls >= 2, 'must re-poll ActiveState+LoadState while loaded, got ' + showCalls);

                    // D: Stuck deactivating -> reports UNIT_STOPPED=deactivating LOAD_STATE=loaded CLEAN_STOP=0 and preserves /tmp/vab.ok for ExecStopPost
                    var rStuck = runStopMock('stuck', {
                        initialState: 'deactivating',
                        initialLoad: 'LoadState=loaded',
                        deactivatingTo: '',
                        hasOkSentinel: true
                    });
                    assert(rStuck.stdout.indexOf('UNIT_STOPPED=deactivating LOAD_STATE=loaded CLEAN_STOP=0') >= 0, 'stuck deactivating must report deactivating+loaded: ' + rStuck.stdout);
                    assert.strictEqual(rStuck.okExists, true, 'must NOT delete /tmp/vab.ok while unit is still deactivating');

                    // E [SG1]: Inactive with persistent LoadState=loaded -> caps at gc<=3 ticks (<=0.6s) and reports LOAD_STATE=loaded
                    var rPinned = runStopMock('pinned', {
                        initialState: 'inactive',
                        initialLoad: 'LoadState=loaded',
                        gcTicks: 99,
                        hasOkSentinel: false
                    });
                    assert(rPinned.stdout.indexOf('UNIT_STOPPED=inactive LOAD_STATE=loaded CLEAN_STOP=0') >= 0, 'pinned unit must report LOAD_STATE=loaded: ' + rPinned.stdout);
                    var pinnedResetCalls = rPinned.log.split('\n').filter(function (l) { return l.indexOf('SC:reset-failed') >= 0; }).length;
                    assert(pinnedResetCalls <= 5, '[SG1] pinned GC must cap at gc<=3 (<=5 total reset-failed calls), got ' + pinnedResetCalls);

                    // F: buildStopCleanupCommand() preserves WORK_DIR when unit is active/activating/deactivating, deletes when inactive/failed
                    ['active', 'activating', 'deactivating', 'inactive', 'failed'].forEach(function (stName) {
                        var wDir = path.join(shDir, 'work-' + stName);
                        var okP = path.join(shDir, 'ok-' + stName);
                        var vP = path.join(shDir, 'verify-' + stName + '.json');
                        fs.mkdirSync(wDir, { recursive: true });
                        fs.writeFileSync(path.join(wDir, 'audio-bridge.dll'), 'bin', 'utf8');
                        fs.writeFileSync(okP, 'ok\n', 'utf8');
                        fs.writeFileSync(vP, '{"ok":true}\n', 'utf8');
                        var cCmd = cleanupCmd
                            .split(helperLib.LAST_VERIFY_PATH).join(vP.replace(/\\/g, '/'))
                            .split(helperLib.WORK_DIR).join(wDir.replace(/\\/g, '/'))
                            .split('/tmp/vab.ok').join(okP.replace(/\\/g, '/'));
                        var cScript = 'systemctl(){ echo "' + stName + '"; return 0; }\n' + cCmd;
                        var rc = childProcess.spawnSync(shBin, ['-c', cScript], { encoding: 'utf8' });
                        assert.strictEqual(rc.status, 0, 'cleanupCmd mock (' + stName + ') failed: ' + rc.stderr);
                        assert(String(rc.stdout || '').indexOf('{"ok":true}') >= 0, 'cleanupCmd must still print verify receipt for ' + stName);
                        var shouldPreserve = stName === 'active' || stName === 'activating' || stName === 'deactivating';
                        assert.strictEqual(fs.existsSync(wDir), shouldPreserve, 'WORK_DIR preservation mismatch for unitState=' + stName);
                        assert.strictEqual(fs.existsSync(okP), shouldPreserve, 'vab.ok preservation mismatch for unitState=' + stName);
                    });
                } finally {
                    try { fs.rmSync(shDir, { recursive: true, force: true }); } catch (e) {}
                }
            }

            // 3. Verify [SG1] startWatcher recovery: (a) second stop pass on deactivating + timeout <= 7500 ms, (b) NO redundant second stopUnitOnly on inactive+loaded, (c) second pass on stopUnitOnly timeout, (d) retry once on 'already exists', (e) no retry on unrelated error, (f) < 2010 B budget
            var stopPassesA = 0;
            var stopTimeoutsA = [];
            var srCallsA = 0;
            var allCmdsA = [];
            var mgrDeact = helperLib.createHelperManager({
                pluginDir: __dirname,
                execute: function (cmd, timeoutMs) {
                    allCmdsA.push(cmd);
                    if (cmd.indexOf('UNIT_STOPPED=') >= 0) {
                        stopPassesA++;
                        stopTimeoutsA.push(timeoutMs);
                        return Promise.resolve({
                            stdout: stopPassesA === 1 ? 'UNIT_STOPPED=deactivating LOAD_STATE=loaded CLEAN_STOP=0\n' : 'UNIT_STOPPED=inactive LOAD_STATE=not-found CLEAN_STOP=0\n',
                            exit_code: 0
                        });
                    }
                    if (cmd.indexOf('systemd-run') >= 0) {
                        srCallsA++;
                        return Promise.resolve({ stdout: 'Running as unit: vetro-audio-bridge.service\n', exit_code: 0 });
                    }
                    return Promise.resolve({ stdout: 'EXTRACTED_BYTES=100000\n', exit_code: 0 });
                },
                log: function () {}
            });

            var stopPassesLoaded = 0;
            var srCallsLoaded = 0;
            var mgrLoaded = helperLib.createHelperManager({
                pluginDir: __dirname,
                execute: function (cmd) {
                    if (cmd.indexOf('UNIT_STOPPED=') >= 0) {
                        stopPassesLoaded++;
                        return Promise.resolve({
                            stdout: 'UNIT_STOPPED=inactive LOAD_STATE=loaded CLEAN_STOP=0\n',
                            exit_code: 0
                        });
                    }
                    if (cmd.indexOf('systemd-run') >= 0) {
                        srCallsLoaded++;
                        return Promise.resolve({ stdout: 'Running as unit: vetro-audio-bridge.service\n', exit_code: 0 });
                    }
                    return Promise.resolve({ stdout: 'EXTRACTED_BYTES=100000\n', exit_code: 0 });
                },
                log: function () {}
            });

            var stopPassesTo = 0;
            var srCallsTo = 0;
            var mgrTimeout = helperLib.createHelperManager({
                pluginDir: __dirname,
                execute: function (cmd) {
                    if (cmd.indexOf('UNIT_STOPPED=') >= 0) {
                        stopPassesTo++;
                        if (stopPassesTo === 1) return Promise.resolve({ timed_out: true, stdout: '', stderr: '' });
                        return Promise.resolve({ stdout: 'UNIT_STOPPED=inactive LOAD_STATE=not-found CLEAN_STOP=0\n', exit_code: 0 });
                    }
                    if (cmd.indexOf('systemd-run') >= 0) {
                        srCallsTo++;
                        return Promise.resolve({ stdout: 'Running as unit: vetro-audio-bridge.service\n', exit_code: 0 });
                    }
                    return Promise.resolve({ stdout: 'EXTRACTED_BYTES=100000\n', exit_code: 0 });
                },
                log: function () {}
            });

            var stopPassesB = 0;
            var srCallsB = 0;
            var retryLogsB = [];
            var mgrRetry = helperLib.createHelperManager({
                pluginDir: __dirname,
                execute: function (cmd) {
                    if (cmd.indexOf('UNIT_STOPPED=') >= 0) {
                        stopPassesB++;
                        return Promise.resolve({ stdout: 'UNIT_STOPPED=inactive LOAD_STATE=not-found CLEAN_STOP=0\n', exit_code: 0 });
                    }
                    if (cmd.indexOf('systemd-run') >= 0) {
                        srCallsB++;
                        if (srCallsB === 1) {
                            return Promise.resolve({
                                stdout: '',
                                stderr: 'Failed to start transient service unit: Unit vetro-audio-bridge.service already exists.\n',
                                exit_code: 1
                            });
                        }
                        return Promise.resolve({ stdout: 'Running as unit: vetro-audio-bridge.service\n', exit_code: 0 });
                    }
                    return Promise.resolve({ stdout: 'EXTRACTED_BYTES=100000\n', exit_code: 0 });
                },
                log: function (m) { retryLogsB.push(m); }
            });

            var srCallsC = 0;
            var mgrOtherErr = helperLib.createHelperManager({
                pluginDir: __dirname,
                execute: function (cmd) {
                    if (cmd.indexOf('UNIT_STOPPED=') >= 0) return Promise.resolve({ stdout: 'UNIT_STOPPED=inactive LOAD_STATE=not-found CLEAN_STOP=0\n', exit_code: 0 });
                    if (cmd.indexOf('systemd-run') >= 0) {
                        srCallsC++;
                        return Promise.resolve({ stdout: '', stderr: 'Permission denied\n', exit_code: 1 });
                    }
                    return Promise.resolve({ stdout: 'EXTRACTED_BYTES=100000\n', exit_code: 0 });
                },
                log: function () {}
            });

            var cfg = configLib.normalize({});
            return mgrDeact.startWatcher(cfg, { parentGraceSec: 90 }).then(function () {
                assert.strictEqual(stopPassesA, 2, 'startWatcher must run a second stop/reset-failed pass when first pass returns deactivating');
                assert(stopTimeoutsA.every(function (t) { return t > 0 && t <= 7500; }), '[SG1] stopUnitOnly timeout must stay <= 7500 ms (inside STOP_BUDGET_MS=9000), got ' + stopTimeoutsA.join(','));
                assert.strictEqual(srCallsA, 1, 'systemd-run should succeed on first call after recovery stop pass');
                var srCmd = allCmdsA.filter(function (c) { return c.indexOf('systemd-run') >= 0; })[0];
                assert(Buffer.byteLength(srCmd, 'utf8') + 12 < 2010, 'startWatcher command must stay below 2010 B with +12 B headroom, got ' + Buffer.byteLength(srCmd, 'utf8'));
                assert.strictEqual(srCmd.indexOf('\\'), -1, 'startWatcher must contain zero backslashes');
                return mgrLoaded.startWatcher(cfg, { parentGraceSec: 45 });
            }).then(function () {
                assert.strictEqual(stopPassesLoaded, 1, '[SG1] startWatcher must NOT run a redundant second stopUnitOnly when unit is already inactive (sticky LoadState=loaded)');
                assert.strictEqual(srCallsLoaded, 1);
                return mgrTimeout.startWatcher(cfg, { parentGraceSec: 45 });
            }).then(function () {
                assert.strictEqual(stopPassesTo, 2, 'startWatcher must recover with second pass when first stopUnitOnly times out');
                assert.strictEqual(srCallsTo, 1);
                return mgrRetry.startWatcher(cfg, { parentGraceSec: 45 });
            }).then(function () {
                assert.strictEqual(stopPassesB, 2, 'startWatcher must run stopUnitOnly (reset-failed) again before retrying already-exists');
                assert.strictEqual(srCallsB, 2, 'startWatcher must retry systemd-run once on already exists');
                assert(retryLogsB.some(function (l) { return l.indexOf('reset-failed & retrying once') >= 0; }), 'must log reset-failed retry');
                return mgrOtherErr.startWatcher(cfg, { parentGraceSec: 45 }).then(function () {
                    assert.fail('unrelated startWatcher error must reject');
                }, function (err) {
                    assert(String(err.message).indexOf('Permission denied') >= 0);
                    assert.strictEqual(srCallsC, 1, 'unrelated error must NOT trigger retry');
                });
            });
        });
    });

    chain = chain.then(function () {
        return test('Night Volume Guard + Night Style (deep/gentle) + --watch sound_manager isolation + UI wiring', function () {
            // 1. Static isolation check: --watch and TvDspGuard must NEVER invoke NightVolumeGuard.RunCli or sound_manager_*_master_volume
            var progSrc = fs.readFileSync(path.join(__dirname, 'helper', 'Program.cs'), 'utf8');
            var tvGuardSrc = fs.readFileSync(path.join(__dirname, 'helper', 'TvDspGuard.cs'), 'utf8');
            var nvgSrc = fs.readFileSync(path.join(__dirname, 'helper', 'NightVolumeGuard.cs'), 'utf8');
            var runWatchIdx = progSrc.indexOf('private static int RunWatch(');
            assert(runWatchIdx > 0, 'RunWatch not found in Program.cs');
            var runWatchBody = progSrc.slice(runWatchIdx);
            assert.strictEqual(runWatchBody.indexOf('NightVolumeGuard'), -1, 'RunWatch must NEVER reference NightVolumeGuard');
            assert.strictEqual(runWatchBody.indexOf('sound_manager_'), -1, 'RunWatch must NEVER reference sound_manager');
            assert.strictEqual(tvGuardSrc.indexOf('sound_manager_'), -1, 'TvDspGuard.cs must NEVER reference sound_manager');
            assert.strictEqual(tvGuardSrc.indexOf('NightVolumeGuard'), -1, 'TvDspGuard.cs must NEVER reference NightVolumeGuard');
            assert(nvgSrc.indexOf('sound_manager_get_master_volume') >= 0 && nvgSrc.indexOf('sound_manager_set_master_volume') >= 0, 'NightVolumeGuard.cs must bind master volume APIs');
            assert(tvGuardSrc.indexOf('NightHysteresisMs = 15000') >= 0, 'TvDspGuard.cs must define extended NightHysteresisMs = 15000');

            // 2. buildNightVolumeGuardCommand POSIX sh check & SpeakerSelection short-circuit
            var cmdFull = helperLib.buildNightVolumeGuardCommand('full');
            var cmdGentle = helperLib.buildNightVolumeGuardCommand('gentle');
            assert.strictEqual(cmdFull.indexOf('\\'), -1, 'night vol guard command must be backslash-free');
            assert(cmdFull.indexOf('--night-vol-guard --profile full') >= 0, 'full profile flag missing');
            assert(cmdGentle.indexOf('--night-vol-guard --profile gentle') >= 0, 'gentle profile flag missing');
            var shBin = fs.existsSync('/bin/sh') ? '/bin/sh' : 'C:\\Program Files\\Git\\bin\\sh.exe';
            if (fs.existsSync(shBin)) {
                var rSyn = childProcess.spawnSync(shBin, ['-n', '-c', cmdFull], { encoding: 'utf8' });
                assert.strictEqual(rSyn.status, 0, 'buildNightVolumeGuardCommand failed POSIX sh -n: ' + rSyn.stderr);
                var rExt = childProcess.spawnSync(shBin, ['-c', 'vconftool(){ echo "file/private/sound/feature/SpeakerSelection, value = 2 (Int32)"; }; ' + cmdFull], { encoding: 'utf8' });
                assert.strictEqual(rExt.status, 0);
                var parsedExt = helperLib.parseJsonLine(rExt.stdout);
                assert(parsedExt && parsedExt.ok === true && parsedExt.adjusted === false && parsedExt.reason === 'external-output', 'external SpeakerSelection must short-circuit without dotnet');
                var rSpk0 = childProcess.spawnSync(shBin, ['-c', 'vconftool(){ echo "file/private/sound/feature/SpeakerSelection, value = 0 (Int32)"; }; ' + cmdFull], { encoding: 'utf8' });
                assert.strictEqual(rSpk0.status, 0);
                var parsedSpk0 = helperLib.parseJsonLine(rSpk0.stdout);
                assert(parsedSpk0 && parsedSpk0.reason !== 'external-output', 'SpeakerSelection=0 must NOT short-circuit as external-output: ' + rSpk0.stdout);
                var rErr = childProcess.spawnSync(shBin, ['-c', 'vconftool(){ echo "Error: cannot read key SpeakerSelection"; }; ' + cmdFull], { encoding: 'utf8' });
                assert.strictEqual(rErr.status, 0);
                var parsedErr = helperLib.parseJsonLine(rErr.stdout);
                assert(parsedErr && parsedErr.reason !== 'external-output', 'malformed vconftool error stdout must NOT falsely short-circuit as external-output: ' + rErr.stdout);
            }

            // 3. End-to-end index.js ordering & trigger matrix (works during pause/idle, executes BEFORE writeHelperConfig / stopUnitOnly, respects toggle & nightStyle)
            var savedCfg = configLib.normalize({ soundMode: 'night', nightStyle: 'deep', nightVolumeGuard: true, dialogBoostDb: 5 });
            var trace = [];
            var failVolGuardNext = false;
            var mockHelperIdle = {
                state: 'active',
                musePid: 555,
                output: 'tv-speakers',
                activePath: 'idle',
                mmpcmActive: false,
                configFingerprint: ''
            };
            var plugin = pluginFactory({
                id: 'audio-bridge',
                dir: __dirname,
                config: {
                    get: function () { return savedCfg; },
                    set: function (v) { savedCfg = v; }
                },
                execute: function (cmd) {
                    if (cmd.indexOf('--night-vol-guard') >= 0) {
                        var prof = cmd.indexOf('--profile gentle') >= 0 ? 'gentle' : 'full';
                        trace.push('vol-guard:' + prof);
                        if (failVolGuardNext) {
                            failVolGuardNext = false;
                            return Promise.reject(new Error('mock-vol-guard-err'));
                        }
                        var toVol = prof === 'gentle' ? 11 : 10;
                        return Promise.resolve({ stdout: JSON.stringify({ ok: true, adjusted: true, from: 15, to: toVol, delta: toVol - 15, profile: prof, reason: 'stepped-down' }) + '\n', exit_code: 0 });
                    }
                    if (cmd.indexOf('config.json.tmp') >= 0) {
                        trace.push('write-cfg');
                        return Promise.resolve({ stdout: '', exit_code: 0 });
                    }
                    if (cmd.indexOf('UNIT_STOPPED=') >= 0) {
                        trace.push('stop-unit');
                        return Promise.resolve({ stdout: 'UNIT_STOPPED=inactive CLEAN_STOP=1\n', exit_code: 0 });
                    }
                    if (cmd.indexOf('--restore-only') >= 0) {
                        trace.push('restore-now');
                        return Promise.resolve({ stdout: '{"ok":true,"message":"restored"}\n', exit_code: 0 });
                    }
                    if (cmd.indexOf('systemctl is-active ' + helperLib.UNIT_NAME + '.service') >= 0 && cmd.indexOf('NATIVE=') >= 0) {
                        return Promise.resolve({ stdout: 'UNIT=active\nNATIVE=inactive\n' + JSON.stringify(mockHelperIdle) + '\n', exit_code: 0 });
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

            function callPost(sub, bodyObj) {
                return new Promise(function (resolve) {
                    var req = new EventEmitter();
                    req.method = 'POST';
                    var res = {
                        statusCode: 0, body: '', writableEnded: false,
                        writeHead: function (c) { res.statusCode = c; },
                        end: function (b) { res.body = String(b || ''); res.writableEnded = true; resolve(res); }
                    };
                    plugin.route(req, res, sub);
                    if (bodyObj !== undefined) req.emit('data', Buffer.from(JSON.stringify(bodyObj), 'utf8'));
                    req.emit('end');
                });
            }

            return plugin.start().then(function () {
                // 3a. Night Deep -> Cinema (idle/paused) MUST run vol-guard:full BEFORE write-cfg
                trace = [];
                return plugin.cardSelect('preset.cinema');
            }).then(function (r) {
                assert.strictEqual(r.ok, true);
                var iVg = trace.indexOf('vol-guard:full');
                var iWc = trace.indexOf('write-cfg');
                assert(iVg >= 0 && iWc > iVg, 'Night Deep -> Cinema must run vol-guard:full BEFORE writeHelperConfig: ' + JSON.stringify(trace));
                var st = plugin.status();
                assert(st.lastNightVolumeGuard && st.lastNightVolumeGuard.adjusted === true && st.lastNightVolumeGuard.from === 15 && st.lastNightVolumeGuard.to === 10, 'status() exposes lastNightVolumeGuard');

                // 3b. Entering Night Deep (Cinema -> Night Deep) must NOT run vol-guard
                trace = [];
                return plugin.cardSelect('preset.night');
            }).then(function (r) {
                assert.strictEqual(r.ok, true);
                assert.strictEqual(savedCfg.dialogBoostDb, 5, 'preset.night raises SW MCH dialogBoostDb to 5');
                assert.strictEqual(trace.some(function (t) { return t.indexOf('vol-guard') === 0; }), false, 'Entering Night Deep must NOT run vol-guard');

                // 3c. Night Deep -> Night Deep (slider change) must NOT run vol-guard
                trace = [];
                return callPost('config', { dialogBoostDb: 7 });
            }).then(function () {
                assert.strictEqual(trace.some(function (t) { return t.indexOf('vol-guard') === 0; }), false, 'Staying in Night Deep must NOT run vol-guard');

                // 3d. Night Deep -> Night Gentle MUST run vol-guard:gentle BEFORE write-cfg & card() shows Gentle badge
                trace = [];
                return callPost('config', { nightStyle: 'gentle' });
            }).then(function () {
                var iVg = trace.indexOf('vol-guard:gentle');
                var iWc = trace.indexOf('write-cfg');
                assert(iVg >= 0 && iWc > iVg, 'Night Deep -> Night Gentle must run vol-guard:gentle BEFORE writeHelperConfig: ' + JSON.stringify(trace));
                var cGentle = plugin.card();
                assert.strictEqual(cGentle.rows[3].id, 'preset.night');
                assert.strictEqual(cGentle.rows[3].value, 'Gentle', 'Control Center Night row must show Gentle when nightStyle=gentle');

                // 3e. Exiting Night Gentle (AV=0) -> Cinema must NOT run vol-guard
                trace = [];
                return plugin.cardSelect('preset.cinema');
            }).then(function () {
                assert.strictEqual(trace.some(function (t) { return t.indexOf('vol-guard') === 0; }), false, 'Exiting Night Gentle (AV=0) must NOT run vol-guard');

                // 3e2. Night Spatial (SM=5 + AI=1 + AV=1) shows Spatial badge and exits via vol-guard:gentle (already SM=5)
                assert.strictEqual(configLib.normalize({ soundMode: 'night', nightStyle: 'spatial' }).nightStyle, 'spatial', 'config.js accepts nightStyle=spatial');
                return callPost('config', { soundMode: 'night', nightStyle: 'spatial', nightVolumeGuard: true });
            }).then(function () {
                var cSpatial = plugin.card();
                assert.strictEqual(cSpatial.rows[3].value, 'Spatial', 'Control Center Night row must show Spatial when nightStyle=spatial');
                trace = [];
                return plugin.cardSelect('preset.cinema');
            }).then(function () {
                var iVg = trace.indexOf('vol-guard:gentle');
                var iWc = trace.indexOf('write-cfg');
                assert(iVg >= 0 && iWc > iVg, 'Night Spatial -> Cinema must run vol-guard:gentle BEFORE writeHelperConfig: ' + JSON.stringify(trace));

                // 3f. Night Deep with nightVolumeGuard=false -> Cinema must NOT run vol-guard
                return callPost('config', { soundMode: 'night', nightStyle: 'deep', nightVolumeGuard: false });
            }).then(function () {
                trace = [];
                return plugin.cardSelect('preset.cinema');
            }).then(function () {
                assert.strictEqual(trace.some(function (t) { return t.indexOf('vol-guard') === 0; }), false, 'nightVolumeGuard=false must skip vol-guard');

                // 3g. Night Deep -> tvDspGuardMode='off' MUST run vol-guard:full BEFORE write-cfg
                return callPost('config', { soundMode: 'night', nightStyle: 'deep', nightVolumeGuard: true, tvDspGuardMode: 'full' });
            }).then(function () {
                trace = [];
                return callPost('config', { tvDspGuardMode: 'off' });
            }).then(function () {
                var iVg = trace.indexOf('vol-guard:full');
                var iWc = trace.indexOf('write-cfg');
                assert(iVg >= 0 && iWc > iVg, 'Night Deep -> tvDspGuardMode=off must run vol-guard:full BEFORE writeHelperConfig: ' + JSON.stringify(trace));

                // 3h. Night Deep -> enabled=false MUST run vol-guard:full BEFORE stop-unit
                return callPost('config', { soundMode: 'night', nightStyle: 'deep', nightVolumeGuard: true, tvDspGuardMode: 'full' });
            }).then(function () {
                trace = [];
                return callPost('config', { enabled: false });
            }).then(function () {
                var iVg = trace.indexOf('vol-guard:full');
                var iSu = trace.indexOf('stop-unit');
                assert(iVg >= 0 && iSu > iVg, 'Night Deep -> enabled=false must run vol-guard:full BEFORE stopUnitOnly: ' + JSON.stringify(trace));

                // 3i. POST /restore from Night Deep MUST run vol-guard:full BEFORE stop-unit
                return callPost('config', { enabled: true, soundMode: 'night', nightStyle: 'deep', nightVolumeGuard: true });
            }).then(function () {
                trace = [];
                return callPost('restore');
            }).then(function () {
                var iVg = trace.indexOf('vol-guard:full');
                var iSu = trace.indexOf('stop-unit');
                assert(iVg >= 0 && iSu > iVg, 'POST /restore from Night Deep must run vol-guard:full BEFORE stopUnitOnly: ' + JSON.stringify(trace));

                // 3j. Vol-guard error must NEVER block mode switch
                return callPost('config', { enabled: true, soundMode: 'night', nightStyle: 'deep', nightVolumeGuard: true });
            }).then(function () {
                trace = [];
                failVolGuardNext = true;
                return plugin.cardSelect('preset.cinema');
            }).then(function (r) {
                assert.strictEqual(r.ok, true, 'vol-guard error must not fail mode switch');
                assert.strictEqual(savedCfg.soundMode, 'cinema');
                return plugin.stop();
            }).then(function () {
                // 4. UI mock DOM check for cfgNightStyle & cfgNightVolGuard
                var htmlN = ui.renderPage('1.5.7-beta');
                assert(htmlN.indexOf('id="cfgNightStyle"') >= 0, 'UI must contain cfgNightStyle select');
                assert(htmlN.indexOf('value="spatial"') >= 0, 'UI must contain Night Spatial option');
                assert(htmlN.indexOf('id="cfgNightVolGuard"') >= 0, 'UI must contain cfgNightVolGuard checkbox');
                var scriptMatchN = htmlN.match(/<script>([\s\S]*?)<\/script>/);
                var elsN = {};
                var listenersN = {};
                function mkElN(id) {
                    if (!elsN[id]) {
                        elsN[id] = {
                            id: id, value: '', textContent: '', title: '', checked: false, disabled: false,
                            className: '', style: { display: '' },
                            addEventListener: function (ev, fn) { listenersN[id + ':' + ev] = fn; }
                        };
                    }
                    return elsN[id];
                }
                var postedN = [];
                var statusObjN = {
                    version: '1.5.7-beta',
                    running: true,
                    unitState: 'active',
                    config: configLib.normalize({ soundMode: 'night', nightStyle: 'gentle', nightVolumeGuard: true, dialogBoostDb: 5 }),
                    helper: { state: 'active', output: 'tv-speakers', activePath: 'idle' },
                    logs: []
                };
                var sandboxN = {
                    document: { getElementById: mkElN, execCommand: function () { return true; } },
                    window: { location: { href: 'http://tv.local:8099/plugins/audio-bridge/s/test/api/ui' } },
                    fetch: function (url, opts) {
                        if (url === 'config' && opts && opts.body) postedN.push(JSON.parse(opts.body));
                        return Promise.resolve({
                            ok: true, status: 200,
                            text: function () { return Promise.resolve(JSON.stringify(statusObjN)); }
                        });
                    },
                    setInterval: null, clearInterval: null, Promise: Promise
                };
                vm.runInNewContext(scriptMatchN[1], sandboxN);
                return new Promise(function (resolve) { setTimeout(resolve, 20); }).then(function () {
                    assert.strictEqual(elsN.cfgNightStyle.value, 'gentle');
                    assert.strictEqual(elsN.cfgNightStyle.disabled, false, 'Night Style must be enabled when soundMode === night');
                    assert.strictEqual(elsN.cfgNightVolGuard.checked, true);
                    assert(elsN.modeHint.textContent.indexOf('Night Gentle') >= 0, 'modeHint must reflect Night Gentle');
                    listenersN['btnSave:click']();
                    return new Promise(function (resolve) { setTimeout(resolve, 20); });
                }).then(function () {
                    assert(postedN.length >= 1, 'btnSave must POST config');
                    assert.strictEqual(postedN[0].nightStyle, 'gentle');
                    assert.strictEqual(postedN[0].nightVolumeGuard, true);

                    // 5. [NV2] External-output fast-skip via fresh disk status.json (<3s) + fail-closed when stale (>5s)
                    var nvTmpDir = fs.mkdtempSync(path.join(os.tmpdir(), 'ab-nv2-'));
                    var nvStatusFile = path.join(nvTmpDir, 'status.json');
                    var nv2Cfg = configLib.normalize({ soundMode: 'night', nightStyle: 'deep', nightVolumeGuard: true });
                    var nv2VolGuardCalls = 0;
                    var nv2Pl = pluginFactory({
                        id: 'audio-bridge',
                        dir: __dirname,
                        statusPath: nvStatusFile,
                        config: {
                            get: function () { return nv2Cfg; },
                            set: function (v) { nv2Cfg = v; }
                        },
                        execute: function (cmd) {
                            if (cmd.indexOf('--night-vol-guard') >= 0) {
                                nv2VolGuardCalls++;
                                return Promise.resolve({ stdout: JSON.stringify({ ok: true, adjusted: false, reason: 'external-output', profile: 'full' }) + '\n', exit_code: 0 });
                            }
                            if (cmd.indexOf('PP_MOUNTED=') >= 0) return Promise.resolve({ stdout: 'PP_MOUNTED=0\n', exit_code: 0 });
                            if (cmd.indexOf('MOUNTED=') >= 0) return Promise.resolve({ stdout: 'MOUNTED=0\nSHA=' + wrtProfile.STOCK_RUNTIME_SHA256 + '\n', exit_code: 0 });
                            return Promise.resolve({ stdout: 'UNIT=active\nNATIVE=inactive\n{"state":"active"}\n', exit_code: 0 });
                        }
                    });
                    fs.writeFileSync(nvStatusFile, JSON.stringify({
                        state: 'active',
                        speakerSelection: 2,
                        output: 'earc',
                        updatedAtUtc: new Date().toISOString()
                    }), 'utf8');
                    return nv2Pl.start().then(function () {
                        return nv2Pl.cardSelect('preset.cinema');
                    }).then(function () {
                        assert.strictEqual(nv2VolGuardCalls, 0, '[NV2] fresh external status.json (<3s) must skip root FIFO --night-vol-guard');
                        assert.strictEqual(nv2Pl.status().lastNightVolumeGuard.reason, 'external-output-cached');
                        // Re-enter Night Deep and make status.json stale (10s old) -> MUST fail-closed and call --night-vol-guard
                        return nv2Pl.cardSelect('preset.night');
                    }).then(function () {
                        fs.writeFileSync(nvStatusFile, JSON.stringify({
                            state: 'active',
                            speakerSelection: 2,
                            output: 'earc',
                            updatedAtUtc: new Date(Date.now() - 10000).toISOString()
                        }), 'utf8');
                        return nv2Pl.cardSelect('preset.cinema');
                    }).then(function () {
                        assert.strictEqual(nv2VolGuardCalls, 1, '[NV2] stale status.json (>3s) must fail-closed and run --night-vol-guard');
                        return nv2Pl.stop();
                    }).then(function () {
                        try { fs.rmSync(nvTmpDir, { recursive: true, force: true }); } catch (e) {}
                    });
                });
            });
        });
    });

    chain = chain.then(function () {
        return test('Issue #3 Phase 1: Q-Symphony detection, read-only telemetry, diagnostics, UI #rowSymphony & zero blind writes', function () {
            var diag = require('./diagnostics.js');
            var qCmd = diag.buildQsymphonyProbeCommand();
            assert(typeof qCmd === 'string' && qCmd.length > 0, 'buildQsymphonyProbeCommand must return non-empty command');
            assert(Buffer.byteLength(qCmd, 'utf8') < 1500, 'Q-Symphony probe command must stay < 1500 B: ' + Buffer.byteLength(qCmd, 'utf8'));
            assert.strictEqual(qCmd.indexOf('\\'), -1, 'Q-Symphony probe command must be backslash-free for SamsungTvRootAgent');
            assert(qCmd.indexOf('=== Q-SYMPHONY ===') >= 0, 'Q-Symphony probe must emit === Q-SYMPHONY === header');
            assert(!/\bcset\b/i.test(qCmd), 'Q-Symphony probe must NEVER use amixer cset');
            assert(!/\b(?:buxton2ctl|vconftool)\s+set\b/i.test(qCmd), 'Q-Symphony probe must NEVER write buxton/vconf');
            assert(qCmd.indexOf('SetSpeakerDelayOffset') === -1, 'Phase 1 must NEVER call SetSpeakerDelayOffset');

            var expectedAlsa = [
                'symphony sound enable', 'symphony sound mode', 'symphony soundbar info', 'symphony dsp version',
                'symphony stereo mode', 'wifi symphony tv enable', 'wifi speaker connected', 'wifi speaker position',
                'sound blend mode', 'sound object gain control', 'main out delay', 'speaker out delay',
                'spdif out delay', 'speaker out gain', 'spdif out gain', 'amp center speaker mode'
            ];
            for (var ai = 0; ai < expectedAlsa.length; ai++) {
                assert(qCmd.indexOf(expectedAlsa[ai]) >= 0, 'Q-Symphony probe missing ALSA control: ' + expectedAlsa[ai]);
            }
            var expectedBuxton = [
                'db/acm-service/speakersystemmode', 'db/acm/ext_last_symphony_info', 'db/acm/ext_last_symphony_name',
                'db/acm/qsymphonyConfigure', 'db/ssc/QSymphonyAvailable', 'db/ssc/last_connection_route',
                'db/ssc/private_last_qsymphony_connection', 'db/ssc/show_symphony', 'db/hdmicec_service/ext_audio_vendor_id',
                'db/sp-kpi/soundbar_status_code', 'memory/acm-service/receiver_format_support',
                'memory/acm-service/receiver_atmos_support', 'memory/nam/wifi_qsymphony_info',
                'memory/ssc/connected_external_model_info'
            ];
            for (var bi = 0; bi < expectedBuxton.length; bi++) {
                assert(qCmd.indexOf(expectedBuxton[bi]) >= 0, 'Q-Symphony probe missing Buxton/vconf key: ' + expectedBuxton[bi]);
            }

            // POSIX sh -n syntax check + mock execution proving Buxton2 layer dispatch (memory/* -> memory, db/* -> system)
            var shBin = fs.existsSync('/bin/sh') ? '/bin/sh' : 'C:\\Program Files\\Git\\bin\\sh.exe';
            if (fs.existsSync(shBin)) {
                var rSynQ = childProcess.spawnSync(shBin, ['-n', '-c', qCmd], { encoding: 'utf8' });
                assert.strictEqual(rSynQ.status, 0, 'buildQsymphonyProbeCommand failed POSIX sh -n syntax check: ' + rSynQ.stderr);

                var mockBinDir = fs.mkdtempSync(path.join(os.tmpdir(), 'ab-qsym-bin-'));
                try {
                    fs.writeFileSync(path.join(mockBinDir, 'amixer'), '#!/bin/sh\nexit 0\n', { mode: 0o755 });
                    fs.writeFileSync(path.join(mockBinDir, 'buxton2ctl'), '#!/bin/sh\nif [ "$1" = "get" ]; then echo "[$2] $3 = OK"; exit 0; fi\nexit 1\n', { mode: 0o755 });
                    fs.writeFileSync(path.join(mockBinDir, 'vconftool'), '#!/bin/sh\nexit 1\n', { mode: 0o755 });
                    var posixMockBin = mockBinDir.replace(/\\/g, '/').replace(/^([A-Za-z]):/, function (_, d) { return '/' + d.toLowerCase(); });
                    var rExecQ = childProcess.spawnSync(shBin, ['-c', 'PATH="' + posixMockBin + ':$PATH"; ' + qCmd], { encoding: 'utf8' });
                    assert.strictEqual(rExecQ.status, 0, 'buildQsymphonyProbeCommand mock execution failed: ' + rExecQ.stderr);
                    assert(rExecQ.stdout.indexOf('db/acm-service/speakersystemmode=[system] db/acm-service/speakersystemmode = OK') >= 0,
                        'db/* keys must query buxton2ctl get system');
                    assert(rExecQ.stdout.indexOf('memory/acm-service/receiver_format_support=[memory] memory/acm-service/receiver_format_support = OK') >= 0,
                        'memory/* keys must query buxton2ctl get memory, not system');
                    assert(rExecQ.stdout.indexOf('memory/nam/wifi_qsymphony_info=[memory] memory/nam/wifi_qsymphony_info = OK') >= 0,
                        'memory/nam/wifi_qsymphony_info must query buxton2ctl get memory');
                    assert(rExecQ.stdout.indexOf('[system] memory/') === -1,
                        'memory/* keys must NEVER be queried in Buxton2 system layer');
                } finally {
                    try { fs.rmSync(mockBinDir, { recursive: true, force: true }); } catch (e) {}
                }
            }

            // Strictly enforce Phase 1 zero-writes invariant across ALL C# and JS files
            var qReadOnlyFiles = [
                path.join(__dirname, 'helper', 'NativeAlsa.cs'),
                path.join(__dirname, 'helper', 'OutputDetector.cs'),
                path.join(__dirname, 'helper', 'TvDspGuard.cs'),
                path.join(__dirname, 'helper', 'Program.cs'),
                path.join(__dirname, 'helper', 'Trampoline.cs'),
                path.join(__dirname, 'diagnostics.js'),
                path.join(__dirname, 'helper-manager.js'),
                path.join(__dirname, 'index.js')
            ];
            var forbiddenQWriteRe = /(?:cset|TryWrite(?:Bool|Int|IntVector)|(?:buxton2ctl|vconftool)\s+set)[^\r\n]*(?:symphony|sound\s+object\s+gain|main\s+out\s+delay|speaker\s+out\s+delay|spdif\s+out\s+delay|speaker\s+out\s+gain|spdif\s+out\s+gain|amp\s+center\s+speaker)/i;
            for (var qfi = 0; qfi < qReadOnlyFiles.length; qfi++) {
                var qTxt = fs.readFileSync(qReadOnlyFiles[qfi], 'utf8').replace(/\/\/[^\n]*/g, '');
                assert(!forbiddenQWriteRe.test(qTxt), qReadOnlyFiles[qfi] + ' must NEVER write Q-Symphony/delay/gain ALSA or Buxton controls in Phase 1');
                assert.strictEqual(qTxt.indexOf('SetSpeakerDelayOffset'), -1, qReadOnlyFiles[qfi] + ' must NEVER call SetSpeakerDelayOffset in Phase 1');
            }

            // config.js external output classification for optical-symphony, wifiSymphonyTv & numeric speakerSelection
            assert.strictEqual(configLib.isExternalOutput('optical-symphony'), true);
            assert.strictEqual(configLib.isExternalOutput({ wifiSymphonyTv: true }), true);
            assert.strictEqual(configLib.isExternalOutput({ speakerSelection: 0, wifiSymphonyTv: true }), false);
            assert.strictEqual(configLib.isExternalOutput({ speakerSelection: 8 }), true);
            assert.strictEqual(configLib.isExternalOutput({ speakerSelection: 10 }), true);
            assert.strictEqual(configLib.isExternalOutput({ speakerSelection: NaN }), false);
            assert.strictEqual(configLib.isExternalOutput({ speakerSelection: NaN, wifiSymphonyTv: true }), true);

            // index.js status(), card(), and POST /diagnostics/report Q-Symphony coverage
            var tmpDirQ = fs.mkdtempSync(path.join(os.tmpdir(), 'ab-qsym-'));
            var stPathQ = path.join(tmpDirQ, 'status.json');
            var pluginQ = pluginFactory({
                dir: __dirname,
                statusPath: stPathQ,
                config: { get: function () { return configLib.normalize({ enabled: true, soundMode: 'dialog', dialogBoostDb: 6, earcDspMode: 'keep-dsp' }); }, set: function () {} },
                execute: function (cmd) {
                    if (cmd.indexOf('=== Q-SYMPHONY ===') >= 0) {
                        return Promise.resolve({ stdout: '=== Q-SYMPHONY ===\nsymphony dsp version: 25071717\nmain out delay: 113\n', exit_code: 0 });
                    }
                    if (cmd.indexOf('ARCH & TIZEN') >= 0) {
                        return Promise.resolve({ stdout: 'armv7l\nTizen 9.0\n', exit_code: 0 });
                    }
                    if (cmd.indexOf('GSTREAMER') >= 0) {
                        return Promise.resolve({ stdout: 'ffdec_truehd\n', exit_code: 0 });
                    }
                    return Promise.resolve({ stdout: '', exit_code: 0 });
                }
            });

            // TV speakers -> symphony is null
            fs.writeFileSync(stPathQ, JSON.stringify({ state: 'active', output: 'tv-speakers', wifiSymphonyTv: false }), 'utf8');
            var stTv = pluginQ.status();
            assert.strictEqual(stTv.symphony, null, 'symphony telemetry must be null on tv-speakers');
            assert.strictEqual(stTv.wifiSymphonyTv, false);

            // Wired HDMI Q-Symphony -> populated symphony object
            fs.writeFileSync(stPathQ, JSON.stringify({
                state: 'active', output: 'symphony', symphonyOn: true, wifiSymphonyTv: false,
                symphonyMode: 2, symphonyStereoMode: 1, symphonyDspVersion: 25071717, symphonySoundbarInfo: 512,
                mainOutDelayMs: 113, spdifOutDelayMs: 43, soundObjectGain: '10,20,30,40', passThrough: 'off'
            }), 'utf8');
            var stHdmiQ = pluginQ.status();
            assert(stHdmiQ.symphony && stHdmiQ.symphony.transport === 'hdmi' && stHdmiQ.symphony.mode === 2 &&
                stHdmiQ.symphony.stereoMode === 1 && stHdmiQ.symphony.dspVersion === 25071717 &&
                stHdmiQ.symphony.mainOutDelayMs === 113 && stHdmiQ.symphony.spdifOutDelayMs === 43 &&
                stHdmiQ.symphony.soundObjectGain === '10,20,30,40', 'HDMI Q-Symphony status() telemetry mismatch');

            // Optical Q-Symphony -> label, card Pass-Through, and transport='optical'
            fs.writeFileSync(stPathQ, JSON.stringify({
                state: 'active', output: 'optical-symphony', symphonyOn: true, passThrough: 'off', activePath: 'idle'
            }), 'utf8');
            assert.strictEqual(pluginQ.status().symphony.transport, 'optical');
            assert.strictEqual(pluginQ.card().note, 'Q-Symphony (Optical)');
            fs.writeFileSync(stPathQ, JSON.stringify({
                state: 'active', output: 'optical-symphony', symphonyOn: true, passThrough: 'on', activePath: 'hw-mmaudiosink'
            }), 'utf8');
            var cardOptPt = pluginQ.card();
            assert.strictEqual(cardOptPt.choosable, false, 'optical-symphony + Pass-Through=on must be non-choosable Pass-Through');
            assert.strictEqual(cardOptPt.note, 'Q-Sym · Pass-Through');

            // Wi-Fi Q-Symphony -> transport='wifi', wifiSymphonyTv=true, NOT Pass-Through even with PT=on
            fs.writeFileSync(stPathQ, JSON.stringify({
                state: 'active', output: 'wifi-symphony', wifiSymphonyTv: true, passThrough: 'on', activePath: 'sw-mmpcmsink', dec0Codec: 'TRUEHD'
            }), 'utf8');
            var stWifiQ = pluginQ.status();
            assert.strictEqual(stWifiQ.wifiSymphonyTv, true);
            assert.strictEqual(stWifiQ.symphony.transport, 'wifi');
            var cardWifiQ = pluginQ.card();
            assert.strictEqual(cardWifiQ.choosable, true, 'wifi-symphony must NOT be blocked by HDMI Pass-Through flag');
            assert.strictEqual(cardWifiQ.note, 'Q-Sym · TrueHD');

            // POST /diagnostics/report embeds Q-Symphony probe section
            var diagReportPromise = new Promise(function (resolve) {
                var req = new EventEmitter();
                req.method = 'POST';
                var res = {
                    statusCode: 0, body: '', writableEnded: false,
                    writeHead: function (c) { res.statusCode = c; },
                    end: function (b) { res.body = String(b || ''); res.writableEnded = true; resolve(res); }
                };
                assert.strictEqual(pluginQ.route(req, res, 'diagnostics/report'), true);
            });

            // ui.js mock-DOM checks for #rowSymphony across tv-speakers, symphony, wifi-symphony, optical-symphony+PT
            var htmlQ = ui.renderPage('1.5.7-beta');
            assert(htmlQ.indexOf('id="rowSymphony"') >= 0 && htmlQ.indexOf('id="stSymphony"') >= 0, 'UI must contain #rowSymphony and #stSymphony');
            assert(htmlQ.indexOf('eARC / Q-Symphony / External DSP') >= 0, 'UI must clarify eARC / Q-Symphony / External DSP label');
            var scriptMatchQ = htmlQ.match(/<script>([\s\S]*?)<\/script>/);
            assert(scriptMatchQ, 'UI inline script missing');

            function runUiWithPayload(payload) {
                var elsQ = {};
                function mkElQ(id) {
                    if (!elsQ[id]) {
                        elsQ[id] = { id: id, value: '', textContent: '', title: '', checked: false, disabled: false, className: '', style: { display: '' }, addEventListener: function () {} };
                    }
                    return elsQ[id];
                }
                var sbQ = {
                    document: { getElementById: mkElQ, execCommand: function () { return true; } },
                    window: { location: { href: 'http://tv.local:8099/plugins/audio-bridge/s/test/api/ui' } },
                    fetch: function () {
                        return Promise.resolve({
                            ok: true, status: 200,
                            text: function () { return Promise.resolve(JSON.stringify(payload)); }
                        });
                    },
                    setInterval: null, clearInterval: null, Promise: Promise
                };
                vm.runInNewContext(scriptMatchQ[1], sbQ);
                return new Promise(function (resolve) { setTimeout(function () { resolve(elsQ); }, 20); });
            }

            return diagReportPromise.then(function (rDiag) {
                assert.strictEqual(rDiag.statusCode, 200);
                var dj = JSON.parse(rDiag.body);
                assert(dj.ok && dj.report.indexOf('--- Q-Symphony Probe ---') >= 0 && dj.report.indexOf('symphony dsp version: 25071717') >= 0 && dj.report.indexOf('main out delay: 113') >= 0,
                    'POST /diagnostics/report must include Q-Symphony Probe section');

                // Step-3 Q-Symphony probe timeout/failure must NOT discard System + Audio diagnostics
                var pluginQFail = pluginFactory({
                    dir: __dirname,
                    statusPath: stPathQ,
                    config: { get: function () { return configLib.normalize({ enabled: true }); }, set: function () {} },
                    execute: function (cmd) {
                        if (cmd.indexOf('=== Q-SYMPHONY ===') >= 0) {
                            return Promise.resolve({ stdout: '', stderr: '', exit_code: 0, timed_out: true });
                        }
                        if (cmd.indexOf('ARCH & TIZEN') >= 0) {
                            return Promise.resolve({ stdout: 'armv7l\nTizen 6.0\n', exit_code: 0 });
                        }
                        if (cmd.indexOf('GSTREAMER') >= 0) {
                            return Promise.resolve({ stdout: 'ffdec_truehd\n', exit_code: 0 });
                        }
                        return Promise.resolve({ stdout: '', exit_code: 0 });
                    }
                });
                return new Promise(function (resolve) {
                    var reqF = new EventEmitter();
                    reqF.method = 'POST';
                    var resF = {
                        statusCode: 0, body: '', writableEnded: false,
                        writeHead: function (c) { resF.statusCode = c; },
                        end: function (b) { resF.body = String(b || ''); resF.writableEnded = true; resolve(resF); }
                    };
                    pluginQFail.route(reqF, resF, 'diagnostics/report');
                });
            }).then(function (rDiagFail) {
                assert.strictEqual(rDiagFail.statusCode, 200, 'Step-3 Q-Symphony probe timeout must still return HTTP 200 with core diagnostics');
                var djF = JSON.parse(rDiagFail.body);
                assert(djF.ok && djF.report.indexOf('Tizen 6.0') >= 0 && djF.report.indexOf('ffdec_truehd') >= 0 &&
                    djF.report.indexOf('(probe error:') >= 0 && djF.report.indexOf('timed out') >= 0,
                    'Step-3 failure report must keep System/Audio probes and include Q-Symphony probe error note');

                // [QS3]: Standalone tv-speakers skips 30-44 fork Q-Symphony probe & buxton2ctl checked once
                var qCmd3 = diag.buildQsymphonyProbeCommand();
                assert(qCmd3.indexOf('command -v buxton2ctl') >= 0, '[QS3] buildQsymphonyProbeCommand must check buxton2ctl once to skip 14x vconftool fallback forks');
                fs.writeFileSync(stPathQ, JSON.stringify({ state: 'active', output: 'tv-speakers', symphonyOn: false, wifiSymphonyTv: false }), 'utf8');
                var qsProbeCalledOnTv = 0;
                var pluginQTv = pluginFactory({
                    dir: __dirname,
                    statusPath: stPathQ,
                    config: { get: function () { return configLib.normalize({ enabled: true }); }, set: function () {} },
                    execute: function (cmd) {
                        if (cmd.indexOf('=== Q-SYMPHONY ===') >= 0) {
                            qsProbeCalledOnTv++;
                            return Promise.resolve({ stdout: '=== Q-SYMPHONY ===\n', exit_code: 0 });
                        }
                        if (cmd.indexOf('ARCH & TIZEN') >= 0) return Promise.resolve({ stdout: 'armv7l\nTizen 9.0\n', exit_code: 0 });
                        if (cmd.indexOf('GSTREAMER') >= 0) return Promise.resolve({ stdout: 'ffdec_truehd\n', exit_code: 0 });
                        return Promise.resolve({ stdout: '', exit_code: 0 });
                    }
                });
                return new Promise(function (resolve) {
                    var reqT = new EventEmitter(); reqT.method = 'POST';
                    var resT = {
                        statusCode: 0, body: '', writableEnded: false,
                        writeHead: function (c) { resT.statusCode = c; },
                        end: function (b) { resT.body = String(b || ''); resT.writableEnded = true; resolve(resT); }
                    };
                    pluginQTv.route(reqT, resT, 'diagnostics/report');
                }).then(function (rTv) {
                    assert.strictEqual(rTv.statusCode, 200);
                    assert.strictEqual(qsProbeCalledOnTv, 0, '[QS3] standalone tv-speakers must skip 30-44 fork Q-Symphony diagnostics probe');
                    var djT = JSON.parse(rTv.body);
                    assert(djT.report.indexOf('skipped: standalone tv-speakers') >= 0, '[QS3] report must note skipped Q-Symphony probe on tv-speakers');
                    return runUiWithPayload({ helper: { state: 'active', output: 'tv-speakers' }, config: { enabled: true } });
                });
            }).then(function (elsTv) {
                assert.strictEqual(elsTv.rowSymphony.style.display, 'none', '#rowSymphony must stay hidden on tv-speakers');
                assert.strictEqual(elsTv.stSymphony.textContent, '-');
                return runUiWithPayload({
                    helper: {
                        state: 'active', output: 'symphony', symphonyMode: 2, symphonyStereoMode: 1,
                        mainOutDelayMs: 113, spdifOutDelayMs: 43, symphonyDspVersion: 25071717, passThrough: 'off'
                    },
                    config: { enabled: true, soundMode: 'dialog', dialogBoostDb: 6, earcDspMode: 'keep-dsp' }
                });
            }).then(function (elsSym) {
                assert.strictEqual(elsSym.rowSymphony.style.display, '', '#rowSymphony must show on symphony');
                assert.strictEqual(elsSym.stSymphony.textContent, 'Mode 2 · Stereo 1 · Delay TV 113ms / SPDIF 43ms · DSP v25071717');
                assert.strictEqual(elsSym.cfgDialog.disabled, false, 'symphony without Pass-Through must keep DSP controls enabled');
                return runUiWithPayload({
                    helper: { state: 'active', output: 'wifi-symphony', wifiSymphonyTv: true, passThrough: 'on', symphonyDspVersion: 25071717 },
                    config: { enabled: true, soundMode: 'dialog', dialogBoostDb: 6, earcDspMode: 'keep-dsp' }
                });
            }).then(function (elsWifi) {
                assert.strictEqual(elsWifi.rowSymphony.style.display, '', '#rowSymphony must show on wifi-symphony');
                assert.strictEqual(elsWifi.stSymphony.textContent, 'DSP v25071717');
                assert.strictEqual(elsWifi.cfgDialog.disabled, false, 'wifi-symphony must NOT be disabled by lingering HDMI Pass-Through');
                return runUiWithPayload({
                    helper: { state: 'active', output: 'optical-symphony', symphonyOn: true, passThrough: 'on' },
                    config: { enabled: true, soundMode: 'dialog', dialogBoostDb: 6, earcDspMode: 'keep-dsp' }
                });
            }).then(function (elsOptPt) {
                assert.strictEqual(elsOptPt.rowSymphony.style.display, '', '#rowSymphony must show on optical-symphony');
                assert.strictEqual(elsOptPt.stSymphony.textContent, 'Active');
                assert.strictEqual(elsOptPt.cfgDialog.disabled, true, 'optical-symphony + Pass-Through=on must disable DSP controls');
                assert(elsOptPt.modeHint.textContent.indexOf('Digital Pass-Through active') >= 0, 'optical-symphony + Pass-Through=on must show Pass-Through modeHint');
                try { fs.rmSync(tmpDirQ, { recursive: true, force: true }); } catch (e) {}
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

            // 3. helper-manager.js ExecStopPost budget (< 1997 B CI cap) & quote/backslash-free rmmod vab_edid fallback
            var startCmds = [];
            var hm = helperLib.createHelperManager({
                pluginDir: __dirname,
                execute: function (cmd) {
                    startCmds.push(cmd);
                    return Promise.resolve({ stdout: 'UNIT_STOPPED=inactive LOAD_STATE=not-found CLEAN_STOP=0\n', exit_code: 0 });
                }
            });
            return hm.startWatcher(configLib.normalize({ hdmiPassthrough: false }), { ppWhitelistPath: ppWhitelist.STOCK_WHITELIST_PATH }).then(function () {
                var runCmd = startCmds.filter(function (c) { return c.indexOf('systemd-run') >= 0; })[0] || '';
                assert(runCmd.length > 0, 'systemd-run command missing');
                assert(Buffer.byteLength(runCmd, 'utf8') + 12 < 2010, 'systemd-run command exceeds SamsungTvRootAgent CI ceiling (1997 B): ' + Buffer.byteLength(runCmd, 'utf8'));
                assert(runCmd.indexOf('rmmod vab_edid') >= 0, 'ExecStopPost fallback must include rmmod vab_edid');
                var cfgCmd = startCmds.filter(function (c) { return c.indexOf('config.json.tmp') >= 0; })[0] || '';
                assert(cfgCmd.length > 0, 'writeHelperConfig command missing');

                // 4. UI rendering: Experimental section, status chips, sub-option disabled when main toggle OFF
                var html = ui.renderPage('1.5.7-beta');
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
                    version: '1.5.7-beta',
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

    chain = chain.then(function () {
        return test('Krok 3A ([N3]/[N4]/[N6]/[D5]/[D6]/[CM2]): 1-FIFO live preset change, cleanStopped skip, batched extract+.dll.sha, inline PP verify, zero Compiled Regex, deadline loop', function () {
            // 1. Source invariants for [D5], [D6], [CM2]
            var tvGuardSrc = fs.readFileSync(path.join(__dirname, 'helper', 'TvDspGuard.cs'), 'utf8');
            var tvGuardNoComments = tvGuardSrc.replace(/\/\/[^\n]*/g, '');
            assert.strictEqual(tvGuardNoComments.indexOf('RegexOptions.Compiled'), -1, '[D6] TvDspGuard.cs must not use RegexOptions.Compiled');
            assert(tvGuardSrc.indexOf('public static int? GetNextWaitMs(DateTime nowUtc)') >= 0, '[CM2] TvDspGuard must expose GetNextWaitMs');
            var spSrc = fs.readFileSync(path.join(__dirname, 'helper', 'SemanticPatcher.cs'), 'utf8').replace(/\/\/[^\n]*/g, '');
            var dcStart = spSrc.indexOf('public static ResolvedFirmwarePlan DiscoverCached');
            var dcEnd = spSrc.indexOf('public static void ClearCache');
            assert(dcStart >= 0 && dcEnd > dcStart && spSrc.slice(dcStart, dcEnd).indexOf('Sha256File') === -1,
                '[D5] SemanticPatcher.DiscoverCached must not pre-hash via Sha256File before DiscoverFromFiles');
            var progSrc = fs.readFileSync(path.join(__dirname, 'helper', 'Program.cs'), 'utf8');
            assert(progSrc.indexOf('ComputeLoopWaitMs(') >= 0 && progSrc.indexOf('TvDspGuard.GetNextWaitMs(') >= 0 && progSrc.indexOf('hdmiCtrl?.GetNextWaitMs(') >= 0,
                '[CM2] Program.cs must use unified deadline-driven ComputeLoopWaitMs');

            // 2. [N6] startWatcher batches extractBinary + writeHelperConfig into 1 FIFO (3 total instead of 4), with .dll.sha fast-skip
            var swCmds = [];
            var mgrN6 = helperLib.createHelperManager({
                pluginDir: __dirname,
                execute: function (cmd) {
                    swCmds.push(cmd);
                    if (cmd.indexOf('UNIT_STOPPED=') >= 0) {
                        return Promise.resolve({ stdout: 'UNIT_STOPPED=inactive LOAD_STATE=not-found CLEAN_STOP=0\n', exit_code: 0 });
                    }
                    return Promise.resolve({ stdout: 'EXTRACTED_CACHED=1\n', exit_code: 0 });
                },
                log: function () {}
            });
            return mgrN6.startWatcher(configLib.normalize({}), { parentGraceSec: 45 }).then(function () {
                assert.strictEqual(swCmds.length, 3, '[N6] startWatcher must execute 3 FIFOs (stopUnitOnly, batched extract+cfg, systemd-run), got ' + swCmds.length);
                assert(swCmds[0].indexOf('UNIT_STOPPED=') >= 0, '[N6] first startWatcher FIFO must be stopUnitOnly');
                assert(swCmds[1].indexOf(helperLib.DLL_SHA_PATH) >= 0 && swCmds[1].indexOf('config.json.tmp') >= 0,
                    '[N6] second startWatcher FIFO must batch .dll.sha extract check + config.json.tmp write');
                assert(swCmds[2].indexOf('systemd-run') >= 0, '[N6] third startWatcher FIFO must be systemd-run');
                assert(Buffer.byteLength(swCmds[1], 'utf8') < 1900, '[N6] batched extract+cfg FIFO must stay < 1900 B, got ' + Buffer.byteLength(swCmds[1], 'utf8'));
                assert(Buffer.byteLength(swCmds[2], 'utf8') + 12 < 2010, '[N6] systemd-run FIFO must stay < 2010 B');

                // POSIX sh -n check on extractBinary (.dll.sha) command
                var shBin = fs.existsSync('/bin/sh') ? '/bin/sh' : 'C:\\Program Files\\Git\\bin\\sh.exe';
                if (fs.existsSync(shBin)) {
                    var rSyn = childProcess.spawnSync(shBin, ['-n', '-c', stripWindowsTestPaths(swCmds[1])], { encoding: 'utf8' });
                    assert.strictEqual(rSyn.status, 0, '[N6] batched extract+cfg command failed POSIX sh -n: ' + rSyn.stderr);
                }

                // 3. [N3] + [N4] + [N6] end-to-end FIFO counts on live preset change, inline PP verify, and cleanStopped disable/restore
                var tmpDir3A = fs.mkdtempSync(path.join(os.tmpdir(), 'ab-krok3a-'));
                var stPath3A = path.join(tmpDir3A, 'status.json');
                var cfg3A = configLib.normalize({ enabled: true, soundMode: 'cinema', routeHttpToMuse: true, wrtDeviceProfile: false });
                var fifoLog = [];
                var stockPp = JSON.stringify({ version: 'local5.5.01', pp_allow_all_HTTP_apps: true, pp_allow_all_HLS_apps: true });
                var pl3A = pluginFactory({
                    id: 'audio-bridge',
                    dir: __dirname,
                    statusPath: stPath3A,
                    config: {
                        get: function () { return cfg3A; },
                        set: function (v) { cfg3A = v; }
                    },
                    execute: function (cmd) {
                        fifoLog.push(cmd);
                        if (cmd.indexOf('UNIT_STOPPED=') >= 0) {
                            return Promise.resolve({ stdout: 'UNIT_STOPPED=inactive LOAD_STATE=not-found CLEAN_STOP=1\n', exit_code: 0 });
                        }
                        if (cmd.indexOf('config.json.tmp') >= 0) {
                            // Simulate helper immediately syncing status.json on disk via inotify
                            var c = cfg3A;
                            var fp = [
                                c.enabled ? 'true' : 'false', c.soundMode, c.cinemaStyle, c.nightStyle,
                                Number(c.tvParityGainDb).toFixed(2), Number(c.dialogBoostDb).toFixed(2),
                                c.extraDialog ? 'true' : 'false', c.limiterEnabled ? 'true' : 'false',
                                c.nightMode ? 'true' : 'false', c.earcDspMode, c.outputMode, c.tvDspGuardMode,
                                String(c.fastRenderingMs), c.vodBufferTuning ? 'true' : 'false',
                                String(c.httpMaxRingBufferBytes), Number(c.httpBufferingTimeSec).toFixed(2),
                                c.ac3DialogBoost ? 'true' : 'false', c.eac3DialogBoost ? 'true' : 'false',
                                c.hdmiPassthrough ? 'true' : 'false', c.hdmiPassthroughEdid ? 'true' : 'false'
                            ].join('|');
                            fs.writeFileSync(stPath3A, JSON.stringify({ state: 'active', musePid: 5555, output: 'tv-speakers', configFingerprint: fp }), 'utf8');
                            return Promise.resolve({ stdout: 'OK\n', exit_code: 0 });
                        }
                        if (cmd.indexOf('mount --bind') >= 0) {
                            assert(cmd.indexOf('grep -q " $P " /proc/1/mountinfo') >= 0, '[N6] ppWhitelist install must verify /proc/1/mountinfo inline');
                            return Promise.resolve({ stdout: 'PP_PATH=' + ppWhitelist.STOCK_WHITELIST_PATH + '\nPP_MOUNTED_OK=1\n', exit_code: 0 });
                        }
                        if (cmd.indexOf('PP_MOUNTED=') >= 0) {
                            return Promise.resolve({ stdout: 'PP_PATH=' + ppWhitelist.STOCK_WHITELIST_PATH + '\nPP_MOUNTED=1\nPP_JSON_BEGIN\n{"pp_allow_all_HTTP_apps":false}\nPP_JSON_END\n', exit_code: 0 });
                        }
                        if (cmd.indexOf('PP_JSON_BEGIN') >= 0) {
                            return Promise.resolve({ stdout: 'PP_PATH=' + ppWhitelist.STOCK_WHITELIST_PATH + '\nPP_JSON_BEGIN\n' + stockPp + '\nPP_JSON_END\n', exit_code: 0 });
                        }
                        if (cmd.indexOf('UNIT=') >= 0) {
                            return Promise.resolve({ stdout: 'UNIT=active\nNATIVE=inactive\n{"state":"active","musePid":5555,"output":"tv-speakers"}\n', exit_code: 0 });
                        }
                        if (cmd.indexOf('MOUNTED=') >= 0) {
                            return Promise.resolve({ stdout: 'MOUNTED=0\nSHA=' + wrtProfile.STOCK_RUNTIME_SHA256 + '\n', exit_code: 0 });
                        }
                        return Promise.resolve({ stdout: 'OK\n', exit_code: 0 });
                    }
                });

                function callRoute3A(method, sub, bodyObj) {
                    return new Promise(function (resolve) {
                        var req = new EventEmitter(); req.method = method;
                        var res = {
                            statusCode: 0, body: '', writableEnded: false,
                            writeHead: function (c) { res.statusCode = c; },
                            end: function (b) { res.body = String(b || ''); res.writableEnded = true; resolve(res); }
                        };
                        pl3A.route(req, res, sub);
                        if (bodyObj !== undefined) req.emit('data', Buffer.from(JSON.stringify(bodyObj), 'utf8'));
                        req.emit('end');
                    });
                }

                return pl3A.start().then(function () {
                    // [N6] Verify startWatcher ran strictly BEFORE ppWhitelist install AND skipped redundant ppWhitelistPostStatus
                    var idxSr = -1, idxPpInstall = -1;
                    for (var i = 0; i < fifoLog.length; i++) {
                        if (idxSr < 0 && fifoLog[i].indexOf('systemd-run') >= 0) idxSr = i;
                        if (idxPpInstall < 0 && fifoLog[i].indexOf('mount --bind') >= 0) idxPpInstall = i;
                    }
                    assert(idxSr >= 0 && idxPpInstall > idxSr, '[N6] startWatcher MUST run strictly BEFORE syncHttpRouting (ppWhitelist install)');
                    // Only 1 PP_MOUNTED= check (from final refreshLiveStatus), ZERO from ppWhitelistPostStatus!
                    var ppStatusBetween = fifoLog.slice(idxPpInstall + 1).filter(function (c) { return c.indexOf('PP_MOUNTED=') >= 0; });
                    assert.strictEqual(ppStatusBetween.length, 1, '[N6] inline PP_MOUNTED_OK=1 must skip redundant ppWhitelistPostStatus FIFO');

                    // [N3] Pure live preset change MUST take EXACTLY 1 root FIFO (writeHelperConfig only!)
                    fifoLog = [];
                    return pl3A.cardSelect('preset.dialog');
                }).then(function (sel) {
                    assert.strictEqual(sel.ok, true);
                    assert.strictEqual(fifoLog.length, 1, '[N3] live preset change must execute EXACTLY 1 root FIFO (writeHelperConfig), got ' + fifoLog.length);
                    assert(fifoLog[0].indexOf('config.json.tmp') >= 0, '[N3] single FIFO must be writeHelperConfig');

                    // [N4] Disabling engine when stopUnitOnly returns CLEAN_STOP=1 must skip redundant --restore-only!
                    fifoLog = [];
                    return callRoute3A('POST', 'config', { enabled: false });
                }).then(function (rDis) {
                    assert.strictEqual(rDis.statusCode, 200);
                    assert.strictEqual(fifoLog.some(function (c) { return c.indexOf('--restore-only') >= 0; }), false,
                        '[N4] disable with CLEAN_STOP=1 must skip redundant --restore-only');

                    // [N4] POST /restore when stopUnitOnly returns CLEAN_STOP=1 must skip redundant --restore-only!
                    fifoLog = [];
                    return callRoute3A('POST', 'restore');
                }).then(function (rRest) {
                    assert.strictEqual(rRest.statusCode, 200);
                    assert.strictEqual(JSON.parse(rRest.body).message, 'clean-stopped-by-watcher');
                    assert.strictEqual(fifoLog.some(function (c) { return c.indexOf('--restore-only') >= 0; }), false,
                        '[N4] POST /restore with CLEAN_STOP=1 must skip redundant --restore-only');
                    return pl3A.stop();
                }).then(function () {
                    try { fs.rmSync(tmpDir3A, { recursive: true, force: true }); } catch (e) {}
                });
            });
        });
    });

    chain = chain.then(function () {
        return test('startWatcher ordering regression: stopUnitOnly (incl. retries) -> extractAndWriteConfig -> systemd-run', function () {
            function classifyCmd(cmd) {
                if (cmd.indexOf('UNIT_STOPPED=') >= 0) return 'stopUnitOnly';
                if (cmd.indexOf(helperLib.DLL_SHA_PATH) >= 0 && cmd.indexOf('config.json.tmp') >= 0) return 'extractAndWriteConfig';
                if (cmd.indexOf('systemd-run') >= 0) return 'systemd-run';
                return 'other';
            }

            // 1. Clean start: stopUnitOnly -> extractAndWriteConfig -> systemd-run
            var seqClean = [];
            var mgrClean = helperLib.createHelperManager({
                pluginDir: __dirname,
                execute: function (cmd) {
                    seqClean.push(classifyCmd(cmd));
                    if (cmd.indexOf('UNIT_STOPPED=') >= 0) {
                        return Promise.resolve({ stdout: 'UNIT_STOPPED=inactive LOAD_STATE=not-found CLEAN_STOP=0\n', exit_code: 0 });
                    }
                    return Promise.resolve({ stdout: 'EXTRACTED_BYTES=100000\n', exit_code: 0 });
                },
                log: function () {}
            });

            // 2. Deactivating retry (rapid disable->install->enable): stopUnitOnly x2 -> extractAndWriteConfig -> systemd-run
            var seqDeact = [];
            var deactStopCount = 0;
            var mgrDeactSeq = helperLib.createHelperManager({
                pluginDir: __dirname,
                execute: function (cmd) {
                    seqDeact.push(classifyCmd(cmd));
                    if (cmd.indexOf('UNIT_STOPPED=') >= 0) {
                        deactStopCount++;
                        return Promise.resolve({
                            stdout: deactStopCount === 1
                                ? 'UNIT_STOPPED=deactivating LOAD_STATE=loaded CLEAN_STOP=0\n'
                                : 'UNIT_STOPPED=inactive LOAD_STATE=not-found CLEAN_STOP=0\n',
                            exit_code: 0
                        });
                    }
                    return Promise.resolve({ stdout: 'EXTRACTED_BYTES=100000\n', exit_code: 0 });
                },
                log: function () {}
            });

            // 3. UnitExists retry: stopUnitOnly -> extractAndWriteConfig -> systemd-run (UnitExists) -> stopUnitOnly -> extractAndWriteConfig -> systemd-run
            var seqUnitExists = [];
            var srAttempt = 0;
            var mgrUnitExistsSeq = helperLib.createHelperManager({
                pluginDir: __dirname,
                execute: function (cmd) {
                    seqUnitExists.push(classifyCmd(cmd));
                    if (cmd.indexOf('UNIT_STOPPED=') >= 0) {
                        return Promise.resolve({ stdout: 'UNIT_STOPPED=inactive LOAD_STATE=not-found CLEAN_STOP=0\n', exit_code: 0 });
                    }
                    if (cmd.indexOf('systemd-run') >= 0) {
                        srAttempt++;
                        if (srAttempt === 1) {
                            return Promise.resolve({ stdout: '', stderr: 'Unit vetro-audio-bridge.service already exists.\n', exit_code: 1 });
                        }
                    }
                    return Promise.resolve({ stdout: 'OK\n', exit_code: 0 });
                },
                log: function () {}
            });

            var cfg = configLib.normalize({});
            return mgrClean.startWatcher(cfg, { parentGraceSec: 45 }).then(function () {
                assert.deepStrictEqual(seqClean, ['stopUnitOnly', 'extractAndWriteConfig', 'systemd-run'],
                    'clean startWatcher order mismatch: ' + JSON.stringify(seqClean));
                return mgrDeactSeq.startWatcher(cfg, { parentGraceSec: 45 });
            }).then(function () {
                assert.deepStrictEqual(seqDeact, ['stopUnitOnly', 'stopUnitOnly', 'extractAndWriteConfig', 'systemd-run'],
                    'deactivating retry startWatcher order mismatch: ' + JSON.stringify(seqDeact));
                return mgrUnitExistsSeq.startWatcher(cfg, { parentGraceSec: 45 });
            }).then(function () {
                assert.deepStrictEqual(seqUnitExists, [
                    'stopUnitOnly', 'extractAndWriteConfig', 'systemd-run',
                    'stopUnitOnly', 'extractAndWriteConfig', 'systemd-run'
                ], 'UnitExists retry startWatcher order mismatch: ' + JSON.stringify(seqUnitExists));
            });
        });
    });

    chain = chain.then(function () {
        return test('Bundle optimization: Z85 round-trip, .vplugin unpack SHA-256 verification, UEP-safe temp cleanup, size & ExecStopPost budgets', function () {
            var zlib = require('zlib');
            var crypto = require('crypto');

            // 1. Z85 round-trip across edge lengths (0,1,2,3,4,5,7,8,255,1024) + all-zeroes + all-0xFF + JSON-safety (0 escaping)
            var lengths = [0, 1, 2, 3, 4, 5, 7, 8, 255, 1024];
            for (var li = 0; li < lengths.length; li++) {
                var sz = lengths[li];
                var samples = [
                    crypto.randomBytes(sz),
                    Buffer.alloc(sz, 0x00),
                    Buffer.alloc(sz, 0xff)
                ];
                for (var si = 0; si < samples.length; si++) {
                    var orig = samples[si];
                    var enc = pack.encodeZ85(orig);
                    assert.strictEqual(enc.indexOf('"'), -1, 'Z85 must never contain double quotes');
                    assert.strictEqual(enc.indexOf('\\'), -1, 'Z85 must never contain backslashes');
                    assert.strictEqual(JSON.stringify(enc).length, enc.length + 2, 'Z85 must have 0 JSON escaping overhead');
                    var dec = helperLib.decodeZ85(enc);
                    assert(orig.equals(dec), 'Z85 round-trip mismatch at len=' + sz + ' sample=' + si);
                }
            }

            // 2. Round-trip unpack of built .vplugin -> Z85 decode -> gunzip -> byte-for-byte SHA-256 match with prod Release DLL
            var bundlePath = path.join(__dirname, 'dist', 'audio-bridge-1.5.10-beta.vplugin');
            var bundleRaw = fs.readFileSync(bundlePath, 'utf8');
            var bundleObj = JSON.parse(bundleRaw);
            var names = Object.keys(bundleObj.files);
            var rawPayloadBytes = 0;
            for (var ni = 0; ni < names.length; ni++) {
                rawPayloadBytes += Buffer.byteLength(bundleObj.files[names[ni]], 'utf8');
            }
            var serializedBytes = Buffer.byteLength(bundleRaw, 'utf8');
            assert(names.length <= 20, 'file count exceeds 20: ' + names.length);
            assert(rawPayloadBytes < 524288, 'raw payload exceeds 524288 B: ' + rawPayloadBytes);
            assert(serializedBytes < 528384, 'serialized JSON exceeds 528384 B: ' + serializedBytes);
            assert(typeof bundleObj.files['audio-bridge.dll.gz.z85'] === 'string', '.vplugin must embed audio-bridge.dll.gz.z85');
            assert.strictEqual(bundleObj.files['audio-bridge.dll.gz.b64'], undefined, '.vplugin must not embed legacy .gz.b64 alongside .gz.z85');

            var unpackedGz = helperLib.decodeZ85(bundleObj.files['audio-bridge.dll.gz.z85']);
            var unpackedDll = zlib.gunzipSync(unpackedGz);
            var diskDll = fs.readFileSync(path.join(__dirname, 'helper', 'bin', 'Release', 'netcoreapp3.1', 'audio-bridge.dll'));
            var shaUnpacked = crypto.createHash('sha256').update(unpackedDll).digest('hex');
            var shaDisk = crypto.createHash('sha256').update(diskDll).digest('hex');
            assert.strictEqual(shaUnpacked, shaDisk, 'unpacked .vplugin DLL SHA-256 must match Release audio-bridge.dll');

            // 3. ExecStopPost / startWatcher command budget (<= 1997 B) + UEP-safe temp staging cleanup on success & error
            var capturedCmds = [];
            var stagedPaths = [];
            var mgrZ = helperLib.createHelperManager({
                pluginDir: __dirname,
                execute: function (cmd) {
                    capturedCmds.push(cmd);
                    var mStage = /p='([^']+)'/.exec(cmd);
                    if (mStage) {
                        stagedPaths.push(mStage[1]);
                        assert(fs.existsSync(mStage[1]), 'staged .gz file must exist while root-agent command runs');
                        var stagedBuf = fs.readFileSync(mStage[1]);
                        assert(stagedBuf.equals(unpackedGz), 'staged .gz file must match decoded Z85 gzip bytes');
                    }
                    if (cmd.indexOf('UNIT_STOPPED=') >= 0) {
                        return Promise.resolve({ stdout: 'UNIT_STOPPED=inactive LOAD_STATE=not-found CLEAN_STOP=0\n', exit_code: 0 });
                    }
                    return Promise.resolve({ stdout: 'EXTRACTED_BYTES=' + diskDll.length + '\n', exit_code: 0 });
                },
                log: function () {}
            });
            return mgrZ.startWatcher(configLib.normalize({}), { ppWhitelistPath: ppWhitelist.STOCK_WHITELIST_PATH }).then(function () {
                assert(stagedPaths.length === 1, 'expected 1 staged .gz temp file during cold startWatcher');
                assert(!fs.existsSync(stagedPaths[0]), 'staged .gz temp file must be cleaned up after extractAndWriteConfig');
                var runCmd = capturedCmds.filter(function (c) { return c.indexOf('systemd-run') >= 0; })[0] || '';
                assert(Buffer.byteLength(runCmd, 'utf8') + 12 < 2010, 'startWatcher cmd must stay <= 1997 B, got ' + Buffer.byteLength(runCmd, 'utf8'));

                // Also verify cleanup when execute() fails (no leaked temp files on error)
                var errStaged = '';
                var mgrErr = helperLib.createHelperManager({
                    pluginDir: __dirname,
                    execute: function (cmd) {
                        var ms = /p='([^']+)'/.exec(cmd);
                        if (ms) errStaged = ms[1];
                        return Promise.resolve({ stdout: '', stderr: 'boom', exit_code: 1 });
                    },
                    log: function () {}
                });
                return mgrErr.extractBinary(true).then(function () {
                    assert.fail('expected extractBinary error');
                }, function () {
                    assert(errStaged.length > 0 && !fs.existsSync(errStaged), 'staged .gz temp file must be unlinked on root-agent failure');
                });
            });
        });
    });

    chain = chain.then(function () {
        return test('Decoupled HdmiPassthrough lifecycle: (enabled=false, hdmi=true), (false, false), (true, false) & UI independence', function () {
            // 1. configLib.needsHelper truth table
            assert.strictEqual(configLib.needsHelper({ enabled: false, hdmiPassthrough: false }), false);
            assert.strictEqual(configLib.needsHelper({ enabled: false, hdmiPassthrough: true }), true);
            assert.strictEqual(configLib.needsHelper({ enabled: true, hdmiPassthrough: false }), true);
            assert.strictEqual(configLib.needsHelper({ enabled: true, hdmiPassthrough: true }), true);

            var stockPp = JSON.stringify({ version: 'local5.5.01', pp_allow_all_HTTP_apps: true, pp_allow_all_HLS_apps: true });
            function makeMockPlugin(initialCfg) {
                var savedCfg = configLib.normalize(initialCfg);
                var cmds = [];
                var unitActive = false;
                var ppMounted = false;
                var pl = pluginFactory({
                    id: 'audio-bridge',
                    dir: __dirname,
                    config: {
                        get: function () { return savedCfg; },
                        set: function (v) { savedCfg = v; }
                    },
                    execute: function (cmd) {
                        cmds.push(cmd);
                        if (cmd.indexOf('systemd-run') >= 0) {
                            unitActive = true;
                            return Promise.resolve({ stdout: 'Running as unit: vetro-audio-bridge.service\n', exit_code: 0 });
                        }
                        if (cmd.indexOf('UNIT_STOPPED=') >= 0) {
                            var was = unitActive;
                            unitActive = false;
                            return Promise.resolve({ stdout: 'UNIT_STOPPED=inactive LOAD_STATE=not-found CLEAN_STOP=' + (was ? '1' : '0') + '\n', exit_code: 0 });
                        }
                        if (cmd.indexOf('UNIT=') >= 0 && cmd.indexOf('NATIVE=') >= 0) {
                            var stObj = {
                                state: savedCfg.enabled ? 'active' : (savedCfg.hdmiPassthrough ? 'hdmi-only' : 'bypassed-stock'),
                                output: 'earc',
                                hdmiPassthrough: savedCfg.hdmiPassthrough
                                    ? { enabled: true, state: 'loopback-active', reason: 'hdmi4', loopbackActive: true, edidHooked: true, activePort: 4, pmState: 1, vermagic: '5.4.77', failClosedReason: '' }
                                    : { enabled: false, state: 'disabled', reason: 'off', loopbackActive: false, edidHooked: false, activePort: null, pmState: null, vermagic: '', failClosedReason: '' }
                            };
                            return Promise.resolve({ stdout: 'UNIT=' + (unitActive ? 'active' : 'inactive') + '\nNATIVE=inactive\n' + JSON.stringify(stObj) + '\n', exit_code: 0 });
                        }
                        if (cmd.indexOf('PP_MOUNTED_OK=1') >= 0) {
                            ppMounted = true;
                            return Promise.resolve({ stdout: 'PP_PATH=' + ppWhitelist.STOCK_WHITELIST_PATH + '\nPP_MOUNTED_OK=1\n', exit_code: 0 });
                        }
                        if (cmd.indexOf('PP_JSON_BEGIN') >= 0 && cmd.indexOf('umount') >= 0 && cmd.indexOf('PP_MOUNTED=') >= 0) {
                            ppMounted = false;
                            return Promise.resolve({ stdout: 'PP_PATH=' + ppWhitelist.STOCK_WHITELIST_PATH + '\nPP_MOUNTED=0\nPP_JSON_BEGIN\n' + stockPp + '\nPP_JSON_END\n', exit_code: 0 });
                        }
                        if (cmd.indexOf('PP_JSON_BEGIN') >= 0) {
                            return Promise.resolve({ stdout: 'PP_PATH=' + ppWhitelist.STOCK_WHITELIST_PATH + '\nPP_MOUNTED=' + (ppMounted ? '1' : '0') + '\nPP_JSON_BEGIN\n' + stockPp + '\nPP_JSON_END\n', exit_code: 0 });
                        }
                        if (cmd.indexOf('MOUNTED=') >= 0) {
                            return Promise.resolve({ stdout: 'MOUNTED=0\nSHA=' + wrtProfile.STOCK_RUNTIME_SHA256 + '\n', exit_code: 0 });
                        }
                        return Promise.resolve({ stdout: 'OK\n', exit_code: 0 });
                    }
                });
                function postCfg(body) {
                    return new Promise(function (resolve, reject) {
                        var req = new EventEmitter();
                        req.method = 'POST';
                        var res = {
                            statusCode: 0, body: '', writableEnded: false,
                            writeHead: function (c) { res.statusCode = c; },
                            end: function (b) {
                                res.body = String(b || '');
                                res.writableEnded = true;
                                if (res.statusCode >= 400) reject(new Error(res.body));
                                else resolve(JSON.parse(res.body));
                            }
                        };
                        pl.route(req, res, 'config');
                        req.emit('data', Buffer.from(JSON.stringify(body), 'utf8'));
                        req.emit('end');
                    });
                }
                return { pl: pl, cmds: cmds, postCfg: postCfg, getUnit: function () { return unitActive; }, getPp: function () { return ppMounted; } };
            }

            // 2. Pure HDMI-IN mode: enabled=false, hdmiPassthrough=true -> starts watcher, does NOT mount pp-whitelist, card shows HDMI-IN Only
            var mHdmi = makeMockPlugin({ enabled: false, hdmiPassthrough: true, hdmiPassthroughEdid: true, routeHttpToMuse: true });
            return mHdmi.pl.start().then(function () {
                assert.strictEqual(mHdmi.getUnit(), true, '(false, true) start() must launch helper watcher');
                assert.strictEqual(mHdmi.getPp(), false, '(false, true) start() must NOT mount pp-whitelist');
                assert(mHdmi.cmds.some(function (c) { return c.indexOf('systemd-run') >= 0; }), '(false, true) must run systemd-run');
                assert(!mHdmi.cmds.some(function (c) { return c.indexOf('PP_MOUNTED_OK=1') >= 0; }), '(false, true) must never install pp-whitelist');
                var cfgWrite = mHdmi.cmds.filter(function (c) { return c.indexOf('config.json.tmp') >= 0; })[0] || '';
                assert(cfgWrite.indexOf('"enabled":false') >= 0 && cfgWrite.indexOf('"hdmiPassthrough":true') >= 0,
                    '(false, true) must write enabled:false & hdmiPassthrough:true to helper config');
                var cardHdmi = mHdmi.pl.card();
                assert.strictEqual(cardHdmi.note, 'HDMI-IN Only');
                assert.strictEqual(cardHdmi.rows[0].id, 'status.hdmi');

                // Disabling hdmiPassthrough -> (false, false) cleanly stops watcher & restores stock
                mHdmi.cmds.length = 0;
                return mHdmi.postCfg({ hdmiPassthrough: false });
            }).then(function () {
                assert.strictEqual(mHdmi.getUnit(), false, '(false, true) -> (false, false) must stop watcher');
                assert(mHdmi.cmds.some(function (c) { return c.indexOf('UNIT_STOPPED=') >= 0; }), 'must run stopUnitOnly on (false, false)');
                assert.strictEqual(mHdmi.pl.card().rows[0].label, 'Engine Off');

                // 3. Both off from start: (enabled=false, hdmiPassthrough=false) -> never launches systemd-run
                var mOff = makeMockPlugin({ enabled: false, hdmiPassthrough: false });
                return mOff.pl.start().then(function () {
                    assert.strictEqual(mOff.getUnit(), false, '(false, false) start() must NOT start watcher');
                    assert(!mOff.cmds.some(function (c) { return c.indexOf('systemd-run') >= 0; }), '(false, false) must never invoke systemd-run');
                });
            }).then(function () {
                // 4. Classic internal-app mode (enabled=true, hdmiPassthrough=false) + live switch to (enabled=false, hdmiPassthrough=true)
                var mClassic = makeMockPlugin({ enabled: true, hdmiPassthrough: false, routeHttpToMuse: true });
                return mClassic.pl.start().then(function () {
                    assert.strictEqual(mClassic.getUnit(), true, '(true, false) must start watcher');
                    assert.strictEqual(mClassic.getPp(), true, '(true, false) with routeHttpToMuse=true must mount pp-whitelist');
                    // Enable hdmiPassthrough while keeping enabled=true, then turn off enabled -> watcher stays running without restart, pp-whitelist unmounted!
                    return mClassic.postCfg({ hdmiPassthrough: true });
                }).then(function () {
                    mClassic.cmds.length = 0;
                    return mClassic.postCfg({ enabled: false });
                }).then(function () {
                    assert.strictEqual(mClassic.getUnit(), true, '(true, true) -> (false, true) must keep watcher running without stopping it');
                    assert.strictEqual(mClassic.getPp(), false, '(true, true) -> (false, true) must unmount pp-whitelist');
                    assert(!mClassic.cmds.some(function (c) { return c.indexOf('systemd-run') >= 0; }), 'must update config in-place without restarting watcher');
                    return mClassic.pl.stop();
                }).then(function () {
                    assert.strictEqual(mClassic.getUnit(), false, 'stop() must cleanly stop watcher');
                });
            }).then(function () {
                // 5. UI independence check: enabled=false, hdmiPassthrough=true keeps HDMI toggle interactive & shows hdmi-only status
                var html = ui.renderPage('1.5.7-beta');
                var scriptMatch = html.match(/<script>([\s\S]*?)<\/script>/);
                var els = {};
                function mkEl(id) {
                    if (!els[id]) els[id] = { id: id, value: '', textContent: '', title: '', checked: false, disabled: false, className: '', style: { display: '' }, addEventListener: function () {} };
                    return els[id];
                }
                var mockSt = {
                    version: '1.5.7-beta',
                    running: true,
                    config: configLib.normalize({ enabled: false, hdmiPassthrough: true, hdmiPassthroughEdid: true }),
                    unitState: 'active',
                    helper: {
                        state: 'hdmi-only',
                        musePid: 0,
                        output: 'earc',
                        hdmiPassthrough: { enabled: true, state: 'loopback-active', reason: 'hdmi4', loopbackActive: true, edidHooked: true, activePort: 4, pmState: 1, vermagic: '5.4.77', failClosedReason: '' }
                    },
                    logs: []
                };
                var sandbox = {
                    document: { getElementById: mkEl, execCommand: function () { return true; } },
                    window: { location: { href: 'http://tv.local:8099/plugins/audio-bridge/s/test/api/ui' } },
                    fetch: function () {
                        return Promise.resolve({ ok: true, status: 200, text: function () { return Promise.resolve(JSON.stringify(mockSt)); } });
                    },
                    setInterval: null, clearInterval: null, Promise: Promise
                };
                vm.runInNewContext(scriptMatch[1], sandbox);
                return new Promise(function (resolve) { setTimeout(resolve, 20); }).then(function () {
                    assert.strictEqual(els.cfgEnabled.checked, false);
                    assert.strictEqual(els.cfgHdmiPassthrough.checked, true);
                    assert.strictEqual(els.cfgHdmiPassthrough.disabled, false, 'HDMI passthrough toggle must remain enabled when Layer 0A Engine is off');
                    assert.strictEqual(els.cfgHdmiPassthroughEdid.disabled, false, 'HDMI EDID toggle must remain enabled when hdmiPassthrough is on');
                    assert.strictEqual(els.stState.textContent, 'hdmi-only');
                    assert.strictEqual(els.stState.className, 'chip ok');
                    assert.strictEqual(els.stDsp.textContent, 'Stock TV Apps (HDMI-IN Only)');
                    assert(els.modeHint.textContent.indexOf('standalone') >= 0, 'modeHint must explain standalone HDMI-IN mode: ' + els.modeHint.textContent);
                });
            });
        });
    });

    chain = chain.then(function () {
        return test('Issue #2 regressions: HDMI disable sync waits for restoring->disabled, verify UI clarity, diagnostics HDMI telemetry', function () {
            var diagnostics = require('./diagnostics.js');
            // 1. diagnostics.js includes source_type, pm/state, main out source select, and HDMI-IN summary line
            var sysCmd = diagnostics.buildSystemProbeCommand();
            var audCmd = diagnostics.buildAudioProbeCommand();
            assert(sysCmd.indexOf('memory/system/source_type') >= 0, 'system probe must collect memory/system/source_type');
            assert(sysCmd.indexOf('memory/pm/state') >= 0, 'system probe must collect memory/pm/state');
            assert(audCmd.indexOf('main out source select') >= 0, 'audio probe must collect main out source select');
            assert(Buffer.byteLength(sysCmd, 'utf8') < 1500, 'diagnostics system probe must stay < 1500 B: ' + Buffer.byteLength(sysCmd, 'utf8'));
            var rep = diagnostics.formatFullReport({
                version: '1.5.7-beta',
                state: 'active',
                output: 'earc',
                activePath: 'idle',
                mainOutSource: 12,
                mainOutSourceName: 'None',
                hdmiPassthrough: { state: 'armed-idle', reason: 'home-or-non-hdmi', loopbackActive: false, edidHooked: true, activePort: null },
                systemProbe: 'ok',
                audioProbe: 'ok'
            });
            assert(rep.indexOf('HDMI-IN: armed-idle (home-or-non-hdmi) | loopback=false | edid=true | port=none | mainOutSrc=12/None') >= 0,
                'formatFullReport must include compact HDMI-IN & mainOutSrc telemetry: ' + rep);

            // 2. waitHelperSync waits while hdmiPassthrough.state === "restoring" until "disabled" when disabling HDMI-IN with enabled=true
            var tmpStatus2 = path.join(os.tmpdir(), 'vab-test-hdmi-disable-' + process.pid + '-' + Date.now() + '.json');
            var savedCfg3 = configLib.normalize({ enabled: true, hdmiPassthrough: true, hdmiPassthroughEdid: true, routeHttpToMuse: false });
            var unitUp3 = true;
            var pollCount = 0;
            var fpDisabled = [
                true, 'cinema', 'spatial-ai', 'deep', 6, 0, false, true, false, 'auto-mch', 'bit-exact', 'full',
                60, true, 67108864, 5, true, false, false, true
            ].join('|').toLowerCase();
            var pl3 = pluginFactory({
                id: 'audio-bridge',
                dir: __dirname,
                statusPath: tmpStatus2,
                config: {
                    get: function () { return savedCfg3; },
                    set: function (v) { savedCfg3 = v; }
                },
                execute: function (cmd) {
                    if (cmd.indexOf('config.json.tmp') >= 0) {
                        // Helper initially flushes restoring:unloading-hdmi with new fingerprint, then finishes disabled 250ms later
                        fs.writeFileSync(tmpStatus2, JSON.stringify({
                            state: 'active', output: 'earc', configFingerprint: fpDisabled,
                            hdmiPassthrough: { enabled: false, state: 'restoring', reason: 'unloading-hdmi', loopbackActive: false, edidHooked: true }
                        }), 'utf8');
                        setTimeout(function () {
                            pollCount++;
                            try {
                                fs.writeFileSync(tmpStatus2, JSON.stringify({
                                    state: 'active', output: 'earc', configFingerprint: fpDisabled,
                                    hdmiPassthrough: { enabled: false, state: 'disabled', reason: 'off', loopbackActive: false, edidHooked: false }
                                }), 'utf8');
                            } catch (e) {}
                        }, 220);
                        return Promise.resolve({ stdout: 'OK\n', exit_code: 0 });
                    }
                    if (cmd.indexOf('UNIT=') >= 0 && cmd.indexOf('NATIVE=') >= 0) {
                        return Promise.resolve({ stdout: 'UNIT=' + (unitUp3 ? 'active' : 'inactive') + '\nNATIVE=inactive\n' + fs.readFileSync(tmpStatus2, 'utf8') + '\n', exit_code: 0 });
                    }
                    if (cmd.indexOf('PP_JSON_BEGIN') >= 0) {
                        return Promise.resolve({ stdout: 'PP_MOUNTED=0\nPP_JSON_BEGIN\n{"pp_allow_all_HTTP_apps":false}\nPP_JSON_END\n', exit_code: 0 });
                    }
                    if (cmd.indexOf('MOUNTED=') >= 0) {
                        return Promise.resolve({ stdout: 'MOUNTED=0\nSHA=' + wrtProfile.STOCK_RUNTIME_SHA256 + '\n', exit_code: 0 });
                    }
                    return Promise.resolve({ stdout: 'OK\n', exit_code: 0 });
                }
            });
            fs.writeFileSync(tmpStatus2, JSON.stringify({
                state: 'active', output: 'earc',
                hdmiPassthrough: { enabled: true, state: 'loopback-active', reason: 'hdmi4', loopbackActive: true, edidHooked: true, activePort: 4 }
            }), 'utf8');

            function postCfg3(body) {
                return new Promise(function (resolve, reject) {
                    var req = new EventEmitter();
                    req.method = 'POST';
                    var res = {
                        statusCode: 0, body: '', writableEnded: false,
                        writeHead: function (c) { res.statusCode = c; },
                        end: function (b) { res.body = String(b || ''); res.writableEnded = true; if (res.statusCode >= 400) reject(new Error(res.body)); else resolve(JSON.parse(res.body)); }
                    };
                    pl3.route(req, res, 'config');
                    req.emit('data', Buffer.from(JSON.stringify(body), 'utf8'));
                    req.emit('end');
                });
            }

            return pl3.start().then(function () {
                return postCfg3({ hdmiPassthrough: false });
            }).then(function (liveAfter) {
                assert(pollCount >= 1, 'waitHelperSync must wait for restoring -> disabled transition');
                assert.strictEqual(liveAfter.helper.hdmiPassthrough.state, 'disabled', 'POST /config must not return while hdmiPassthrough is still restoring');
                assert.strictEqual(liveAfter.helper.hdmiPassthrough.edidHooked, false);

                // 3. UI Last Stock Verify chip clarity: ACTIVE (patched) vs FAIL (vab_edid loaded) vs OK
                var html = ui.renderPage('1.5.7-beta');
                var scriptMatch = html.match(/<script>([\s\S]*?)<\/script>/);
                function runUiWithVerify(cfgPatch, lastVerify) {
                    var els = {};
                    function mkEl(id) {
                        if (!els[id]) els[id] = { id: id, value: '', textContent: '', title: '', checked: false, disabled: false, className: '', style: { display: '' }, addEventListener: function () {} };
                        return els[id];
                    }
                    var mockSt = {
                        version: '1.5.7-beta', running: true, unitState: 'active',
                        config: configLib.normalize(cfgPatch),
                        helper: { state: 'active', musePid: 1077, output: 'earc', hdmiPassthrough: { enabled: false, state: 'disabled', reason: 'off', edidHooked: false } },
                        lastVerify: lastVerify,
                        logs: []
                    };
                    var sb = {
                        document: { getElementById: mkEl, execCommand: function () { return true; } },
                        window: { location: { href: 'http://tv.local:8099/plugins/audio-bridge/s/test/api/ui' } },
                        fetch: function () { return Promise.resolve({ ok: true, status: 200, text: function () { return Promise.resolve(JSON.stringify(mockSt)); } }); },
                        setInterval: null, clearInterval: null, Promise: Promise
                    };
                    vm.runInNewContext(scriptMatch[1], sb);
                    return new Promise(function (resolve) { setTimeout(function () { resolve(els); }, 15); });
                }
                return runUiWithVerify({ enabled: true, hdmiPassthrough: false }, {
                    ok: false, musePid: 1077, firmwareDiskOk: true, allRxpStock: false, hdmiEdidHookLoaded: false,
                    failReason: 'muse-rxp-patched', source: 'verify-stock', timestamp: '2026-12-16T00:00:00Z'
                }).then(function (els1) {
                    assert.strictEqual(els1.stVerify.textContent, 'ACTIVE (patched) · edid=stock · pid 1077');
                    assert.strictEqual(els1.stVerify.className, 'chip ok');
                    return runUiWithVerify({ enabled: true, hdmiPassthrough: false }, {
                        ok: false, musePid: 1077, firmwareDiskOk: true, allRxpStock: false, hdmiEdidHookLoaded: true,
                        failReason: 'hdmi-edid-hook-loaded,muse-rxp-patched', source: 'verify-stock', timestamp: '2026-12-16T00:00:00Z'
                    });
                }).then(function (els2) {
                    assert.strictEqual(els2.stVerify.textContent, 'FAIL (vab_edid loaded) · verify-stock · pid 1077');
                    assert.strictEqual(els2.stVerify.className, 'chip err');
                    return runUiWithVerify({ enabled: false, hdmiPassthrough: false }, {
                        ok: true, musePid: 1077, firmwareDiskOk: true, allRxpStock: true, hdmiEdidHookLoaded: false,
                        failReason: '', source: 'restore-only', timestamp: '2026-12-16T00:00:00Z'
                    });
                }).then(function (els3) {
                    assert.strictEqual(els3.stVerify.textContent, 'OK · restore-only · pid 1077');
                    assert.strictEqual(els3.stVerify.className, 'chip ok');
                });
            }).then(function () {
                try { if (fs.existsSync(tmpStatus2)) fs.unlinkSync(tmpStatus2); } catch (e) {}
            }, function (err) {
                try { if (fs.existsSync(tmpStatus2)) fs.unlinkSync(tmpStatus2); } catch (e) {}
                throw err;
            });
        });
    });

    chain = chain.then(function () {
        return test('Rapid Cinema <-> Night switching: no volume ratchet, unengaged skip, compr inotify & UI coalescing', function () {
            // 1. Static checks for Program.cs cfgChanged sink scan, NativeAlsa.cs compr* inotify, and TvDspGuard.cs !plan.HasWork noop fix
            var progSrc = fs.readFileSync(path.join(__dirname, 'helper', 'Program.cs'), 'utf8');
            var alsaSrc = fs.readFileSync(path.join(__dirname, 'helper', 'NativeAlsa.cs'), 'utf8');
            var guardSrc = fs.readFileSync(path.join(__dirname, 'helper', 'TvDspGuard.cs'), 'utf8');
            assert(progSrc.indexOf('bool needFullSinkScan = cfgChanged ||') >= 0, 'Program.cs must force full sink scan on cfgChanged');
            assert(progSrc.indexOf('(cfgChanged && NativeAlsa.IsAvailable)') >= 0, 'Program.cs must refresh ALSA probe on cfgChanged');
            assert(progSrc.indexOf('nightAgcEverEngaged') >= 0, 'Program.cs must publish nightAgcEverEngaged in status.json');
            assert(alsaSrc.indexOf('inotify_add_watch') >= 0 && alsaSrc.indexOf('compr*') >= 0, 'NativeAlsa.cs must watch /dev/snd/compr* via inotify');
            assert(guardSrc.indexOf('!plan.HasWork ? " noop" : ""') >= 0, 'TvDspGuard.cs must log noop from !plan.HasWork, not Script.Length');

            // 2. buildNightVolumeGuardCommand(profile, minVol): backslash-free POSIX sh fast-skip when curVol <= minVol
            var cmdMin15 = helperLib.buildNightVolumeGuardCommand('full', 15);
            assert.strictEqual(cmdMin15.indexOf('\\'), -1, 'buildNightVolumeGuardCommand(full, 15) must be backslash-free');
            assert(cmdMin15.indexOf('--min-vol 15') >= 0, 'minVol flag missing');
            var shBin = fs.existsSync('/bin/sh') ? '/bin/sh' : 'C:\\Program Files\\Git\\bin\\sh.exe';
            if (fs.existsSync(shBin)) {
                var rSyn = childProcess.spawnSync(shBin, ['-n', '-c', cmdMin15], { encoding: 'utf8' });
                assert.strictEqual(rSyn.status, 0, 'buildNightVolumeGuardCommand(full, 15) failed sh -n: ' + rSyn.stderr);
                var rNoRaise = childProcess.spawnSync(shBin, ['-c',
                    'vconftool(){ echo "file/private/sound/feature/SpeakerSelection, value = 0 (Int32)"; }; ' +
                    'amixer(){ echo "  : values=15"; }; ' + cmdMin15], { encoding: 'utf8' });
                assert.strictEqual(rNoRaise.status, 0);
                var parsedNoRaise = helperLib.parseJsonLine(rNoRaise.stdout);
                assert(parsedNoRaise && parsedNoRaise.ok === true && parsedNoRaise.adjusted === false && parsedNoRaise.reason === 'not-raised' && parsedNoRaise.from === 15 && parsedNoRaise.minVol === 15,
                    'Unraised volume (15 <= 15) must short-circuit in shell without dotnet: ' + rNoRaise.stdout);
                var rRaised = childProcess.spawnSync(shBin, ['-c',
                    'vconftool(){ echo "file/private/sound/feature/SpeakerSelection, value = 0 (Int32)"; }; ' +
                    'amixer(){ echo "  : values=22"; }; ' + cmdMin15], { encoding: 'utf8' });
                assert.strictEqual(rRaised.status, 0);
                var parsedRaised = helperLib.parseJsonLine(rRaised.stdout);
                assert(parsedRaised && parsedRaised.reason !== 'not-raised',
                    'Raised volume (22 > 15) must proceed past shell check to dotnet helper: ' + rRaised.stdout);
            }

            // 3. End-to-end rapid Cinema <-> Night toggles in index.js (no ratchet when unraised, skip when AGC inactive, step down when raised)
            var tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), 'ab-ratchet-'));
            var statusFile = path.join(tmpDir, 'status.json');
            var cfg = configLib.normalize({ soundMode: 'cinema', nightStyle: 'deep', nightVolumeGuard: true });
            var tvVol = 20;
            var vgCmds = [];
            var nightAgcEngagedFlag = false;

            function writeMockStatus(overrides) {
                var fp = [
                    cfg.enabled ? 'true' : 'false',
                    cfg.soundMode, cfg.cinemaStyle, cfg.nightStyle,
                    Number(cfg.tvParityGainDb).toFixed(2), Number(cfg.dialogBoostDb).toFixed(2),
                    cfg.extraDialog ? 'true' : 'false', cfg.limiterEnabled ? 'true' : 'false',
                    cfg.nightMode ? 'true' : 'false', cfg.earcDspMode, cfg.outputMode, cfg.tvDspGuardMode,
                    String(cfg.fastRenderingMs), cfg.vodBufferTuning ? 'true' : 'false',
                    String(cfg.httpMaxRingBufferBytes), Number(cfg.httpBufferingTimeSec).toFixed(2),
                    cfg.ac3DialogBoost ? 'true' : 'false', cfg.eac3DialogBoost ? 'true' : 'false',
                    cfg.hdmiPassthrough ? 'true' : 'false', cfg.hdmiPassthroughEdid ? 'true' : 'false'
                ].join('|');
                var obj = {
                    state: 'active',
                    speakerSelection: 0,
                    speakerVolume: tvVol,
                    output: 'tv-speakers',
                    activePath: nightAgcEngagedFlag ? 'sw-mmpcmsink' : 'idle',
                    soundMode: cfg.soundMode,
                    tvDspGuardState: nightAgcEngagedFlag ? 'active' : 'standby',
                    nightAutoVolActive: nightAgcEngagedFlag && cfg.soundMode === 'night',
                    nightAgcEverEngaged: nightAgcEngagedFlag,
                    alsaAutoVol: (nightAgcEngagedFlag && cfg.soundMode === 'night') ? 1 : 0,
                    configFingerprint: fp,
                    updatedAtUtc: new Date(Date.now() - 60000).toISOString()
                };
                if (overrides) {
                    var ks = Object.keys(overrides);
                    for (var i = 0; i < ks.length; i++) obj[ks[i]] = overrides[ks[i]];
                }
                fs.writeFileSync(statusFile, JSON.stringify(obj), 'utf8');
            }

            var pl = pluginFactory({
                id: 'audio-bridge',
                dir: __dirname,
                statusPath: statusFile,
                config: { get: function () { return cfg; }, set: function (v) { cfg = v; } },
                execute: function (cmd) {
                    if (cmd.indexOf('--night-vol-guard') >= 0) {
                        vgCmds.push(cmd);
                        var mMin = /--min-vol (\d+)/.exec(cmd);
                        var floor = mMin ? parseInt(mMin[1], 10) : 0;
                        if (floor > 0 && tvVol <= floor) {
                            return Promise.resolve({ stdout: JSON.stringify({ ok: true, adjusted: false, from: tvVol, to: tvVol, delta: 0, profile: 'full', minVol: floor, reason: 'not-raised' }) + '\n', exit_code: 0 });
                        }
                        var nextVol = floor > 0 ? Math.max(floor, 10) : 10;
                        var prevV = tvVol;
                        tvVol = nextVol;
                        return Promise.resolve({ stdout: JSON.stringify({ ok: true, adjusted: true, from: prevV, to: nextVol, delta: nextVol - prevV, profile: 'full', reason: 'stepped-down' }) + '\n', exit_code: 0 });
                    }
                    if (cmd.indexOf('config.json.tmp') >= 0) {
                        var extra = cmd.indexOf('SPK_VOL=') >= 0 ? ('SPK_VOL=' + tvVol + '\n') : '';
                        writeMockStatus();
                        return Promise.resolve({ stdout: extra, exit_code: 0 });
                    }
                    if (cmd.indexOf('PP_MOUNTED=') >= 0) return Promise.resolve({ stdout: 'PP_MOUNTED=1\nPP_JSON_BEGIN\n{"pp_allow_all_HTTP_apps":false}\nPP_JSON_END\n', exit_code: 0 });
                    if (cmd.indexOf('MOUNTED=') >= 0) return Promise.resolve({ stdout: 'MOUNTED=0\nSHA=' + wrtProfile.STOCK_RUNTIME_SHA256 + '\n', exit_code: 0 });
                    return Promise.resolve({ stdout: 'UNIT=active\nNATIVE=inactive\n{"state":"active"}\n', exit_code: 0 });
                }
            });

            writeMockStatus();
            return pl.start().then(function () {
                // 3a. Idle (nightAgcEverEngaged=false): rapid Cinema -> Night -> Cinema must skip --night-vol-guard completely (0 calls, vol stays 20)
                vgCmds = [];
                return pl.cardSelect('preset.night').then(function () { return pl.cardSelect('preset.cinema'); });
            }).then(function () {
                assert.strictEqual(vgCmds.length, 0, 'Unengaged Night AGC must skip --night-vol-guard FIFO completely');
                assert.strictEqual(tvVol, 20, 'Volume must stay 20 when Night AGC never engaged');
                assert.strictEqual(pl.status().lastNightVolumeGuard.reason, 'night-agc-inactive');

                // 3b. Active playback (nightAgcEverEngaged=true) with NO volume increase: 3 rapid Cinema <-> Night toggles keep tvVol == 20!
                nightAgcEngagedFlag = true;
                vgCmds = [];
                return pl.cardSelect('preset.night')
                    .then(function () { return pl.cardSelect('preset.cinema'); })
                    .then(function () { return pl.cardSelect('preset.night'); })
                    .then(function () { return pl.cardSelect('preset.cinema'); })
                    .then(function () { return pl.cardSelect('preset.night'); })
                    .then(function () { return pl.cardSelect('preset.cinema'); });
            }).then(function () {
                assert.strictEqual(tvVol, 20, '3 rapid Cinema <-> Night toggles without raising volume must NEVER drop volume (got ' + tvVol + ')');
                assert.strictEqual(vgCmds.length, 3);
                assert(vgCmds.every(function (c) { return c.indexOf('--min-vol 20') >= 0; }), 'Every exit must carry --min-vol 20 floor');

                // 3c. User starts at vol 10 -> enters Night -> raises volume to 20 -> exits Night -> Cinema: MUST step down 20 -> 10!
                tvVol = 10;
                vgCmds = [];
                return pl.cardSelect('preset.night').then(function () {
                    tvVol = 20; // user raised volume during Night!
                    writeMockStatus();
                    return pl.cardSelect('preset.cinema');
                });
            }).then(function () {
                assert.strictEqual(tvVol, 10, 'Exiting Night after raising 10 -> 20 must step volume safely back down to 10');
                assert(vgCmds.length === 1 && vgCmds[0].indexOf('--min-vol 10') >= 0, 'Must pass --min-vol 10');
                return pl.stop();
            }).then(function () {
                // 4. ui.js rapid preset click coalescing (latest-wins while POST /config is in-flight)
                var htmlU = ui.renderPage('1.5.7-beta');
                var scriptU = htmlU.match(/<script>([\s\S]*?)<\/script>/)[1];
                var elsU = {}, listenersU = {};
                function mkElU(id) {
                    if (!elsU[id]) elsU[id] = { id: id, value: '', textContent: '', title: '', checked: false, disabled: false, className: '', style: { display: '' }, addEventListener: function (ev, fn) { listenersU[id + ':' + ev] = fn; } };
                    return elsU[id];
                }
                var postedModes = [];
                var resolvers = [];
                var baseStatus = { version: '1.5.7-beta', running: true, unitState: 'active', config: configLib.normalize({ soundMode: 'cinema' }), helper: { state: 'active', output: 'tv-speakers' }, logs: [] };
                var sbU = {
                    document: { getElementById: mkElU, execCommand: function () { return true; } },
                    window: { location: { href: 'http://tv.local:8099/plugins/audio-bridge/s/test/api/ui' } },
                    fetch: function (url, opts) {
                        if (url === 'config' && opts && opts.body) {
                            var parsedBody = JSON.parse(opts.body);
                            postedModes.push(parsedBody.soundMode);
                            return new Promise(function (resolve) {
                                resolvers.push(function () {
                                    var respSt = Object.assign({}, baseStatus, { config: configLib.normalize({ soundMode: parsedBody.soundMode }) });
                                    resolve({ ok: true, status: 200, text: function () { return Promise.resolve(JSON.stringify(respSt)); } });
                                });
                            });
                        }
                        return Promise.resolve({ ok: true, status: 200, text: function () { return Promise.resolve(JSON.stringify(baseStatus)); } });
                    },
                    setInterval: null, clearInterval: null, Promise: Promise
                };
                vm.runInNewContext(scriptU, sbU);
                return new Promise(function (resolve) { setTimeout(resolve, 15); }).then(function () {
                    // Rapidly click Night -> Cinema -> Night -> Cinema while first POST is still in-flight!
                    listenersU['btnPresetNight:click']();
                    listenersU['btnPresetCinema:click']();
                    listenersU['btnPresetNight:click']();
                    listenersU['btnPresetCinema:click']();
                    assert.strictEqual(postedModes.length, 1, 'Only first click should be in-flight immediately');
                    assert.strictEqual(postedModes[0], 'night');
                    assert.strictEqual(elsU.btnPresetCinema.className, 'preset-btn active', 'Latest clicked button must highlight immediately');
                    resolvers.shift()();
                    return new Promise(function (resolve) { setTimeout(resolve, 15); });
                }).then(function () {
                    assert.strictEqual(postedModes.length, 2, 'Queued intermediate clicks must coalesce into a single latest POST');
                    assert.strictEqual(postedModes[1], 'cinema', 'Coalesced POST must apply latest clicked mode (cinema)');
                    resolvers.shift()();
                    return new Promise(function (resolve) { setTimeout(resolve, 15); });
                });
            }).then(function () {
                try { fs.rmSync(tmpDir, { recursive: true, force: true }); } catch (e) {}
            }, function (err) {
                try { fs.rmSync(tmpDir, { recursive: true, force: true }); } catch (e) {}
                throw err;
            });
        });
    });

    chain = chain.then(function () {
        return test('v1.5.7-beta: hdmi-earc-loopback activePath UI/Card/Diagnostics & foreground vconf probe', function () {
            var diagnostics = require('./diagnostics.js');
            // 1. diagnostics.js audio probe collects foreground appid + eden/show_status within 1500 B budget
            var sysCmd = diagnostics.buildSystemProbeCommand();
            var audCmd = diagnostics.buildAudioProbeCommand();
            assert(Buffer.byteLength(sysCmd, 'utf8') < 1500, 'buildSystemProbeCommand must stay < 1500 B (got ' + Buffer.byteLength(sysCmd, 'utf8') + ')');
            assert(Buffer.byteLength(audCmd, 'utf8') < 1500, 'buildAudioProbeCommand must stay < 1500 B (got ' + Buffer.byteLength(audCmd, 'utf8') + ')');
            assert(audCmd.indexOf('memory/appfw/current_fullscreen_appid') >= 0, 'audio probe must query memory/appfw/current_fullscreen_appid');
            assert(audCmd.indexOf('memory/appfw/current_partial_appid') >= 0, 'audio probe must query memory/appfw/current_partial_appid');
            assert(audCmd.indexOf('memory/eden/show_status') >= 0, 'audio probe must query memory/eden/show_status');

            var rep = diagnostics.formatFullReport({
                version: '1.5.7-beta',
                state: 'active',
                output: 'earc',
                activePath: 'hdmi-earc-loopback',
                mainOutSource: 8,
                mainOutSourceName: 'HDMI',
                hdmiPassthrough: { state: 'loopback-active', reason: 'hdmi4', loopbackActive: true, edidHooked: true, activePort: 4 },
                systemProbe: 'ok',
                audioProbe: 'ok'
            });
            assert(rep.indexOf('Path: hdmi-earc-loopback') >= 0, 'diagnostics report must surface Path: hdmi-earc-loopback');
            assert(rep.indexOf('HDMI-IN: loopback-active (hdmi4) | loopback=true | edid=true | port=4 | mainOutSrc=8/HDMI') >= 0, 'diagnostics HDMI-IN header mismatch');

            // 2. index.js card() + status() when activePath === 'hdmi-earc-loopback'
            var tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), 'vab-v157-'));
            var stPath = path.join(tmpDir, 'status.json');
            var savedCfg = configLib.normalize({ enabled: true, hdmiPassthrough: true, hdmiPassthroughEdid: true, soundMode: 'cinema' });
            fs.writeFileSync(stPath, JSON.stringify({
                state: 'active',
                output: 'earc',
                activePath: 'hdmi-earc-loopback',
                passThrough: 'off',
                dec0Codec: 'PCM',
                updatedAtUtc: new Date().toISOString(),
                hdmiPassthrough: { enabled: true, state: 'loopback-active', reason: 'hdmi4', loopbackActive: true, edidHooked: true, activePort: 4, pmState: 1 }
            }), 'utf8');
            var pl = pluginFactory({
                id: 'audio-bridge',
                dir: __dirname,
                statusPath: stPath,
                config: { get: function () { return savedCfg; }, set: function (v) { savedCfg = v; } }
            });
            var st = pl.status();
            var c1 = pl.card();
            assert.strictEqual(st.version, '1.5.10-beta');
            assert.strictEqual(st.activePath, 'hdmi-earc-loopback');
            assert.strictEqual(c1.note, 'eARC · HDMI-IN', 'Control Center card must show eARC · HDMI-IN during HDMI loopback, got ' + c1.note);

            // HDMI-only mode (enabled=false, hdmiPassthrough=true)
            savedCfg = configLib.normalize({ enabled: false, hdmiPassthrough: true, hdmiPassthroughEdid: true });
            var c2 = pl.card();
            assert.strictEqual(c2.note, 'HDMI-IN Only');
            assert.strictEqual(c2.rows[0].value, 'HDMI 4 eARC');

            // 3. ui.js renders Path & DSP for hdmi-earc-loopback + home-screen & standby(pm=4) chips
            var html = ui.renderPage('1.5.7-beta');
            var script = html.match(/<script>([\s\S]*?)<\/script>/)[1];
            var els = {};
            function mkEl(id) {
                if (!els[id]) els[id] = { id: id, value: '', textContent: '', title: '', checked: false, disabled: false, className: '', style: { display: '' }, addEventListener: function () {} };
                return els[id];
            }
            var statusPayload = {
                version: '1.5.7-beta',
                running: true,
                unitState: 'active',
                config: configLib.normalize({ enabled: true, hdmiPassthrough: true, hdmiPassthroughEdid: true, soundMode: 'cinema' }),
                helper: {
                    state: 'active',
                    output: 'earc',
                    activePath: 'hdmi-earc-loopback',
                    dec0Codec: 'PCM',
                    dec0Channels: 2,
                    hdmiPassthrough: { enabled: true, state: 'loopback-active', reason: 'hdmi4', loopbackActive: true, edidHooked: true, activePort: 4, pmState: 1 }
                },
                logs: []
            };
            var sb = {
                document: { getElementById: mkEl, execCommand: function () { return true; } },
                window: { location: { href: 'http://tv.local:8099/plugins/audio-bridge/s/test/api/ui' } },
                fetch: function () { return Promise.resolve({ ok: true, status: 200, text: function () { return Promise.resolve(JSON.stringify(statusPayload)); } }); },
                setInterval: function (fn) { sb._poll = fn; return 1; },
                clearInterval: function () {},
                Promise: Promise
            };
            vm.runInNewContext(script, sb);
            return new Promise(function (resolve) { setTimeout(resolve, 15); }).then(function () {
                assert.strictEqual(els.stPath.textContent, 'HDMI-IN → eARC Loopback · HDMI 4', 'UI stPath mismatch: ' + els.stPath.textContent);
                assert.strictEqual(els.stDsp.textContent, 'HDMI-IN → eARC Loopback (Bitstream)', 'UI stDsp mismatch: ' + els.stDsp.textContent);
                assert.strictEqual(els.stHdmiPt.textContent, 'loopback-active (HDMI 4) · EDID hooked');

                // Transition to Home Screen release -> armed-idle (home-screen)
                statusPayload = Object.assign({}, statusPayload, {
                    helper: {
                        state: 'active',
                        output: 'earc',
                        activePath: 'idle',
                        hdmiPassthrough: { enabled: true, state: 'armed-idle', reason: 'home-screen', loopbackActive: false, edidHooked: true, activePort: null, pmState: 1 }
                    }
                });
                sb._poll();
                return new Promise(function (resolve) { setTimeout(resolve, 15); });
            }).then(function () {
                assert.strictEqual(els.stPath.textContent, 'Idle');
                assert.strictEqual(els.stHdmiPt.textContent, 'armed-idle (home-screen) · EDID hooked');

                // Transition to Standby pm=4 -> standby-wait (standby(pm=4)) with loopback=false
                statusPayload = Object.assign({}, statusPayload, {
                    helper: {
                        state: 'active',
                        output: 'earc',
                        activePath: 'idle',
                        hdmiPassthrough: { enabled: true, state: 'standby-wait', reason: 'standby(pm=4)', loopbackActive: false, edidHooked: true, activePort: null, pmState: 4 }
                    }
                });
                sb._poll();
                return new Promise(function (resolve) { setTimeout(resolve, 15); });
            }).then(function () {
                assert.strictEqual(els.stHdmiPt.textContent, 'standby-wait (standby(pm=4)) · EDID hooked');
                try { fs.rmSync(tmpDir, { recursive: true, force: true }); } catch (e) {}
            }, function (err) {
                try { fs.rmSync(tmpDir, { recursive: true, force: true }); } catch (e) {}
                throw err;
            });
        });
    });

    chain = chain.then(function () {
        return test('HW 3D Spatial Audio (V2b/V14/V3): config fail-closed defaults, UI badges/controls & diagnostics report', function () {
            var configLib = require('./config.js');
            var diagnostics = require('./diagnostics.js');
            var ui = require('./ui.js');
            var def = configLib.normalize({});
        assert.strictEqual(def.hwSpatialMode, 'off', 'hwSpatialMode must default to off');
        assert.strictEqual(def.hwSpatialAutoFallback, true, 'hwSpatialAutoFallback must default to true');
        assert.strictEqual(def.hwAudioDelayMs, 0, 'hwAudioDelayMs must default to 0');

        var c1 = configLib.normalize({ hwSpatialMode: 'v2b-atmos', hwSpatialAutoFallback: false, hwAudioDelayMs: 999 });
        assert.strictEqual(c1.hwSpatialMode, 'v2b-atmos');
        assert.strictEqual(c1.hwSpatialAutoFallback, false);
        assert.strictEqual(c1.hwAudioDelayMs, 150, 'hwAudioDelayMs must clamp to +150');

        var cAlias = configLib.normalize({ hwSpatialMode: 'v2b-ms12' });
        assert.strictEqual(cAlias.hwSpatialMode, 'v2b-atmos', 'v2b-ms12 alias must normalize to v2b-atmos');

        var c2 = configLib.normalize({ hwSpatialMode: 'invalid-mode', hwAudioDelayMs: -500 });
        assert.strictEqual(c2.hwSpatialMode, 'off', 'invalid hwSpatialMode must fail closed to off');
        assert.strictEqual(c2.hwAudioDelayMs, -150, 'hwAudioDelayMs must clamp to -150');

        var c3 = configLib.normalize({ hwSpatialMode: 'v14-hbr' });
        assert.strictEqual(c3.hwSpatialMode, 'v14-hbr');
        var c4 = configLib.normalize({ hwSpatialMode: 'v14-pcm512' });
        assert.strictEqual(c4.hwSpatialMode, 'v14-pcm512');

        // Diagnostics report includes HW-Spatial telemetry when present
        var rep = diagnostics.formatFullReport({
            version: '1.5.7-beta',
            state: 'active',
            output: 'tv-speakers',
            activePath: 'hw-mmaudiosink',
            spatialBridge: { mode: 'v2b-atmos', state: 'active-v2b', codec: 'truehd-atmos', atmosPresent: true, framesSent: 42, underruns: 0, alsaDiscoveryOk: true, moduleLoaded: true },
            systemProbe: 'armv7l',
            audioProbe: 'ok'
        });
        assert(rep.indexOf('HW-Spatial: mode=v2b-atmos | state=active-v2b | codec=truehd-atmos | atmos=true | frames=42') >= 0,
            'formatFullReport missing HW-Spatial line: ' + rep);

        // UI renders HW 3D Spatial section and updates status badge across modes
        var html = ui.renderPage('1.5.7-beta');
        assert(html.indexOf('cfgHwSpatialMode') >= 0 && html.indexOf('cfgHwDelay') >= 0 && html.indexOf('cfgHwSpatialFallback') >= 0 && html.indexOf('stHwSpatial') >= 0,
            'ui.js missing HW 3D Spatial Audio controls');
        var m = html.match(/<script>([\s\S]*?)<\/script>/);
        assert(m && m[1], 'ui.js missing inline script');
        var els = {};
        function mkEl(id) {
            if (!els[id]) els[id] = { id: id, textContent: '', value: '', checked: false, disabled: false, className: '', style: {}, listeners: {}, addEventListener: function (ev, fn) { this.listeners[ev] = fn; } };
            return els[id];
        }
        var statusPayload = {
            unitState: 'active',
            config: configLib.normalize({ hwSpatialMode: 'v2b-atmos', hwAudioDelayMs: -25 }),
            helper: {
                state: 'active',
                output: 'tv-speakers',
                spatialBridge: { enabled: true, mode: 'v2b-atmos', state: 'active-v2b', codec: 'truehd-atmos', atmosPresent: true, framesSent: 16, underruns: 0 }
            },
            logs: []
        };
        var sb = {
            document: { getElementById: mkEl, execCommand: function () { return true; } },
            window: { location: { href: 'http://tv.local:8099/plugins/audio-bridge/s/test/api/ui' } },
            fetch: function () { return Promise.resolve({ ok: true, status: 200, text: function () { return Promise.resolve(JSON.stringify(statusPayload)); } }); },
            setInterval: function (fn) { sb._poll = fn; return 1; },
            clearInterval: function () {},
            Promise: Promise
        };
        vm.runInNewContext(m[1], sb);
        return new Promise(function (resolve) { setTimeout(resolve, 15); }).then(function () {
            assert.strictEqual(els.cfgHwSpatialMode.value, 'v2b-atmos');
            assert.strictEqual(els.cfgHwDelay.value, '-25');
            assert(els.stHwSpatial.textContent.indexOf('MS12_MAT Atmos Active') >= 0 && els.stHwSpatial.className === 'chip ok',
                'UI stHwSpatial V2b badge mismatch: ' + els.stHwSpatial.textContent);

            statusPayload = Object.assign({}, statusPayload, {
                helper: { state: 'active', output: 'earc', spatialBridge: { enabled: true, mode: 'v14-hbr', state: 'active-v14-hbr', codec: 'dtshd-hbr', framesSent: 9 } }
            });
            sb._poll();
            return new Promise(function (resolve) { setTimeout(resolve, 15); });
        }).then(function () {
            assert(els.stHwSpatial.textContent.indexOf('eARC HBR Locked (dtshd-hbr)') >= 0 && els.stHwSpatial.className === 'chip ok',
                'UI stHwSpatial V14 badge mismatch: ' + els.stHwSpatial.textContent);

            statusPayload = Object.assign({}, statusPayload, {
                helper: { state: 'active', output: 'tv-speakers', spatialBridge: { enabled: true, mode: 'v2b-atmos', state: 'fallback', failClosedReason: 'truehd-sr-96000-fallback-mmpcmsink' } }
            });
            sb._poll();
            return new Promise(function (resolve) { setTimeout(resolve, 15); });
        }).then(function () {
            assert(els.stHwSpatial.textContent.indexOf('Fail-Closed Fallback') >= 0 && els.stHwSpatial.className === 'chip err',
                'UI stHwSpatial fallback badge mismatch: ' + els.stHwSpatial.textContent);

            statusPayload = Object.assign({}, statusPayload, {
                helper: { state: 'active', output: 'tv-speakers', spatialBridge: { enabled: true, mode: 'v14-hbr', state: 'fallback-no-earc', failClosedReason: 'earc-not-ready-state-0' } }
            });
            sb._poll();
            return new Promise(function (resolve) { setTimeout(resolve, 15); });
        }).then(function () {
            assert(els.stHwSpatial.textContent.indexOf('No eARC') >= 0 && els.stHwSpatial.className === 'chip warn',
                'UI stHwSpatial fallback-no-earc badge mismatch: ' + els.stHwSpatial.textContent);

            statusPayload = Object.assign({}, statusPayload, {
                helper: { state: 'active', output: 'tv-speakers', spatialBridge: { enabled: true, mode: 'v2b-atmos', state: 'paused-v2b' } }
            });
            sb._poll();
            return new Promise(function (resolve) { setTimeout(resolve, 15); });
        }).then(function () {
            assert(els.stHwSpatial.textContent.indexOf('Paused') >= 0 && els.stHwSpatial.className === 'chip warn',
                'UI stHwSpatial paused-v2b badge mismatch: ' + els.stHwSpatial.textContent);
        });
        });
    });

    chain = chain.then(function () {
        return test('Issue #4: 2024 S85D (T-PTMDAKUC-0090) Tier-2 Compact single-page HDR --discover-check & pp-whitelist', function () {
            var trampSrc = fs.readFileSync(path.join(__dirname, 'helper', 'Trampoline.cs'), 'utf8');
            var semSrc = fs.readFileSync(path.join(__dirname, 'helper', 'SemanticPatcher.cs'), 'utf8');
            assert(trampSrc.indexOf('COMPACT_HDR_LEN') >= 0 && trampSrc.indexOf('COMPACT_REGION_LEN') >= 0,
                'Trampoline.cs must define Tier-2 COMPACT_HDR_LEN / COMPACT_REGION_LEN');
            assert(semSrc.indexOf('EncodeThumb2AddWImm12') >= 0,
                'SemanticPatcher.cs must define EncodeThumb2AddWImm12');

            var s85dBins = [
                'E:\\tmp\\s85d_issue4\\extracted\\usr\\lib\\libmmfplayer.so.0.0.0',
                'E:\\tmp\\s85d_issue4\\extracted\\usr\\lib\\gstreamer-1.0\\libgstffmpeg.so',
                'E:\\tmp\\s85d_issue4\\extracted\\usr\\lib\\gstreamer-1.0\\libgstmmpcmsink.so'
            ];
            if (s85dBins.every(function (p) { return fs.existsSync(p); })) {
                var dotnet = pack.resolveDotnetExe();
                var dll = ensureDevCliDll();
                var r = childProcess.spawnSync(dotnet, ['--roll-forward', 'Major', dll, '--discover-check'].concat(s85dBins), { encoding: 'utf8' });
                assert.strictEqual(r.status, 0, 'S85D --discover-check failed: ' + r.stdout + '\n' + r.stderr);
                var d85 = JSON.parse(r.stdout);
                assert.strictEqual(d85.ok, true);
                assert.strictEqual(d85.firmwareId, 'semantic-a9aaaf97');
                assert.strictEqual(d85.discoveryMode, 'semantic-dynamic');
                assert.strictEqual(d85.regionStart, '0x139440');
                assert.strictEqual(d85.hdrOffset, '0x139600');
                assert.strictEqual(d85.hdrLength, 1184);
                assert.strictEqual(d85.probeOffset, '0x139c1c');
                assert.strictEqual(d85.regionLength, 2374);
                assert.strictEqual(d85.patchCount, 37);
                assert.strictEqual(d85.degradedOptional.length, 0);
                assert.strictEqual(d85.mmpcmCaveOffset, '0xbd78');
                assert.strictEqual(d85.mmpcmCaveLength, 76);
                assert.strictEqual(d85.swChannelsStackOffset, '0x24');
            }

            var s85dPp = 'E:\\tmp\\s85d_issue4\\extracted\\etc\\multimedia\\models\\plusplayer_whitelist_conf.ini';
            if (fs.existsSync(s85dPp)) {
                assert(ppWhitelist.WHITELIST_CANDIDATE_PATHS.indexOf('/etc/multimedia/models/plusplayer_whitelist_conf.ini') >= 0);
                var tr = ppWhitelist.tryTransformWhitelistJson(fs.readFileSync(s85dPp, 'utf8'));
                assert.strictEqual(tr.supported, true);
                assert.strictEqual(tr.originalAllowHttp, true);
                assert(tr.source.indexOf('"pp_allow_all_HTTP_apps": false') >= 0);
            }

            var mpSrc = fs.readFileSync(path.join(__dirname, 'helper', 'MusePatcher.cs'), 'utf8');
            var progSrc = fs.readFileSync(path.join(__dirname, 'helper', 'Program.cs'), 'utf8');
            assert(mpSrc.indexOf('TryReconstructPlanFromApplied') >= 0 && mpSrc.indexOf('if (fwPlan == null) return false;') >= 0,
                'MusePatcher.UpdateLiveHdr / WriteHdrSeqlock must never fall back to fwPlan == null');
            assert((progSrc.match(/deviceCaps\.Fingerprint\s*=\s*deviceCaps\.BuildFingerprintSummary\(\);/g) || []).length >= 2,
                'Program.cs must refresh deviceCaps.Fingerprint on both OtaBlocked -> tv-dsp-only transitions');

            var diagLib = require('./diagnostics.js');
            var diagRep = diagLib.formatFullReport({
                version: '1.5.10-beta',
                fingerprint: 'arch=armv7l;muse=armv7l;mode=tv-dsp-only',
                state: 'tv-dsp-only',
                output: 'optical',
                activePath: 'hw-mmaudiosink',
                firmwareProfile: 'semantic-a9aaaf97',
                message: 'semantic-mismatch:mmf-rxp-cave-not-found',
                systemProbe: 'armv7l',
                audioProbe: 'ok'
            });
            assert(diagRep.indexOf('Firmware: semantic-a9aaaf97 | Detail: semantic-mismatch:mmf-rxp-cave-not-found') >= 0,
                'diagnostics.formatFullReport must surface Firmware and Detail line: ' + diagRep);
        });
    });

    chain.then(function () {
        console.log('\nTEST SUMMARY: ' + passed + ' passed, ' + failed + ' failed');
        process.exit(failed > 0 ? 1 : 0);
    });
}

runAll();
