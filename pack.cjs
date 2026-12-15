'use strict';

var fs = require('fs');
var os = require('os');
var path = require('path');
var zlib = require('zlib');
var crypto = require('crypto');
var vm = require('vm');
var childProcess = require('child_process');

var pluginHostPath = process.env.VETRO_PLUGIN_HOST || 'e:/VETRO/app/service/plugin-host.js';
var pluginHost = null;
try {
    pluginHost = require(pluginHostPath);
} catch (e) {
    pluginHost = null;
}

var PLUGIN_FILES = [
    'index.js',
    'config.js',
    'helper-manager.js',
    'pp-whitelist.js',
    'wrt-profile.js',
    'diagnostics.js',
    'ui.js',
    'audio-bridge.dll.gz.b64'
];

function resolveDotnetExe() {
    if (process.env.DOTNET_EXE) return process.env.DOTNET_EXE;
    var homeDotnet = path.join(os.homedir(), '.dotnet', process.platform === 'win32' ? 'dotnet.exe' : 'dotnet');
    if (fs.existsSync(homeDotnet)) return homeDotnet;
    return 'dotnet';
}

function buildHelper(rootDir) {
    var csproj = path.join(rootDir, 'helper', 'AudioBridge.csproj');
    var res = childProcess.spawnSync(resolveDotnetExe(), ['build', csproj, '-c', 'Release', '--nologo'], {
        cwd: rootDir,
        encoding: 'utf8'
    });
    if (res.status !== 0) {
        throw new Error('dotnet build failed:\n' + (res.stdout || '') + '\n' + (res.stderr || ''));
    }
    var dllPath = path.join(rootDir, 'helper', 'bin', 'Release', 'netcoreapp3.1', 'audio-bridge.dll');
    var dllBuf = fs.readFileSync(dllPath);
    var gzBuf = zlib.gzipSync(dllBuf, { level: 9 });
    var b64 = gzBuf.toString('base64') + '\n';
    fs.writeFileSync(path.join(rootDir, 'audio-bridge.dll.gz.b64'), b64, 'utf8');
    return {
        dllPath: dllPath,
        dllBytes: dllBuf.length,
        gzBytes: gzBuf.length,
        b64Bytes: Buffer.byteLength(b64, 'utf8')
    };
}

// [CM1]: 100% ES5 & CSP-safe LF normalization + comment/indentation compaction for .vplugin bundle.
// Preserves all string literals (including multiline continuations), regex literals (including after if/while/for/with),
// dot-property keywords (e.g. obj.in / 2), and line breaks (zero ASI risk), validating via vm.Script.
var REGEX_PREV_KEYWORDS = {
    'return': 1, 'case': 1, 'throw': 1, 'typeof': 1, 'void': 1,
    'delete': 1, 'in': 1, 'instanceof': 1, 'new': 1, 'else': 1, 'do': 1
};
var COND_PAREN_KEYWORDS = {
    'if': 1, 'while': 1, 'for': 1, 'with': 1
};

function canStartRegex(prevKind, prevWord) {
    if (prevKind === 'none' || prevKind === 'punct') return true;
    if (prevKind === 'word' && REGEX_PREV_KEYWORDS[prevWord]) return true;
    return false;
}

