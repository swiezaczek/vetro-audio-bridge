'use strict';

var crypto = require('crypto');

var STOCK_WHITELIST_PATH = '/opt/usr/apps/multimedia/models/plusplayer_whitelist_conf.ini';
var WHITELIST_CANDIDATE_PATHS = [
    '/opt/usr/apps/multimedia/models/plusplayer_whitelist_conf.ini',
    '/etc/multimedia/models/plusplayer_whitelist_conf.ini',
    '/etc/multimedia/plusplayer_whitelist_conf.ini',
    '/hal/etc/multimedia/plusplayer_whitelist_conf.ini',
    '/etc/plusplayer_whitelist_conf.ini',
    '/usr/etc/plusplayer_whitelist_conf.ini'
];
var WHITELIST_CANDIDATE_DIRS = [
    '/opt/usr/apps/multimedia/models',
    '/etc/multimedia/models',
    '/etc/multimedia',
    '/hal/etc/multimedia',
    '/etc',
    '/usr/etc'
];
var STAGE_WHITELIST_PATH = '/tmp/vetro-audio-bridge-pp-whitelist.ini';

function sanitizeCandidatePath(p) {
    var s = String(p || '').replace(/^\s+|\s+$/g, '');
    for (var i = 0; i < WHITELIST_CANDIDATE_PATHS.length; i++) {
        if (WHITELIST_CANDIDATE_PATHS[i] === s) return s;
    }
    return '';
}

function buildFindTargetExpr(targetPath) {
    var safe = sanitizeCandidatePath(targetPath);
    var list = safe ? [safe] : WHITELIST_CANDIDATE_PATHS;
    return 'P=$(nsenter -t 1 -m -- sh -c \'for c in ' + list.join(' ') + '; do [ -f "$c" ] && { echo "$c"; break; }; done\' 2>/dev/null || true)';
}

function sha256Text(text) {
    return crypto.createHash('sha256').update(String(text || ''), 'utf8').digest('hex');
}

// Backslash-free POSIX single-quoting (safe under SamsungTvRootAgent which doubles backslashes)
function shellQuote(s) {
    return "'" + String(s || '').replace(/'/g, "'\"'\"'") + "'";
}

function extractMarkedJson(stdout) {
    var text = String(stdout || '');
    var beginTag = 'PP_JSON_BEGIN';
    var endTag = 'PP_JSON_END';
    var bIdx = text.indexOf(beginTag);
    if (bIdx < 0) return '';
    var start = bIdx + beginTag.length;
    var eIdx = text.indexOf(endTag, start);
    if (eIdx < 0) return '';
    return text.slice(start, eIdx).replace(/^\s+|\s+$/g, '');
}

function transformWhitelistJson(stockText) {
    var clean = String(stockText || '').replace(/^\uFEFF/, '').replace(/^\s+|\s+$/g, '');
    if (!clean) {
        throw new Error('plusplayer_whitelist_conf.ini is empty');
    }
    var parsed;
    try {
        parsed = JSON.parse(clean);
    } catch (e) {
        throw new Error('plusplayer_whitelist_conf.ini malformed JSON: ' + (e && e.message || e));
    }
    if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) {
        throw new Error('plusplayer_whitelist_conf.ini root must be a JSON object');
    }
    if (typeof parsed.pp_allow_all_HTTP_apps !== 'boolean') {
        throw new Error('plusplayer_whitelist_conf.ini missing boolean pp_allow_all_HTTP_apps');
    }

    var out = {};
    var keys = Object.keys(parsed);
    for (var i = 0; i < keys.length; i++) {
        out[keys[i]] = parsed[keys[i]];
    }
    var originalAllowHttp = parsed.pp_allow_all_HTTP_apps;
    out.pp_allow_all_HTTP_apps = false;

    var serialized = JSON.stringify(out, null, 2) + '\n';
    return {
        source: serialized,
        originalAllowHttp: originalAllowHttp,
        stockSha256: sha256Text(clean),
        patchedSha256: sha256Text(serialized),
        bytes: Buffer.byteLength(serialized, 'utf8')
    };
}

function tryTransformWhitelistJson(stockText) {
    try {
        var res = transformWhitelistJson(stockText);
        res.supported = true;
        return res;
    } catch (e) {
        return {
            supported: false,
            reason: (e && e.message) ? String(e.message) : 'unsupported-schema'
        };
    }
}

function extractMarkedPath(stdout) {
    var m = /PP_PATH=([^\r\n]*)/.exec(String(stdout || ''));
    return m ? sanitizeCandidatePath(m[1]) : '';
}

