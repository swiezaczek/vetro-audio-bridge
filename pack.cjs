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
    'audio-bridge.dll.gz.z85'
];

// Standard ZeroMQ RFC 32 Z85 alphabet (85 printable ASCII chars; zero '"' or '\' -> 0 JSON escaping overhead).
var Z85_CHARS = '0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ.-:+=^!/*?&<>()[]{}@%$#';

function encodeZ85(buf) {
    var len = buf.length;
    var rem = len % 4;
    var full = len - rem;
    var out = new Array((full / 4) * 5 + (rem > 0 ? rem + 1 : 0));
    var oi = 0;
    for (var i = 0; i < full; i += 4) {
        var v = ((buf[i] << 24) >>> 0) + (buf[i + 1] << 16) + (buf[i + 2] << 8) + buf[i + 3];
        var d4 = v % 85; v = (v - d4) / 85;
        var d3 = v % 85; v = (v - d3) / 85;
        var d2 = v % 85; v = (v - d2) / 85;
        var d1 = v % 85; v = (v - d1) / 85;
        var d0 = v;
        out[oi++] = Z85_CHARS[d0];
        out[oi++] = Z85_CHARS[d1];
        out[oi++] = Z85_CHARS[d2];
        out[oi++] = Z85_CHARS[d3];
        out[oi++] = Z85_CHARS[d4];
    }
    if (rem > 0) {
        var tv = 0;
        for (var j = 0; j < rem; j++) {
            tv = tv * 256 + buf[full + j];
        }
        var digits = rem + 1;
        for (var k = digits - 1; k >= 0; k--) {
            var d = tv % 85;
            tv = (tv - d) / 85;
            out[oi + k] = Z85_CHARS[d];
        }
    }
    return out.join('');
}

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
    var z85 = encodeZ85(gzBuf);
    fs.writeFileSync(path.join(rootDir, 'audio-bridge.dll.gz.z85'), z85, 'utf8');
    return {
        dllPath: dllPath,
        dllBytes: dllBuf.length,
        gzBytes: gzBuf.length,
        z85Bytes: Buffer.byteLength(z85, 'utf8'),
        b64Bytes: Buffer.byteLength(gzBuf.toString('base64') + '\n', 'utf8')
    };
}

