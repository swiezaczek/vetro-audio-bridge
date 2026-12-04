'use strict';

function restoreCommand() {
    return 'amixer -c 0 cset "name=main out mute" on >/dev/null 2>&1 || true; amixer -c 0 cset "name=main out source disconnect" 0 >/dev/null 2>&1 || true';
}

function restoreIfDec1Command() {
    return 'DEC1=$(amixer -c 0 cget "name=main out source select" 2>/dev/null | grep "MULTIMEDIA DEC1" | cut -d# -f2 | cut -d" " -f1); if amixer -c 0 cget "name=main out source select" 2>/dev/null | grep -q "values=${DEC1:-11}$"; then amixer -c 0 cset "name=main out mute" on >/dev/null 2>&1 || true; amixer -c 0 cset "name=main out source disconnect" 0 >/dev/null 2>&1 || true; fi';
}

function readStatusCommand() {
    return 'amixer -c 0 cget "name=main out source select" 2>/dev/null; echo "===ALSA_SEP==="; amixer -c 0 cget "name=main out mute" 2>/dev/null; echo "===ALSA_SEP==="; amixer -c 0 cget "name=main out source disconnect" 2>/dev/null; echo "===ALSA_SEP==="; amixer -c 0 cget "name=earc out enable" 2>/dev/null; echo "===ALSA_SEP==="; amixer -c 0 cget "name=arc out enable" 2>/dev/null; echo "===ALSA_SEP==="; amixer -c 0 cget "name=spdif out format" 2>/dev/null; echo "===ALSA_SEP==="; amixer -c 0 cget "name=pass through out" 2>/dev/null';
}

function extractValue(block) {
    var m = /:\s*values=([^\r\n]+)/.exec(String(block || ''));
    return m ? m[1].replace(/^\s+|\s+$/g, '') : 'unknown';
}

function extractEnumLabel(block, rawVal) {
    if (!rawVal || rawVal === 'unknown') return rawVal || 'unknown';
    var re = /Item\s+#(\d+)\s+'([^']+)'/g;
    var match;
    var text = String(block || '');
    while ((match = re.exec(text)) !== null) {
        if (match[1] === rawVal) return match[2];
    }
    return rawVal;
}

function parseStatus(output) {
    var parts = String(output || '').split('===ALSA_SEP===');
    var spdifRaw = extractValue(parts[5]);
    return {
        sourceSelect: extractValue(parts[0]),
        mainOutMute: extractValue(parts[1]),
        disconnect: extractValue(parts[2]),
        earcEnabled: extractValue(parts[3]),
        arcEnabled: extractValue(parts[4]),
        spdifFormat: extractEnumLabel(parts[5], spdifRaw),
        passThrough: extractValue(parts[6])
    };
}

module.exports = {
    restoreCommand: restoreCommand,
    restoreIfDec1Command: restoreIfDec1Command,
    readStatusCommand: readStatusCommand,
    parseStatus: parseStatus
};
