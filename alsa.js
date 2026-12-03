'use strict';

function restoreCommand() {
    return 'amixer -c 0 cset numid=37 on >/dev/null 2>&1 || true; amixer -c 0 cset numid=40 0 >/dev/null 2>&1 || true';
}

function restoreIfDec1Command() {
    return 'if amixer -c 0 cget numid=92 2>/dev/null | grep -q "values=11"; then amixer -c 0 cset numid=37 on >/dev/null 2>&1 || true; amixer -c 0 cset numid=40 0 >/dev/null 2>&1 || true; fi';
}

function readStatusCommand() {
    return 'amixer -c 0 cget numid=92 2>/dev/null; echo "===ALSA_SEP==="; amixer -c 0 cget numid=37 2>/dev/null; echo "===ALSA_SEP==="; amixer -c 0 cget numid=40 2>/dev/null';
}

function extractValue(block) {
    var m = /:\s*values=([^\r\n]+)/.exec(String(block || ''));
    return m ? m[1].replace(/^\s+|\s+$/g, '') : 'unknown';
}

function parseStatus(output) {
    var parts = String(output || '').split('===ALSA_SEP===');
    return {
        sourceSelect: extractValue(parts[0]),
        mainOutMute: extractValue(parts[1]),
        disconnect: extractValue(parts[2])
    };
}

module.exports = {
    restoreCommand: restoreCommand,
    restoreIfDec1Command: restoreIfDec1Command,
    readStatusCommand: readStatusCommand,
    parseStatus: parseStatus
};