// 100% ES5 & Node 4.4 / CSP-safe JS + HTML/CSS minifier for .vplugin bundle.
// Preserves all runtime semantics, regex literals (including after if/while/for/with),
// dot-property keywords (e.g. obj.in / 2), ASI boundaries, and validates output via vm.Script.
var REGEX_PREV_KEYWORDS = {
    'return': 1, 'case': 1, 'throw': 1, 'typeof': 1, 'void': 1,
    'delete': 1, 'in': 1, 'instanceof': 1, 'new': 1, 'else': 1, 'do': 1
};
var COND_PAREN_KEYWORDS = {
    'if': 1, 'while': 1, 'for': 1, 'with': 1
};
var RESTRICTED_ASI_KEYWORDS = {
    'return': 1, 'throw': 1, 'break': 1, 'continue': 1
};
var MULTI_OPS = [
    '>>>=', '===', '!==', '>>>', '<<=', '>>=',
    '++', '--', '&&', '||', '==', '!=', '<=', '>=', '<<', '>>',
    '+=', '-=', '*=', '/=', '%=', '&=', '|=', '^='
];
var NO_ASI_AFTER_PUNCT = {
    ';': 1, '{': 1, ',': 1, ':': 1, '?': 1, '=': 1, '(': 1, '[': 1, '.': 1,
    '&&': 1, '||': 1, '+': 1, '-': 1, '*': 1, '/': 1, '%': 1,
    '===': 1, '!==': 1, '==': 1, '!=': 1, '<': 1, '>': 1, '<=': 1, '>=': 1,
    '&': 1, '|': 1, '^': 1, '<<': 1, '>>': 1, '>>>': 1,
    '+=': 1, '-=': 1, '*=': 1, '/=': 1, '%=': 1, '&=': 1, '|=': 1, '^=': 1,
    '<<=': 1, '>>=': 1, '>>>=': 1, '!': 1, '~': 1
};
var NO_ASI_AFTER_WORD = {
    'else': 1, 'do': 1, 'var': 1, 'in': 1, 'instanceof': 1,
    'typeof': 1, 'void': 1, 'delete': 1, 'new': 1, 'case': 1
};
var NO_ASI_BEFORE_PUNCT = {
    '}': 1, ')': 1, ']': 1, ';': 1, ',': 1, '.': 1, ':': 1, '?': 1,
    '&&': 1, '||': 1, '===': 1, '!==': 1, '==': 1, '!=': 1, '<=': 1, '>=': 1,
    '<': 1, '>': 1, '*': 1, '/': 1, '%': 1, '&': 1, '|': 1, '^': 1,
    '<<': 1, '>>': 1, '>>>': 1, '=': 1, '+=': 1, '-=': 1, '*=': 1, '/=': 1, '%=': 1
};
var NO_ASI_BEFORE_WORD = {
    'else': 1, 'catch': 1, 'finally': 1, 'in': 1, 'instanceof': 1
};
var FOLD_SAFE_PREV = {
    '': 1, '=': 1, '(': 1, '[': 1, ',': 1, ':': 1, '?': 1, ';': 1, '{': 1,
    '+': 1, '+=': 1, '&&': 1, '||': 1, '==': 1, '!=': 1, '===': 1, '!==': 1,
    '<': 1, '>': 1, '<=': 1, '>=': 1, 'return': 1, 'throw': 1
};
var FOLD_BLOCK_NEXT = {
    '.': 1, '[': 1, '(': 1, '*': 1, '/': 1, '%': 1, '++': 1, '--': 1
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

function decodeJsStringLiteral(raw) {
    var quote = raw[0];
    var out = '';
    for (var i = 1; i < raw.length - 1; i++) {
        var ch = raw[i];
        if (ch !== '\\') {
            out += ch;
            continue;
        }
        i++;
        if (i >= raw.length - 1) break;
        var esc = raw[i];
        if (esc === '\n') continue;
        if (esc === 'n') out += '\n';
        else if (esc === 'r') out += '\r';
        else if (esc === 't') out += '\t';
        else if (esc === 'b') out += '\b';
        else if (esc === 'f') out += '\f';
        else if (esc === 'v') out += '\v';
        else if (esc === '0' && (i + 1 >= raw.length - 1 || raw[i + 1] < '0' || raw[i + 1] > '7')) out += '\0';
        else if (esc === 'x' && i + 2 < raw.length - 1) {
            var hx = parseInt(raw.slice(i + 1, i + 3), 16);
            if (!isNaN(hx)) { out += String.fromCharCode(hx); i += 2; }
            else out += esc;
        } else if (esc === 'u' && i + 4 < raw.length - 1) {
            var hu = parseInt(raw.slice(i + 1, i + 5), 16);
            if (!isNaN(hu)) { out += String.fromCharCode(hu); i += 4; }
            else out += esc;
        } else if (esc === '\\' || esc === "'" || esc === '"' || esc === quote) {
            out += esc;
        } else {
            // Preserve unknown or octal escapes by declining decode
            return null;
        }
    }
    return out;
}

function encodeJsStringLiteral(val) {
    // Prefer single-quoted strings because in serialized .vplugin JSON, `"` costs 2 bytes (`\"`) while `'` costs 1 byte.
    var sSingle = "'";
    var sDouble = '"';
    for (var i = 0; i < val.length; i++) {
        var ch = val[i];
        var code = val.charCodeAt(i);
        var escCommon = null;
        if (ch === '\\') escCommon = '\\\\';
        else if (ch === '\n') escCommon = '\\n';
        else if (ch === '\r') escCommon = '\\r';
        else if (ch === '\t') escCommon = '\\t';
        else if (ch === '\b') escCommon = '\\b';
        else if (ch === '\f') escCommon = '\\f';
        else if (ch === '\0') escCommon = '\\0';
        else if (code === 0x2028) escCommon = '\\u2028';
        else if (code === 0x2029) escCommon = '\\u2029';
        else if (code < 0x20) escCommon = '\\x' + (code < 16 ? '0' : '') + code.toString(16);

        if (escCommon !== null) {
            sSingle += escCommon;
            sDouble += escCommon;
        } else {
            sSingle += ch === "'" ? "\\'" : ch;
            sDouble += ch === '"' ? '\\"' : ch;
        }
    }
    sSingle += "'";
    sDouble += '"';
    // Account for JSON serialization weight (`"` adds +1 byte in .vplugin JSON)
    var singleJsonLen = sSingle.length + (sSingle.split('"').length - 1);
    var doubleJsonLen = sDouble.length + (sDouble.split('"').length - 1);
    return singleJsonLen <= doubleJsonLen ? sSingle : sDouble;
}

function tokenizeEs5(source) {
    var src = String(source || '').replace(/\r\n/g, '\n').replace(/\r/g, '\n');
    var tokens = [];
    var i = 0;
    var n = src.length;
    var prevKind = 'none';
    var prevWord = '';
    var prevWasDot = false;
    var parenStack = [];
    var nlBefore = false;

    while (i < n) {
        var ch = src[i];
        var next = i + 1 < n ? src[i + 1] : '';

        // Whitespace
        if (ch === ' ' || ch === '\t' || ch === '\n' || ch === '\f' || ch === '\v') {
            if (ch === '\n') nlBefore = true;
            i++;
            continue;
        }

        // Single-line comment
        if (ch === '/' && next === '/') {
            i += 2;
            while (i < n && src[i] !== '\n') i++;
            continue;
        }

        // Block comment
        if (ch === '/' && next === '*') {
            i += 2;
            while (i < n) {
                if (src[i] === '\n') nlBefore = true;
                if (src[i] === '*' && i + 1 < n && src[i + 1] === '/') {
                    i += 2;
                    break;
                }
                i++;
            }
            continue;
        }

        // String literal
        if (ch === "'" || ch === '"') {
            var q = ch;
            var sStart = i++;
            while (i < n) {
                var sc = src[i++];
                if (sc === '\\') {
                    if (i < n) i++;
                } else if (sc === q) {
                    break;
                }
            }
            tokens.push({ type: 'string', val: src.slice(sStart, i), nl: nlBefore });
            nlBefore = false;
            prevKind = 'value';
            prevWord = '';
            prevWasDot = false;
            continue;
        }

        // Regex literal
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
                    break;
                }
            }
            while (i < n && ((src[i] >= 'a' && src[i] <= 'z') || (src[i] >= 'A' && src[i] <= 'Z'))) i++;
            tokens.push({ type: 'regex', val: src.slice(rStart, i), nl: nlBefore });
            nlBefore = false;
            prevKind = 'value';
            prevWord = '';
            prevWasDot = false;
            continue;
        }

        // Identifier / keyword
        if (isIdentStart(ch)) {
            var wStart = i++;
            while (i < n && isIdentPart(src[i])) i++;
            var word = src.slice(wStart, i);
            tokens.push({ type: 'word', val: word, nl: nlBefore, afterDot: prevWasDot });
            nlBefore = false;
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

        // Number (including decimal like .5 handled via punct/num or 1e-5)
        if (ch >= '0' && ch <= '9') {
            var nStart = i++;
            while (i < n) {
                var nc = src[i];
                if (isIdentPart(nc) || nc === '.') {
                    if ((nc === 'e' || nc === 'E') && i + 1 < n && (src[i + 1] === '+' || src[i + 1] === '-')) {
                        i += 2;
                        continue;
                    }
                    i++;
                } else {
                    break;
                }
            }
            tokens.push({ type: 'number', val: src.slice(nStart, i), nl: nlBefore });
            nlBefore = false;
            prevKind = 'value';
            prevWord = '';
            prevWasDot = false;
            continue;
        }

        // Multi-char operators
        var matchedOp = '';
        for (var oi = 0; oi < MULTI_OPS.length; oi++) {
            var op = MULTI_OPS[oi];
            if (src.slice(i, i + op.length) === op) {
                matchedOp = op;
                break;
            }
        }
        if (matchedOp) {
            tokens.push({ type: 'punct', val: matchedOp, nl: nlBefore });
            nlBefore = false;
            if (matchedOp === '++' || matchedOp === '--') {
                prevKind = 'value';
            } else {
                prevKind = 'punct';
            }
            prevWord = '';
            prevWasDot = false;
            i += matchedOp.length;
            continue;
        }

        // Single-char punctuation / brackets
        if (ch === '(') {
            parenStack.push(prevKind === 'word' && Boolean(COND_PAREN_KEYWORDS[prevWord]));
            tokens.push({ type: 'punct', val: ch, nl: nlBefore });
            nlBefore = false;
            prevKind = 'punct';
            prevWord = '';
            prevWasDot = false;
            i++;
            continue;
        }
        if (ch === ')') {
            var wasCond = parenStack.length > 0 ? parenStack.pop() : false;
            tokens.push({ type: 'punct', val: ch, nl: nlBefore, condClose: wasCond });
            nlBefore = false;
            prevKind = wasCond ? 'punct' : 'value';
            prevWord = '';
            prevWasDot = false;
            i++;
            continue;
        }
        if (ch === ']' || ch === '}') {
            tokens.push({ type: 'punct', val: ch, nl: nlBefore });
            nlBefore = false;
            prevKind = ch === '}' ? 'punct' : 'value';
            prevWord = '';
            prevWasDot = false;
            i++;
            continue;
        }

        tokens.push({ type: 'punct', val: ch, nl: nlBefore });
        nlBefore = false;
        prevKind = 'punct';
        prevWord = '';
        prevWasDot = (ch === '.');
        i++;
    }

    return tokens;
}

