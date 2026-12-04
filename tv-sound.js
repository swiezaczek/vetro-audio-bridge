'use strict';

var AVOC_DEST = 'org.tizen.tv.avoc';
var AVOC_PATH = '/org/tizen/tv/avoc';
var AVOC_IFACE = 'org.tizen.tv.avoc.AvOutputControl';
var CACHE_TTL_MS = 1500;

var cacheState = null;
var cacheAt = 0;

function parseVconfInt(line) {
    var m = /value\s*=\s*(-?\d+)\b/.exec(String(line || ''));
    return m ? parseInt(m[1], 10) : null;
}

function parseAvocTwoInt(line) {
    var m = /^\s*[ui]{2}\s+(-?\d+)\s+(-?\d+)\b/.exec(String(line || ''));
    if (!m) return null;
    var val = parseInt(m[1], 10);
    var rc = parseInt(m[2], 10);
    return rc === 0 ? val : null;
}

function parseCheckSoundMode(line) {
    return /^\s*i\s+1\b/.test(String(line || ''));
}

function parseCheckAutoVolume(line) {
    return /^\s*ui\s+1\b/.test(String(line || ''));
}

function parseAlsaBool(line) {
    var m = /values=(on|off)\b/i.exec(String(line || ''));
    if (!m) return null;
    return m[1].toLowerCase() === 'on';
}

function buildSpeakerOutputCommand() {
    return [
        'echo "SPK|$(vconftool get file/private/sound/feature/SpeakerSelection 2>/dev/null)"',
        'echo "EARC|$(amixer -c 0 cget \'name=earc out enable\' 2>/dev/null | grep \': *values=\' | tail -n 1)"',
        'echo "ARC|$(amixer -c 0 cget \'name=arc out enable\' 2>/dev/null | grep \': *values=\' | tail -n 1)"'
    ].join('; ');
}

function parseSpeakerOutput(stdout) {
    var lines = String(stdout || '').split(/\r?\n/);
    var map = {};
    for (var i = 0; i < lines.length; i++) {
        var idx = lines[i].indexOf('|');
        if (idx > 0) {
            map[lines[i].slice(0, idx)] = lines[i].slice(idx + 1);
        }
    }
    var spk = parseVconfInt(map.SPK);
    var earcOn = parseAlsaBool(map.EARC);
    var arcOn = parseAlsaBool(map.ARC);
    var ok = spk !== null || earcOn !== null || arcOn !== null;
    var isExternal = (spk !== null && spk !== 0) || earcOn === true || arcOn === true;
    var isTvSpeaker = spk === 0 && earcOn !== true && arcOn !== true;
    return {
        ok: ok,
        speakerSelection: spk,
        earcOn: earcOn,
        arcOn: arcOn,
        isExternal: isExternal,
        isTvSpeaker: isTvSpeaker
    };
}

function readSpeakerOutput(execFn) {
    if (typeof execFn !== 'function') {
        return Promise.resolve({ ok: false, speakerSelection: null, earcOn: null, arcOn: null, isExternal: false, isTvSpeaker: false });
    }
    return Promise.resolve().then(function () {
        return execFn(buildSpeakerOutputCommand(), 3000);
    }).then(function (r) {
        return parseSpeakerOutput(r && r.stdout);
    }, function () {
        return { ok: false, speakerSelection: null, earcOn: null, arcOn: null, isExternal: false, isTvSpeaker: false };
    });
}

function buildReadCommand() {
    var base = 'busctl --timeout=2 call ' + AVOC_DEST + ' ' + AVOC_PATH + ' ' + AVOC_IFACE + ' ';
    return [
        'echo "SPK|$(vconftool get file/private/sound/feature/SpeakerSelection 2>/dev/null)"',
        'echo "EARC|$(amixer -c 0 cget \'name=earc out enable\' 2>/dev/null | grep \': *values=\' | tail -n 1)"',
        'echo "ARC|$(amixer -c 0 cget \'name=arc out enable\' 2>/dev/null | grep \': *values=\' | tail -n 1)"',
        'echo "SM|$(' + base + 'GetSoundMode u 0 2>/dev/null)"',
        'echo "AV|$(' + base + 'GetAutoVolume u 0 2>/dev/null)"',
        'echo "AI|$(' + base + 'GetAiAudioSceneBased 2>/dev/null)"',
        'echo "CHK_SM|$(' + base + 'CheckSoundMode 2>/dev/null)"',
        'echo "CHK_AV|$(' + base + 'CheckAutoVolume 2>/dev/null)"'
    ].join('; ');
}

