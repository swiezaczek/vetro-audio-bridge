'use strict';

var crypto = require('crypto');

var STOCK_WHITELIST_PATH = '/opt/usr/apps/multimedia/models/plusplayer_whitelist_conf.ini';
var WHITELIST_CANDIDATE_PATHS = [
    '/opt/usr/apps/multimedia/models/plusplayer_whitelist_conf.ini',
    '/etc/plusplayer_whitelist_conf.ini',
    '/usr/etc/plusplayer_whitelist_conf.ini'
];
var STOCK_WHITELIST_GREP_RE = '[[:space:]]/opt/usr/apps/multimedia/models/plusplayer_whitelist_conf[.]ini[[:space:]]';
var STAGE_WHITELIST_PATH = '/tmp/vetro-audio-bridge-pp-whitelist.ini';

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

function buildStatusCommand() {
    return 'MOUNTED=$(grep -c " ' + STOCK_WHITELIST_PATH + ' " /proc/1/mountinfo 2>/dev/null || true); ' +
        'echo "PP_MOUNTED=${MOUNTED:-0}"; ' +
        'echo "PP_JSON_BEGIN"; ' +
        'nsenter -t 1 -m -- cat ' + STOCK_WHITELIST_PATH + ' 2>/dev/null || true; ' +
        'echo ""; echo "PP_JSON_END"';
}

function parseStatusOutput(stdout) {
    var text = String(stdout || '');
    var mMounted = /PP_MOUNTED=(\d+)/.exec(text);
    var mounted = mMounted ? parseInt(mMounted[1], 10) > 0 : false;
    var jsonStr = extractMarkedJson(text);
    var allowHttp = null;
    if (jsonStr) {
        try {
            var parsed = JSON.parse(jsonStr);
            if (parsed && typeof parsed === 'object' && !Array.isArray(parsed) && typeof parsed.pp_allow_all_HTTP_apps === 'boolean') {
                allowHttp = parsed.pp_allow_all_HTTP_apps;
            }
        } catch (e) {
            allowHttp = null;
        }
    }
    return {
        mounted: mounted,
        isStock: !mounted && allowHttp !== null,
        ppAllowAllHttpApps: allowHttp
    };
}

function buildReadStockCommand() {
    return 'i=0; while [ $i -lt 5 ] && grep -q " ' + STOCK_WHITELIST_PATH + ' " /proc/1/mountinfo 2>/dev/null; do ' +
        'nsenter -t 1 -m -- umount ' + STOCK_WHITELIST_PATH + ' >/dev/null 2>&1 || break; i=$((i+1)); done; ' +
        'rm -f ' + STAGE_WHITELIST_PATH + ' ' + STAGE_WHITELIST_PATH + '.tmp; ' +
        'echo "PP_JSON_BEGIN"; ' +
        'nsenter -t 1 -m -- cat ' + STOCK_WHITELIST_PATH + '; ' +
        'echo ""; echo "PP_JSON_END"';
}

function buildInstallFromFileCommand(stagedInputPath) {
    var qIn = shellQuote(stagedInputPath);
    return 'set -e; ' +
        'i=0; while [ $i -lt 5 ] && grep -q " ' + STOCK_WHITELIST_PATH + ' " /proc/1/mountinfo 2>/dev/null; do ' +
        'nsenter -t 1 -m -- umount ' + STOCK_WHITELIST_PATH + ' >/dev/null 2>&1 || break; i=$((i+1)); done; ' +
        'nsenter -t 1 -m -- sh -c "cat > ' + STAGE_WHITELIST_PATH + '.tmp && chmod 0644 ' + STAGE_WHITELIST_PATH + '.tmp && (chsmack -a _ ' + STAGE_WHITELIST_PATH + '.tmp >/dev/null 2>&1 || true) && mv -f ' + STAGE_WHITELIST_PATH + '.tmp ' + STAGE_WHITELIST_PATH + '" < ' + qIn + '; ' +
        'rm -f ' + qIn + '; ' +
        'nsenter -t 1 -m -- mount --bind ' + STAGE_WHITELIST_PATH + ' ' + STOCK_WHITELIST_PATH + '; ' +
        'echo "PP_MOUNTED_OK=1"';
}

function buildUninstallCommand() {
    return 'i=0; while [ $i -lt 5 ] && grep -q " ' + STOCK_WHITELIST_PATH + ' " /proc/1/mountinfo 2>/dev/null; do ' +
        'nsenter -t 1 -m -- umount ' + STOCK_WHITELIST_PATH + ' >/dev/null 2>&1 || break; i=$((i+1)); done; ' +
        'rm -f ' + STAGE_WHITELIST_PATH + ' ' + STAGE_WHITELIST_PATH + '.tmp; ' +
        buildStatusCommand();
}

// Quote-free & backslash-free POSIX snippet safe inside systemd ExecStopPost=/bin/sh -c "..."
// AND safe under SamsungTvRootAgent (which doubles backslashes in /bin/sh -c argv).
function buildExecStopPostSnippet() {
    return 'i=0; while [ $i -lt 5 ] && grep -q ' + STOCK_WHITELIST_GREP_RE + ' /proc/1/mountinfo 2>/dev/null; do ' +
        'nsenter -t 1 -m -- umount ' + STOCK_WHITELIST_PATH + ' >/dev/null 2>&1 || break; i=$((i+1)); done; ' +
        'rm -f ' + STAGE_WHITELIST_PATH + ' ' + STAGE_WHITELIST_PATH + '.tmp';
}

module.exports = {
    STOCK_WHITELIST_PATH: STOCK_WHITELIST_PATH,
    WHITELIST_CANDIDATE_PATHS: WHITELIST_CANDIDATE_PATHS,
    STAGE_WHITELIST_PATH: STAGE_WHITELIST_PATH,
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