function buildStatusCommand(targetPath) {
    return buildFindTargetExpr(targetPath) + '; ' +
        'if [ -n "$P" ]; then ' +
        'MOUNTED=$(grep -c " $P " /proc/1/mountinfo 2>/dev/null || true); ' +
        'echo "PP_PATH=$P"; ' +
        'echo "PP_MOUNTED=${MOUNTED:-0}"; ' +
        'echo "PP_JSON_BEGIN"; ' +
        'nsenter -t 1 -m -- cat "$P" 2>/dev/null || true; ' +
        'echo ""; echo "PP_JSON_END"; ' +
        'else echo "PP_PATH="; echo "PP_MOUNTED=0"; echo "PP_JSON_BEGIN"; echo "PP_JSON_END"; fi';
}

function parseStatusOutput(stdout) {
    var text = String(stdout || '');
    var mPath = /PP_PATH=([^\r\n]*)/.exec(text);
    var hasPathLine = Boolean(mPath);
    var pathVal = mPath ? sanitizeCandidatePath(mPath[1]) : '';
    var mMounted = /PP_MOUNTED=(\d+)/.exec(text);
    var mounted = mMounted ? parseInt(mMounted[1], 10) > 0 : false;
    var jsonStr = extractMarkedJson(text);
    var allowHttp = null;
    var schemaUnsupported = false;
    if (jsonStr) {
        try {
            var parsed = JSON.parse(jsonStr);
            if (parsed && typeof parsed === 'object' && !Array.isArray(parsed) && typeof parsed.pp_allow_all_HTTP_apps === 'boolean') {
                allowHttp = parsed.pp_allow_all_HTTP_apps;
            } else {
                schemaUnsupported = true;
            }
        } catch (e) {
            schemaUnsupported = true;
        }
    }
    var available;
    var reason = '';
    if (hasPathLine && !pathVal) {
        available = false;
        reason = 'not-found';
    } else if (schemaUnsupported) {
        available = false;
        reason = 'unsupported-schema';
    } else if (allowHttp !== null) {
        available = true;
    } else {
        available = false;
        reason = 'not-found';
    }
    return {
        available: available,
        path: pathVal || (available ? STOCK_WHITELIST_PATH : ''),
        mounted: mounted,
        isStock: available && !mounted && allowHttp !== null,
        ppAllowAllHttpApps: allowHttp,
        reason: reason
    };
}

function buildReadStockCommand(targetPath) {
    return buildFindTargetExpr(targetPath) + '; ' +
        'if [ -n "$P" ]; then ' +
        'i=0; while [ $i -lt 5 ] && grep -q " $P " /proc/1/mountinfo 2>/dev/null; do ' +
        'nsenter -t 1 -m -- umount "$P" >/dev/null 2>&1 || break; i=$((i+1)); done; ' +
        'rm -f ' + STAGE_WHITELIST_PATH + ' ' + STAGE_WHITELIST_PATH + '.tmp; ' +
        'echo "PP_PATH=$P"; ' +
        'echo "PP_JSON_BEGIN"; ' +
        'nsenter -t 1 -m -- cat "$P" 2>/dev/null || true; ' +
        'echo ""; echo "PP_JSON_END"; ' +
        'else rm -f ' + STAGE_WHITELIST_PATH + ' ' + STAGE_WHITELIST_PATH + '.tmp; echo "PP_PATH="; echo "PP_JSON_BEGIN"; echo "PP_JSON_END"; fi';
}

function buildInstallFromFileCommand(stagedInputPath, targetPath) {
    var qIn = shellQuote(stagedInputPath);
    var safe = sanitizeCandidatePath(targetPath);
    var resolvePart = safe
        ? ('P=' + safe + '; ')
        : (buildFindTargetExpr('') + '; [ -n "$P" ] || { rm -f ' + qIn + '; echo "ERR=not-found"; exit 1; }; ');
    return 'set -e; ' + resolvePart +
        'i=0; while [ $i -lt 5 ] && grep -q " $P " /proc/1/mountinfo 2>/dev/null; do ' +
        'nsenter -t 1 -m -- umount "$P" >/dev/null 2>&1 || break; i=$((i+1)); done; ' +
        'nsenter -t 1 -m -- sh -c "cat > ' + STAGE_WHITELIST_PATH + '.tmp && chmod 0644 ' + STAGE_WHITELIST_PATH + '.tmp && (chsmack -a _ ' + STAGE_WHITELIST_PATH + '.tmp >/dev/null 2>&1 || true) && mv -f ' + STAGE_WHITELIST_PATH + '.tmp ' + STAGE_WHITELIST_PATH + '" < ' + qIn + '; ' +
        'rm -f ' + qIn + '; ' +
        'nsenter -t 1 -m -- mount --bind ' + STAGE_WHITELIST_PATH + ' "$P"; ' +
        'grep -q " $P " /proc/1/mountinfo 2>/dev/null || exit 1; ' +
        'echo "PP_PATH=$P"; echo "PP_MOUNTED_OK=1"';
}