function parseReadOutput(stdout) {
    var lines = String(stdout || '').split(/\r?\n/);
    var map = {};
    for (var i = 0; i < lines.length; i++) {
        var idx = lines[i].indexOf('|');
        if (idx > 0) {
            map[lines[i].slice(0, idx)] = lines[i].slice(idx + 1);
        }
    }
    var spk = parseVconfInt(map.SPK);
    var earcOn = parseAlsaBool(map.EARC);
    var arcOn = parseAlsaBool(map.ARC);
    var sm = parseAvocTwoInt(map.SM);
    var av = parseAvocTwoInt(map.AV);
    var ai = parseAvocTwoInt(map.AI);
    var smEdit = parseCheckSoundMode(map.CHK_SM);
    var avEdit = parseCheckAutoVolume(map.CHK_AV);
    var isExternal = (spk !== null && spk !== 0) || earcOn === true || arcOn === true;
    var isTvSpeaker = spk === 0 && earcOn !== true && arcOn !== true;
    var ok = isExternal || (spk === 0 && sm !== null && av !== null);
    return {
        ok: ok,
        speakerSelection: spk,
        earcOn: earcOn,
        arcOn: arcOn,
        isTvSpeaker: isTvSpeaker,
        soundMode: sm,
        autoVolume: av,
        aiAudioSceneBased: ai,
        soundModeEditable: smEdit,
        autoVolumeEditable: avEdit
    };
}

function clearCache() {
    cacheState = null;
    cacheAt = 0;
}

function readTvSound(execFn, opts) {
    var force = Boolean(opts && opts.force);
    var now = Date.now();
    if (!force && cacheState && (now - cacheAt) < CACHE_TTL_MS) {
        return Promise.resolve(cacheState);
    }
    if (typeof execFn !== 'function') {
        return Promise.resolve({ ok: false, speakerSelection: null, earcOn: null, arcOn: null, isTvSpeaker: false, soundMode: null, autoVolume: null, aiAudioSceneBased: null, soundModeEditable: false, autoVolumeEditable: false });
    }
    return Promise.resolve().then(function () {
        return execFn(buildReadCommand(), 4000);
    }).then(function (r) {
        var parsed = parseReadOutput(r && r.stdout);
        if (parsed.ok) {
            cacheState = parsed;
            cacheAt = Date.now();
        }
        return parsed;
    }, function () {
        return { ok: false, speakerSelection: null, earcOn: null, arcOn: null, isTvSpeaker: false, soundMode: null, autoVolume: null, aiAudioSceneBased: null, soundModeEditable: false, autoVolumeEditable: false };
    });
}

function setTvSoundMode(execFn, mode) {
    if (mode !== 1 && mode !== 5) {
        return Promise.resolve({ ok: false, note: 'Unsupported sound mode' });
    }
    if (typeof execFn !== 'function') {
        return Promise.resolve({ ok: false, note: 'exec unavailable' });
    }
    clearCache();
    var base = 'busctl --timeout=2 call ' + AVOC_DEST + ' ' + AVOC_PATH + ' ' + AVOC_IFACE + ' ';
    var cmd = base + 'SetSoundMode uu ' + mode + ' 1 >/dev/null 2>&1; ' +
        'echo "SM0|$(' + base + 'GetSoundMode u 0 2>/dev/null)"; ' +
        'echo "SM1|$(' + base + 'GetSoundMode u 1 2>/dev/null)"';
    return Promise.resolve().then(function () {
        return execFn(cmd, 5000);
    }).then(function (r) {
        var lines = String((r && r.stdout) || '').split(/\r?\n/);
        var map = {};
        for (var i = 0; i < lines.length; i++) {
            var idx = lines[i].indexOf('|');
            if (idx > 0) map[lines[i].slice(0, idx)] = lines[i].slice(idx + 1);
        }
        var liveMode = parseAvocTwoInt(map.SM0);
        var dbMode = parseAvocTwoInt(map.SM1);
        var ok = liveMode === mode && dbMode === mode;
        return {
            ok: ok,
            soundMode: liveMode,
            dbSoundMode: dbMode,
            note: ok ? '' : 'TV sound mode did not change'
        };
    }, function () {
        return { ok: false, soundMode: null, dbSoundMode: null, note: 'TV sound mode failed' };
    });
}