function foldStringConcats(tokens) {
    var out = [];
    var i = 0;
    while (i < tokens.length) {
        var cur = tokens[i];
        if (cur.type === 'string' && i + 2 < tokens.length &&
            tokens[i + 1].type === 'punct' && tokens[i + 1].val === '+' &&
            tokens[i + 2].type === 'string') {
            var prev = out.length > 0 ? out[out.length - 1] : null;
            var prevVal = prev ? prev.val : '';
            var canFoldLeft = !prev || Boolean(FOLD_SAFE_PREV[prevVal]);
            if (canFoldLeft) {
                var acc = decodeJsStringLiteral(cur.val);
                if (acc !== null) {
                    var end = i;
                    while (end + 2 < tokens.length &&
                        tokens[end + 1].type === 'punct' && tokens[end + 1].val === '+' &&
                        tokens[end + 2].type === 'string') {
                        var afterTok = end + 3 < tokens.length ? tokens[end + 3] : null;
                        if (afterTok && FOLD_BLOCK_NEXT[afterTok.val]) break;
                        var part = decodeJsStringLiteral(tokens[end + 2].val);
                        if (part === null) break;
                        acc += part;
                        end += 2;
                    }
                    if (end > i) {
                        out.push({ type: 'string', val: encodeJsStringLiteral(acc), nl: cur.nl, decoded: acc });
                        i = end + 1;
                        continue;
                    }
                }
            }
        }
        out.push(cur);
        i++;
    }
    return out;
}