function isIdentStart(ch) {
    return (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || ch === '_' || ch === '$';
}

function isIdentPart(ch) {
    return isIdentStart(ch) || (ch >= '0' && ch <= '9');
}

function compactJsForBundle(source, filename) {
    var src = String(source || '').replace(/\r\n/g, '\n').replace(/\r/g, '\n');
    var out = '';
    var i = 0;
    var n = src.length;
    var prevKind = 'none'; // 'none' | 'punct' | 'word' | 'value'
    var prevWord = '';
    var prevWasDot = false;
    var parenStack = [];
    var curLine = 0;
    var protectedLines = Object.create(null);

    while (i < n) {
        var ch = src[i];
        var next = i + 1 < n ? src[i + 1] : '';

        // String literal ('...' or "...") — preserve verbatim, protect any continuation lines from trimming
        if (ch === "'" || ch === '"') {
            var q = ch;
            var sStart = i++;
            while (i < n) {
                var sc = src[i++];
                if (sc === '\\') {
                    if (i < n) {
                        if (src[i] === '\n') {
                            protectedLines[curLine] = true;
                            curLine++;
                            protectedLines[curLine] = true;
                        }
                        i++;
                    }
                } else if (sc === q) {
                    break;
                } else if (sc === '\n') {
                    protectedLines[curLine] = true;
                    curLine++;
                    protectedLines[curLine] = true;
                }
            }
            out += src.slice(sStart, i);
            prevKind = 'value';
            prevWord = '';
            prevWasDot = false;
            continue;
        }

        // Single-line comment // ...
        if (ch === '/' && next === '/') {
            i += 2;
            while (i < n && src[i] !== '\n') i++;
            continue;
        }

        // Block comment /* ... */ (preserve a newline if multiline, else space to keep tokens separated)
        if (ch === '/' && next === '*') {
            i += 2;
            var hasNl = false;
            while (i < n) {
                if (src[i] === '\n') hasNl = true;
                if (src[i] === '*' && i + 1 < n && src[i + 1] === '/') {
                    i += 2;
                    break;
                }
                i++;
            }
            if (hasNl) {
                out += '\n';
                curLine++;
            } else {
                out += ' ';
            }
            continue;
        }

        // Regex literal /.../flags — preserve verbatim
        if (ch === '/' && canStartRegex(prevKind, prevWord)) {
            var rStart = i++;
            var inClass = false;
            while (i < n) {
                var rc = src[i++];
                if (rc === '\\') {
                    if (i < n) i++;
                } else if (rc === '[') {
                    inClass = true;
                } else if (rc === ']') {
                    inClass = false;
                } else if (rc === '/' && !inClass) {
                    break;
                } else if (rc === '\n') {
                    curLine++;
                    break;
                }
            }
            while (i < n && ((src[i] >= 'a' && src[i] <= 'z') || (src[i] >= 'A' && src[i] <= 'Z'))) i++;
            out += src.slice(rStart, i);
            prevKind = 'value';
            prevWord = '';
            prevWasDot = false;
            continue;
        }

        // Identifier / keyword (dot-accessed property names like obj.in are values, never keywords)
        if (isIdentStart(ch)) {
            var wStart = i++;
            while (i < n && isIdentPart(src[i])) i++;
            var word = src.slice(wStart, i);
            out += word;
            if (prevWasDot) {
                prevKind = 'value';
                prevWord = '';
            } else {
                prevKind = 'word';
                prevWord = word;
            }
            prevWasDot = false;
            continue;
        }

        // Number
        if (ch >= '0' && ch <= '9') {
            var nStart = i++;
            while (i < n && (isIdentPart(src[i]) || src[i] === '.')) i++;
            out += src.slice(nStart, i);
            prevKind = 'value';
            prevWord = '';
            prevWasDot = false;
            continue;
        }

        // Whitespace
        if (ch === ' ' || ch === '\t' || ch === '\n' || ch === '\f' || ch === '\v') {
            out += ch;
            if (ch === '\n') curLine++;
            i++;
            continue;
        }

        // Track condition parentheses: if (...), while (...), for (...), with (...) can be followed by a regex literal
        if (ch === '(') {
            parenStack.push(prevKind === 'word' && Boolean(COND_PAREN_KEYWORDS[prevWord]));
            out += ch;
            prevKind = 'punct';
            prevWord = '';
            prevWasDot = false;
            i++;
            continue;
        }
        if (ch === ')') {
            var wasCondParen = parenStack.length > 0 ? parenStack.pop() : false;
            out += ch;
            prevKind = wasCondParen ? 'punct' : 'value';
            prevWord = '';
            prevWasDot = false;
            i++;
            continue;
        }
        if (ch === ']' || ch === '}') {
            out += ch;
            prevKind = ch === '}' ? 'punct' : 'value';
            prevWord = '';
            prevWasDot = false;
            i++;
            continue;
        }
        if ((ch === '+' && next === '+') || (ch === '-' && next === '-')) {
            out += ch + next;
            prevKind = 'value';
            prevWord = '';
            prevWasDot = false;
            i += 2;
            continue;
        }

        // All other punctuation / operators
        out += ch;
        prevKind = 'punct';
        prevWord = '';
        prevWasDot = (ch === '.');
        i++;
    }

    // Strip leading/trailing indentation and blank lines outside multiline strings while preserving newlines (ASI-safe)
    var lines = out.split('\n');
    var kept = [];
    for (var li = 0; li < lines.length; li++) {
        if (protectedLines[li]) {
            kept.push(lines[li]);
        } else {
            var trimmed = lines[li].replace(/^[ \t]+|[ \t]+$/g, '');
            if (trimmed.length > 0) kept.push(trimmed);
        }
    }
    var compacted = kept.join('\n') + '\n';

    // Validate compacted ES5 syntax immediately
    new vm.Script(compacted, { filename: filename || 'bundle.js' });
    return compacted;
}

function buildBundle(rootDir, opts) {
    var dir = rootDir || __dirname;
    opts = opts || {};
    var helperInfo = opts.skipBuild ? null : buildHelper(dir);

    var manifest = JSON.parse(fs.readFileSync(path.join(dir, 'manifest.json'), 'utf8'));
    var files = {};
    var totalBytes = 0;

    for (var i = 0; i < PLUGIN_FILES.length; i++) {
        var name = PLUGIN_FILES[i];
        var full = path.join(dir, name);
        var buf = fs.readFileSync(full);
        if (buf.indexOf(0) >= 0) {
            throw new Error(name + ' contains binary null bytes');
        }
        var text = buf.toString('utf8');
        if (/\.js$/i.test(name)) {
            text = compactJsForBundle(text, name);
        } else {
            text = text.replace(/\r\n/g, '\n').replace(/\r/g, '\n');
        }
        files[name] = text;
        totalBytes += Buffer.byteLength(text, 'utf8');
    }

    var bundle = {
        format: 'vetro-plugin',
        version: 1,
        manifest: manifest,
        files: files
    };

    if (!pluginHost) {
        throw new Error('Vetro plugin-host.js not found at ' + pluginHostPath + ' (set VETRO_PLUGIN_HOST)');
    }
    var checkedNames = pluginHost.checkBundle(bundle);
    var outDir = path.join(dir, 'dist');
    if (!fs.existsSync(outDir)) fs.mkdirSync(outDir, { recursive: true });
    var outFile = path.join(outDir, manifest.id + '-' + manifest.version + '.vplugin');
    var serialized = JSON.stringify(bundle) + '\n';
    var bundleBytes = Buffer.byteLength(serialized, 'utf8');
    if (checkedNames.length > 20) {
        throw new Error('Vetro plugin file count exceeded: ' + checkedNames.length + ' > 20');
    }
    if (totalBytes >= 524288) {
        throw new Error('Vetro plugin raw payload exceeded: ' + totalBytes + ' >= 524288');
    }
    if (bundleBytes >= 528384) {
        throw new Error('Vetro plugin serialized bundle exceeded: ' + bundleBytes + ' >= 528384');
    }
    fs.writeFileSync(outFile, serialized, 'utf8');

    var sha256 = crypto.createHash('sha256').update(serialized, 'utf8').digest('hex');
    return {
        outFile: outFile,
        fileCount: checkedNames.length,
        filesBytes: totalBytes,
        bundleBytes: bundleBytes,
        sha256: sha256,
        helperInfo: helperInfo
    };
}

if (require.main === module) {
    var res = buildBundle(__dirname);
    console.log('PACK OK:', res.outFile);
    if (res.helperInfo) {
        console.log('Helper DLL:', res.helperInfo.dllBytes, 'B | gz:', res.helperInfo.gzBytes, 'B | b64:', res.helperInfo.b64Bytes, 'B');
    }
    console.log('Files:', res.fileCount, '| Payload bytes:', res.filesBytes, '| Bundle bytes:', res.bundleBytes);
    console.log('SHA-256:', res.sha256);
}

module.exports = {
    buildBundle: buildBundle,
    buildHelper: buildHelper,
    compactJsForBundle: compactJsForBundle,
    resolveDotnetExe: resolveDotnetExe,
    PLUGIN_FILES: PLUGIN_FILES
};