function toggleTvAutoVolume(execFn, currentVal) {
    if (typeof execFn !== 'function') {
        return Promise.resolve({ ok: false, note: 'exec unavailable' });
    }
    clearCache();
    var next = currentVal === 1 ? 0 : 1;
    var boolStr = next === 1 ? '1' : '0';
    var base = 'busctl --timeout=2 call ' + AVOC_DEST + ' ' + AVOC_PATH + ' ' + AVOC_IFACE + ' ';
    var cmd = base + 'SetAutoVolume uu ' + next + ' 1 >/dev/null 2>&1; ' +
        'vconftool set -t bool -f db/menu/user_set/auto_volume ' + boolStr + ' >/dev/null 2>&1 || true; ' +
        'echo "AV0|$(' + base + 'GetAutoVolume u 0 2>/dev/null)"; ' +
        'echo "AV1|$(' + base + 'GetAutoVolume u 1 2>/dev/null)"';
    return Promise.resolve().then(function () {
        return execFn(cmd, 5000);
    }).then(function (r) {
        var lines = String((r && r.stdout) || '').split(/\r?\n/);
        var map = {};
        for (var i = 0; i < lines.length; i++) {
            var idx = lines[i].indexOf('|');
            if (idx > 0) map[lines[i].slice(0, idx)] = lines[i].slice(idx + 1);
        }
        var liveAv = parseAvocTwoInt(map.AV0);
        var dbAv = parseAvocTwoInt(map.AV1);
        var ok = liveAv === next && dbAv === next;
        return {
            ok: ok,
            autoVolume: liveAv,
            dbAutoVolume: dbAv,
            note: ok ? '' : 'Auto Volume did not change'
        };
    }, function () {
        return { ok: false, autoVolume: null, dbAutoVolume: null, note: 'Auto Volume failed' };
    });
}

function buildIdleTvCard(state) {
    if (!state || !state.ok) {
        return { rows: [], note: 'TV sound unavailable', choosable: false };
    }
    if (!state.isTvSpeaker) {
        return { rows: [], note: 'External audio', choosable: false };
    }
    var rows = [];
    if (state.soundModeEditable) {
        rows.push({ id: 'tv-sound-standard', label: 'Standard', value: '', ticked: state.soundMode === 1 });
        rows.push({ id: 'tv-sound-amplify', label: 'Amplify', value: '', ticked: state.soundMode === 5 });
    }
    if (state.autoVolumeEditable) {
        rows.push({ id: 'tv-auto-volume', label: 'Auto Volume', value: state.autoVolume === 1 ? 'On' : 'Off', ticked: false });
    }
    if (!rows.length) {
        return { rows: [], note: 'Locked by TV', choosable: false };
    }
    return {
        rows: rows,
        note: 'TV speakers',
        choosable: true
    };
}

module.exports = {
    CACHE_TTL_MS: CACHE_TTL_MS,
    buildReadCommand: buildReadCommand,
    parseReadOutput: parseReadOutput,
    buildSpeakerOutputCommand: buildSpeakerOutputCommand,
    parseSpeakerOutput: parseSpeakerOutput,
    parseAlsaBool: parseAlsaBool,
    parseCheckSoundMode: parseCheckSoundMode,
    parseCheckAutoVolume: parseCheckAutoVolume,
    clearCache: clearCache,
    readTvSound: readTvSound,
    readSpeakerOutput: readSpeakerOutput,
    setTvSoundMode: setTvSoundMode,
    toggleTvAutoVolume: toggleTvAutoVolume,
    buildIdleTvCard: buildIdleTvCard
};
