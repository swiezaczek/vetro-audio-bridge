'use strict';

function restoreTvDspSnippet() {
    return 'set -- x $(vconftool get file/private/sound/feature/SpeakerSelection 2>/dev/null); case $5 in 0) ' +
        'set -- x $(busctl --timeout=1 call org.tizen.tv.avoc /org/tizen/tv/avoc org.tizen.tv.avoc.AvOutputControl GetSoundMode u 1 2>/dev/null); [ ${4:-x} = 0 ] && dm=$3 || dm=x; ' +
        'set -- x $(busctl --timeout=1 call org.tizen.tv.avoc /org/tizen/tv/avoc org.tizen.tv.avoc.AvOutputControl GetSoundMode u 0 2>/dev/null); [ ${4:-x} = 0 ] && lm=$3 || lm=x; ' +
        'case $dm in [0-9]|[0-9][0-9]) [ $dm != ${lm:-x} ] && busctl --timeout=1 call org.tizen.tv.avoc /org/tizen/tv/avoc org.tizen.tv.avoc.AvOutputControl SetSoundMode uu $dm 0 >/dev/null 2>&1 || true ;; esac; ' +
        'set -- x $(busctl --timeout=1 call org.tizen.tv.avoc /org/tizen/tv/avoc org.tizen.tv.avoc.AvOutputControl GetAutoVolume u 1 2>/dev/null); [ ${4:-x} = 0 ] && da=$3 || da=x; ' +
        'set -- x $(busctl --timeout=1 call org.tizen.tv.avoc /org/tizen/tv/avoc org.tizen.tv.avoc.AvOutputControl GetAutoVolume u 0 2>/dev/null); [ ${4:-x} = 0 ] && la=$3 || la=x; ' +
        'case $da in 0|1) [ $da != ${la:-x} ] && busctl --timeout=1 call org.tizen.tv.avoc /org/tizen/tv/avoc org.tizen.tv.avoc.AvOutputControl SetAutoVolume uu $da 0 >/dev/null 2>&1 || true ;; esac; ' +
        'set -- x $(busctl --timeout=1 call org.tizen.tv.avoc /org/tizen/tv/avoc org.tizen.tv.avoc.AvOutputControl GetAiAudioSceneBased 2>/dev/null); [ ${4:-x} = 0 ] && dai=$3 || dai=x; ' +
        'case $dai in 1) ds=$(amixer -c 0 controls 2>/dev/null | grep name=.dnse.scene.info.$ | head -n 1 | cut -d, -f1); sc=x; ' +
        'case ${ds:-x} in numid=[0-9]*) set -- x $(amixer -c 0 cget $ds 2>/dev/null | grep :.values= | tail -n 1); sc=${3:-x} ;; esac; ' +
        'case $sc in values=0|values=0,*|x) sleep 0.15; busctl --timeout=1 call org.tizen.tv.avoc /org/tizen/tv/avoc org.tizen.tv.avoc.AvOutputControl SetAiAudioSceneBased ii 1 0 >/dev/null 2>&1 || true ;; esac ;; esac ;; esac; true';
}

function restoreCommand() {
    return 'amixer -c 0 cset "name=main out mute" on >/dev/null 2>&1 || true; amixer -c 0 cset "name=main out source disconnect" 0 >/dev/null 2>&1 || true; ' + restoreTvDspSnippet();
}

function restoreIfDec1Command() {
    return 'DEC1=$(amixer -c 0 cget "name=main out source select" 2>/dev/null | grep "MULTIMEDIA DEC1" | cut -d# -f2 | cut -d" " -f1); if amixer -c 0 cget "name=main out source select" 2>/dev/null | grep -q "values=${DEC1:-11}$"; then amixer -c 0 cset "name=main out mute" on >/dev/null 2>&1 || true; amixer -c 0 cset "name=main out source disconnect" 0 >/dev/null 2>&1 || true; ' + restoreTvDspSnippet() + '; fi';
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
    restoreTvDspSnippet: restoreTvDspSnippet,
    restoreCommand: restoreCommand,
    restoreIfDec1Command: restoreIfDec1Command,
    readStatusCommand: readStatusCommand,
    parseStatus: parseStatus
};
