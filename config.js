'use strict';

var DEFAULTS = {
    enabled: true,
    tvParityGainDb: 6,
    dialogBoostDb: 0,
    extraDialog: false,
    limiterEnabled: true,
    nightMode: false,
    earcDspMode: 'bit-exact',
    outputMode: 'auto-mch',
    tvDspGuardMode: 'full',
    fastRenderingMs: 40,
    vodBufferTuning: true,
    httpMaxRingBufferBytes: 33554432,
    httpBufferingTimeSec: 3.0,
    routeHttpToMuse: true,
    wrtDeviceProfile: false
};

var VALID_EARC_MODES = ['bit-exact', 'keep-dsp', 'force-dsp'];
var VALID_OUTPUT_MODES = ['auto-mch', 'stereo-downmix'];
var VALID_GUARD_MODES = ['full', 'keep-tone', 'off'];

function clampNumber(val, min, max, fallback) {
    var n = typeof val === 'number' ? val : Number(val);
    if (isNaN(n) || !isFinite(n)) return fallback;
    if (n < min) return min;
    if (n > max) return max;
    return n;
}

function normalize(raw) {
    raw = raw && typeof raw === 'object' ? raw : {};
    var earcMode = String(raw.earcDspMode || DEFAULTS.earcDspMode);
    if (VALID_EARC_MODES.indexOf(earcMode) < 0) earcMode = DEFAULTS.earcDspMode;

    var outputMode = String(raw.outputMode || DEFAULTS.outputMode);
    if (VALID_OUTPUT_MODES.indexOf(outputMode) < 0) outputMode = DEFAULTS.outputMode;

    var guardMode = String(raw.tvDspGuardMode || DEFAULTS.tvDspGuardMode);
    if (VALID_GUARD_MODES.indexOf(guardMode) < 0) guardMode = DEFAULTS.tvDspGuardMode;

    var fr = Math.round(clampNumber(
        raw.fastRenderingMs !== undefined ? raw.fastRenderingMs : DEFAULTS.fastRenderingMs,
        0, 80, DEFAULTS.fastRenderingMs
    ));

    return {
        enabled: raw.enabled !== false,
        tvParityGainDb: Math.round(clampNumber(
            raw.tvParityGainDb !== undefined ? raw.tvParityGainDb : DEFAULTS.tvParityGainDb,
            0, 9, DEFAULTS.tvParityGainDb
        ) * 10) / 10,
        dialogBoostDb: Math.round(clampNumber(
            raw.dialogBoostDb !== undefined ? raw.dialogBoostDb : DEFAULTS.dialogBoostDb,
            0, 9, DEFAULTS.dialogBoostDb
        ) * 10) / 10,
        extraDialog: raw.extraDialog === true,
        limiterEnabled: raw.limiterEnabled !== false,
        nightMode: raw.nightMode === true,
        earcDspMode: earcMode,
        outputMode: outputMode,
        tvDspGuardMode: guardMode,
        fastRenderingMs: fr,
        vodBufferTuning: raw.vodBufferTuning !== false,
        httpMaxRingBufferBytes: Math.round(clampNumber(
            raw.httpMaxRingBufferBytes !== undefined ? raw.httpMaxRingBufferBytes : DEFAULTS.httpMaxRingBufferBytes,
            5242880, 67108864, DEFAULTS.httpMaxRingBufferBytes
        )),
        httpBufferingTimeSec: Math.round(clampNumber(
            raw.httpBufferingTimeSec !== undefined ? raw.httpBufferingTimeSec : DEFAULTS.httpBufferingTimeSec,
            1.0, 10.0, DEFAULTS.httpBufferingTimeSec
        ) * 10) / 10,
        routeHttpToMuse: raw.routeHttpToMuse !== false,
        wrtDeviceProfile: raw.wrtDeviceProfile === true
    };
}

function isExternalOutput(output) {
    if (!output) return false;
    if (typeof output === 'string') {
        var s = output.replace(/^\s+|\s+$/g, '').toLowerCase();
        return Boolean(s && s !== 'tv-speakers' && s !== 'unknown');
    }
    if (typeof output === 'object') {
        return Boolean(output.earcOn || output.arcOn || output.symphonyOn || output.wifiConnected || output.btKernelOut || output.externalSpeaker);
    }
    return false;
}

function presetForId(id, opts) {
    opts = opts || {};
    var ext = isExternalOutput(opts.output);
    if (id === 'preset.cinema') {
        return { enabled: true, tvParityGainDb: 6, dialogBoostDb: 0, limiterEnabled: true, nightMode: false };
    }
    if (id === 'preset.dialog') {
        var pDialog = { enabled: true, tvParityGainDb: 6, dialogBoostDb: 6, limiterEnabled: true, nightMode: false };
        if (ext) pDialog.earcDspMode = 'keep-dsp';
        return pDialog;
    }
    if (id === 'preset.night') {
        var pNight = { enabled: true, tvParityGainDb: 3, dialogBoostDb: 3, limiterEnabled: true, nightMode: true };
        if (ext) pNight.earcDspMode = 'keep-dsp';
        return pNight;
    }
    if (id === 'preset.bitexact') {
        return { enabled: true, tvParityGainDb: 0, dialogBoostDb: 0, extraDialog: false, limiterEnabled: false, nightMode: false, earcDspMode: 'bit-exact' };
    }
    if (id === 'preset.off') {
        return { enabled: false };
    }
    return null;
}

function activePresetId(cfg, output) {
    cfg = normalize(cfg);
    if (!cfg.enabled) return 'preset.off';
    if (isExternalOutput(output) && cfg.earcDspMode === 'bit-exact') return 'preset.bitexact';
    if (cfg.nightMode) return 'preset.night';
    if (cfg.tvParityGainDb === 0 && cfg.dialogBoostDb === 0 && !cfg.extraDialog && !cfg.limiterEnabled) return 'preset.bitexact';
    if (cfg.dialogBoostDb >= 6) return 'preset.dialog';
    return 'preset.cinema';
}

module.exports = {
    DEFAULTS: DEFAULTS,
    VALID_EARC_MODES: VALID_EARC_MODES,
    VALID_OUTPUT_MODES: VALID_OUTPUT_MODES,
    VALID_GUARD_MODES: VALID_GUARD_MODES,
    isExternalOutput: isExternalOutput,
    normalize: normalize,
    presetForId: presetForId,
    activePresetId: activePresetId
};