function minifyCssText(css) {
    return String(css || '')
        .replace(/\/\*[\s\S]*?\*\//g, '')
        .replace(/\s+/g, ' ')
        .replace(/\s*([{}:;,>+~])\s*/g, '$1')
        .replace(/;}/g, '}')
        .replace(/^\s+|\s+$/g, '');
}

function minifyHtmlChunk(chunk) {
    // Collapse whitespace between tags and trim line indentation, preserving inline text spaces.
    return String(chunk || '')
        .replace(/\r\n/g, '\n')
        .replace(/>\s+</g, '><')
        .replace(/^[ \t]*\n+|\n+[ \t]*$/g, '')
        .replace(/\n[ \t]+/g, ' ');
}

function minifyHtmlFragment(html, filename) {
    if (!html || (html.indexOf('<') < 0 && html.indexOf('>') < 0)) return html;
    var out = '';
    var pos = 0;
    var re = /<(style|script|pre|textarea)\b([^>]*)>([\s\S]*?)<\/\1>/gi;
    var m;
    while ((m = re.exec(html)) !== null) {
        if (m.index > pos) {
            out += minifyHtmlChunk(html.slice(pos, m.index));
        }
        var tag = m[1].toLowerCase();
        var attrs = m[2] || '';
        var body = m[3] || '';
        if (tag === 'style') {
            out += '<style' + attrs + '>' + minifyCssText(body) + '</style>';
        } else if (tag === 'script') {
            var minScript = compactJsForBundle(body, (filename || 'ui.js') + ':inline-script').replace(/\n+$/, '');
            out += '<script' + attrs + '>' + minScript + '</script>';
        } else {
            out += m[0];
        }
        pos = m.index + m[0].length;
    }
    if (pos < html.length) {
        out += minifyHtmlChunk(html.slice(pos));
    }
    return out;
}

function isWordLike(tok) {
    return tok.type === 'word' || tok.type === 'number';
}

