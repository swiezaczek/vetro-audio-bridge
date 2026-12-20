'use strict';

var DEFAULTS = {
    enabled: true,
    soundMode: 'cinema',
    cinemaStyle: 'spatial-ai',
    nightStyle: 'deep',
    nightVolumeGuard: true,
    tvParityGainDb: 6,
    dialogBoostDb: 0,
    extraDialog: false,
    limiterEnabled: true,
    nightMode: false,
    earcDspMode: 'bit-exact',
    outputMode: 'auto-mch',
    tvDspGuardMode: 'full',
    fastRenderingMs: 60,
    vodBufferTuning: true,
    httpMaxRingBufferBytes: 67108864,
    httpBufferingTimeSec: 5.0,
    routeHttpToMuse: true,
    wrtDeviceProfile: false,
    ac3DialogBoost: true,
    eac3DialogBoost: false,
    hdmiPassthrough: false,
    hdmiPassthroughEdid: true,
    hwSpatialMode: 'off',
    hwSpatialAutoFallback: true,
    hwAudioDelayMs: 0
};

var VALID_SOUND_MODES = ['cinema', 'dialog', 'night', 'original'];
var VALID_CINEMA_STYLES = ['spatial-ai', 'spatial-smooth', 'amplify-3d', 'living-room', '3d-surround', 'pure'];
var VALID_NIGHT_STYLES = ['deep', 'spatial', 'gentle'];
var VALID_EARC_MODES = ['bit-exact', 'keep-dsp', 'force-dsp'];
var VALID_OUTPUT_MODES = ['auto-mch', 'stereo-downmix'];
var VALID_GUARD_MODES = ['full', 'keep-tone', 'off'];
var VALID_HW_SPATIAL_MODES = ['off', 'v2b-atmos', 'v14-hbr', 'v14-pcm512'];

function clampNumber(val, min, max, fallback) {
    var n = typeof val === 'number' ? val : Number(val);
    if (isNaN(n) || !isFinite(n)) return fallback;
    if (n < min) return min;
    if (n > max) return max;
    return n;
}

function normalize(raw) {
    raw = raw && typeof raw === 'object' ? raw : {};

    var soundMode = raw.soundMode !== undefined ? String(raw.soundMode) : '';
    if (VALID_SOUND_MODES.indexOf(soundMode) < 0) {
        if (raw.nightMode === true) {
            soundMode = 'night';
        } else if (raw.tvParityGainDb === 0 && raw.dialogBoostDb === 0 && !raw.extraDialog && raw.limiterEnabled === false) {
            soundMode = 'original';
        } else if (typeof raw.dialogBoostDb === 'number' && raw.dialogBoostDb >= 6) {
            soundMode = 'dialog';
        } else {
            soundMode = DEFAULTS.soundMode;
        }
    }

    var nightMode = soundMode === 'night';

    var cinemaStyle = String(raw.cinemaStyle || DEFAULTS.cinemaStyle);
    if (VALID_CINEMA_STYLES.indexOf(cinemaStyle) < 0) cinemaStyle = DEFAULTS.cinemaStyle;

    var nightStyle = String(raw.nightStyle || DEFAULTS.nightStyle);
    if (VALID_NIGHT_STYLES.indexOf(nightStyle) < 0) nightStyle = DEFAULTS.nightStyle;

    var earcMode = String(raw.earcDspMode || DEFAULTS.earcDspMode);
    if (VALID_EARC_MODES.indexOf(earcMode) < 0) earcMode = DEFAULTS.earcDspMode;

    var outputMode = String(raw.outputMode || DEFAULTS.outputMode);
    if (VALID_OUTPUT_MODES.indexOf(outputMode) < 0) outputMode = DEFAULTS.outputMode;

    var guardMode = String(raw.tvDspGuardMode || DEFAULTS.tvDspGuardMode);
    if (VALID_GUARD_MODES.indexOf(guardMode) < 0) guardMode = DEFAULTS.tvDspGuardMode;

    var hwSpatialMode = String(raw.hwSpatialMode || DEFAULTS.hwSpatialMode);
    if (hwSpatialMode === 'v2b-ms12') hwSpatialMode = 'v2b-atmos';
    if (VALID_HW_SPATIAL_MODES.indexOf(hwSpatialMode) < 0) hwSpatialMode = DEFAULTS.hwSpatialMode;

    var hwDelay = Math.round(clampNumber(
        raw.hwAudioDelayMs !== undefined ? raw.hwAudioDelayMs : DEFAULTS.hwAudioDelayMs,
        -150, 150, DEFAULTS.hwAudioDelayMs
    ));

    var fr = Math.round(clampNumber(
        raw.fastRenderingMs !== undefined ? raw.fastRenderingMs : DEFAULTS.fastRenderingMs,
        0, 80, DEFAULTS.fastRenderingMs
    ));

    return {
        enabled: raw.enabled !== false,
        soundMode: soundMode,
        cinemaStyle: cinemaStyle,
        nightStyle: nightStyle,
        nightVolumeGuard: raw.nightVolumeGuard !== false,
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
        nightMode: nightMode,
        earcDspMode: earcMode,
        outputMode: outputMode,
        tvDspGuardMode: guardMode,
        fastRenderingMs: fr,
        vodBufferTuning: raw.vodBufferTuning !== false,
        httpMaxRingBufferBytes: Math.round(clampNumber(
            raw.httpMaxRingBufferBytes !== undefined ? raw.httpMaxRingBufferBytes : DEFAULTS.httpMaxRingBufferBytes,
            5242880, 134217728, DEFAULTS.httpMaxRingBufferBytes
        )),
        httpBufferingTimeSec: Math.round(clampNumber(
            raw.httpBufferingTimeSec !== undefined ? raw.httpBufferingTimeSec : DEFAULTS.httpBufferingTimeSec,
            1.0, 15.0, DEFAULTS.httpBufferingTimeSec
        ) * 10) / 10,
        routeHttpToMuse: raw.routeHttpToMuse !== false,
        wrtDeviceProfile: raw.wrtDeviceProfile === true,
        ac3DialogBoost: raw.ac3DialogBoost !== false,
        eac3DialogBoost: raw.eac3DialogBoost === true,
        hdmiPassthrough: raw.hdmiPassthrough === true,
        hdmiPassthroughEdid: raw.hdmiPassthroughEdid !== false,
        hwSpatialMode: hwSpatialMode,
        hwSpatialAutoFallback: raw.hwSpatialAutoFallback !== false,
        hwAudioDelayMs: hwDelay
    };
}