function buildUninstallCommand(targetPath, opts) {
    var safe = sanitizeCandidatePath(targetPath);
    var list = safe ? [safe] : WHITELIST_CANDIDATE_PATHS;
    var skipStatus = Boolean(opts && opts.skipStatus);
    if (skipStatus) {
        if (safe) {
            return 'i=0; while [ $i -lt 5 ] && grep -q " ' + safe + ' " /proc/1/mountinfo 2>/dev/null; do ' +
                'nsenter -t 1 -m -- umount "' + safe + '" >/dev/null 2>&1 || break; i=$((i+1)); done; ' +
                'rm -f ' + STAGE_WHITELIST_PATH + ' ' + STAGE_WHITELIST_PATH + '.tmp; ' +
                'MOUNTED=$(grep -c " ' + safe + ' " /proc/1/mountinfo 2>/dev/null || true); ' +
                'echo "PP_PATH=' + safe + '"; echo "PP_MOUNTED=${MOUNTED:-0}"';
        }
        return 'M=0; for P in ' + list.join(' ') + '; do ' +
            'i=0; while [ $i -lt 5 ] && grep -q " $P " /proc/1/mountinfo 2>/dev/null; do ' +
            'nsenter -t 1 -m -- umount "$P" >/dev/null 2>&1 || break; i=$((i+1)); done; ' +
            'if grep -q " $P " /proc/1/mountinfo 2>/dev/null; then M=1; fi; done; ' +
            'rm -f ' + STAGE_WHITELIST_PATH + ' ' + STAGE_WHITELIST_PATH + '.tmp; ' +
            'echo "PP_PATH="; echo "PP_MOUNTED=$M"';
    }
    return 'for P in ' + list.join(' ') + '; do ' +
        'i=0; while [ $i -lt 5 ] && grep -q " $P " /proc/1/mountinfo 2>/dev/null; do ' +
        'nsenter -t 1 -m -- umount "$P" >/dev/null 2>&1 || break; i=$((i+1)); done; done; ' +
        'rm -f ' + STAGE_WHITELIST_PATH + ' ' + STAGE_WHITELIST_PATH + '.tmp; ' +
        buildStatusCommand(safe);
}

// Quote-free & backslash-free POSIX snippet safe inside systemd ExecStopPost=/bin/sh -c "..."
// AND safe under SamsungTvRootAgent (which doubles backslashes in /bin/sh -c argv).
function buildExecStopPostSnippet(targetPath) {
    var safe = sanitizeCandidatePath(targetPath);
    if (safe) {
        var re = '$s' + safe.replace(/\.ini$/, '[.]ini') + '$s';
        return 's=[[:space:]];for i in 1 2 3 4 5;do grep -q ' + re + ' /proc/1/mountinfo&&' +
            'nsenter -t 1 -m -- umount ' + safe + '||break;done;' +
            'rm -f ' + STAGE_WHITELIST_PATH + '*';
    }
    return 's=[[:space:]];f=plusplayer_whitelist_conf;for d in ' + WHITELIST_CANDIDATE_DIRS.join(' ') + ';do ' +
        'for i in 1 2 3 4 5;do grep -q $s$d/$f[.]ini$s /proc/1/mountinfo&&' +
        'nsenter -t 1 -m -- umount $d/$f.ini||break;done;done;' +
        'rm -f ' + STAGE_WHITELIST_PATH + '*';
}

module.exports = {
    STOCK_WHITELIST_PATH: STOCK_WHITELIST_PATH,
    WHITELIST_CANDIDATE_PATHS: WHITELIST_CANDIDATE_PATHS,
    STAGE_WHITELIST_PATH: STAGE_WHITELIST_PATH,
    sanitizeCandidatePath: sanitizeCandidatePath,
    extractMarkedPath: extractMarkedPath,
    extractMarkedJson: extractMarkedJson,
    transformWhitelistJson: transformWhitelistJson,
    tryTransformWhitelistJson: tryTransformWhitelistJson,
    buildStatusCommand: buildStatusCommand,
    parseStatusOutput: parseStatusOutput,
    buildReadStockCommand: buildReadStockCommand,
    buildInstallFromFileCommand: buildInstallFromFileCommand,
    buildUninstallCommand: buildUninstallCommand,
    buildExecStopPostSnippet: buildExecStopPostSnippet
};