function needsSpaceBetween(prev, cur) {
    if (isWordLike(prev) && isWordLike(cur)) return true;
    if (prev.type === 'word' && cur.type === 'regex') return true;
    if (prev.type === 'number' && cur.val === '.') return true;
    if (prev.val === '+' && (cur.val === '+' || cur.val === '++')) return true;
    if (prev.val === '-' && (cur.val === '-' || cur.val === '--')) return true;
    if (prev.val === '/' && (cur.val === '/' || cur.val === '*')) return true;
    if (prev.type === 'punct' && (prev.val === '++' || prev.val === '--') &&
        cur.type === 'punct' && (cur.val === '+' || cur.val === '-')) return true;
    return false;
}

function canOmitNewline(prev, cur) {
    if (prev.type === 'word' && !prev.afterDot && RESTRICTED_ASI_KEYWORDS[prev.val]) {
        // Never merge restricted productions (return/throw/break/continue) across a newline unless followed by ; or }
        return cur.type === 'punct' && (cur.val === ';' || cur.val === '}');
    }
    if (prev.type === 'punct' && NO_ASI_AFTER_PUNCT[prev.val]) return true;
    if (prev.type === 'word' && !prev.afterDot && NO_ASI_AFTER_WORD[prev.val]) return true;
    if (prev.condClose) return true;
    if (cur.type === 'punct' && NO_ASI_BEFORE_PUNCT[cur.val]) return true;
    if (cur.type === 'word' && !cur.afterDot && NO_ASI_BEFORE_WORD[cur.val]) return true;
    return false;
}

function compactJsForBundle(source, filename, opts) {
    opts = opts || {};
    var tokens = tokenizeEs5(source);
    tokens = foldStringConcats(tokens);

    var isUiFile = opts.minifyHtml === true || /(?:^|[\\/])ui\.js$/i.test(String(filename || ''));
    if (isUiFile) {
        for (var ui = 0; ui < tokens.length; ui++) {
            if (tokens[ui].type === 'string') {
                var dec = tokens[ui].decoded !== undefined ? tokens[ui].decoded : decodeJsStringLiteral(tokens[ui].val);
                if (dec !== null && dec.length > 40 && (dec.indexOf('<!DOCTYPE') >= 0 || dec.indexOf('<style>') >= 0 || dec.indexOf('<script>') >= 0 || dec.indexOf('</div>') >= 0)) {
                    var minH = minifyHtmlFragment(dec, filename);
                    tokens[ui] = { type: 'string', val: encodeJsStringLiteral(minH), nl: tokens[ui].nl };
                }
            }
        }
    }

    // Re-encode remaining string literals with optimal quote choice for lower JSON escaping overhead
    for (var si = 0; si < tokens.length; si++) {
        if (tokens[si].type === 'string') {
            var sDec = decodeJsStringLiteral(tokens[si].val);
            if (sDec !== null) {
                var reEnc = encodeJsStringLiteral(sDec);
                if (reEnc.length <= tokens[si].val.length) {
                    tokens[si] = { type: 'string', val: reEnc, nl: tokens[si].nl };
                }
            }
        }
    }

    // Emit tokens with minimal ASI-safe whitespace and drop redundant ';' before '}'
    var parts = [];
    var prev = null;
    for (var ti = 0; ti < tokens.length; ti++) {
        var cur = tokens[ti];
        if (cur.type === 'punct' && cur.val === ';' && ti + 1 < tokens.length &&
            tokens[ti + 1].type === 'punct' && tokens[ti + 1].val === '}') {
            // Skip redundant trailing semicolon before closing brace
            continue;
        }
        if (prev) {
            if (cur.nl && !canOmitNewline(prev, cur)) {
                parts.push('\n');
            } else if (needsSpaceBetween(prev, cur)) {
                parts.push(' ');
            }
        }
        parts.push(cur.val);
        prev = cur;
    }

    var compacted = parts.join('') + '\n';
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
        console.log('Helper DLL:', res.helperInfo.dllBytes, 'B | gz:', res.helperInfo.gzBytes, 'B | z85:', res.helperInfo.z85Bytes, 'B (b64 would be', res.helperInfo.b64Bytes, 'B)');
    }
    console.log('Files:', res.fileCount, '| Payload bytes:', res.filesBytes, '| Bundle bytes:', res.bundleBytes);
    console.log('SHA-256:', res.sha256);
}

module.exports = {
    buildBundle: buildBundle,
    buildHelper: buildHelper,
    compactJsForBundle: compactJsForBundle,
    minifyHtmlFragment: minifyHtmlFragment,
    encodeZ85: encodeZ85,
    resolveDotnetExe: resolveDotnetExe,
    PLUGIN_FILES: PLUGIN_FILES
};