function isExternalOutput(output) {
    if (!output) return false;
    if (typeof output === 'string') {
        var s = output.replace(/^\s+|\s+$/g, '').toLowerCase();
        return Boolean(s && s !== 'tv-speakers' && s !== 'unknown');
    }
    if (typeof output === 'object') {
        if (typeof output.speakerSelection === 'number' && isFinite(output.speakerSelection)) return output.speakerSelection !== 0;
        return Boolean(output.earcOn || output.arcOn || output.symphonyOn || output.wifiSymphonyTv || output.wifiConnected || output.btKernelOut || output.externalSpeaker);
    }
    return false;
}

// Sound mode presets are strictly independent of the Layer 0A `enabled` axis (never flip `enabled`)
// and 100% deterministic (no inherited fields from previous clicks).
function presetForId(id, opts) {
    opts = opts || {};
    var ext = isExternalOutput(opts.output);
    if (id === 'preset.cinema') {
        var pCin = { soundMode: 'cinema', tvParityGainDb: 6, dialogBoostDb: 0, extraDialog: false, limiterEnabled: true, nightMode: false };
        if (ext) pCin.earcDspMode = 'bit-exact';
        return pCin;
    }
    if (id === 'preset.dialog') {
        var pDialog = { soundMode: 'dialog', tvParityGainDb: 6, dialogBoostDb: 6, extraDialog: false, limiterEnabled: true, nightMode: false };
        if (ext) pDialog.earcDspMode = 'keep-dsp';
        return pDialog;
    }
    if (id === 'preset.maxdialog') {
        var pMax = { soundMode: 'dialog', tvParityGainDb: 6, dialogBoostDb: 9, extraDialog: false, limiterEnabled: true, nightMode: false };
        if (ext) pMax.earcDspMode = 'keep-dsp';
        return pMax;
    }
    if (id === 'preset.night') {
        var pNight = { soundMode: 'night', tvParityGainDb: 6, dialogBoostDb: 5, extraDialog: false, limiterEnabled: true, nightMode: true };
        if (ext) pNight.earcDspMode = 'keep-dsp';
        return pNight;
    }
    if (id === 'preset.original' || id === 'preset.bitexact') {
        return { soundMode: 'original', tvParityGainDb: 6, dialogBoostDb: 0, extraDialog: false, limiterEnabled: false, nightMode: false, earcDspMode: 'bit-exact' };
    }
    if (id === 'preset.off') {
        return { enabled: false };
    }
    return null;
}

function needsHelper(cfg) {
    return Boolean(cfg && (cfg.enabled || cfg.hdmiPassthrough));
}

function activePresetId(cfg) {
    cfg = normalize(cfg);
    if (!cfg.enabled) return 'preset.off';
    if (cfg.soundMode === 'original') return 'preset.original';
    if (cfg.soundMode === 'night') return 'preset.night';
    if (cfg.soundMode === 'dialog') {
        var effDlg = cfg.dialogBoostDb + (cfg.extraDialog ? 3 : 0);
        return effDlg >= 9 ? 'preset.maxdialog' : 'preset.dialog';
    }
    return 'preset.cinema';
}

module.exports = {
    DEFAULTS: DEFAULTS,
    VALID_SOUND_MODES: VALID_SOUND_MODES,
    VALID_CINEMA_STYLES: VALID_CINEMA_STYLES,
    VALID_NIGHT_STYLES: VALID_NIGHT_STYLES,
    VALID_EARC_MODES: VALID_EARC_MODES,
    VALID_OUTPUT_MODES: VALID_OUTPUT_MODES,
    VALID_GUARD_MODES: VALID_GUARD_MODES,
    VALID_HW_SPATIAL_MODES: VALID_HW_SPATIAL_MODES,
    isExternalOutput: isExternalOutput,
    needsHelper: needsHelper,
    normalize: normalize,
    presetForId: presetForId,
    activePresetId: activePresetId
};
