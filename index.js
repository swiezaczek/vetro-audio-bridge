'use strict';

var fs = require('fs');
var os = require('os');
var path = require('path');
var address = require('./address.js');
var daemonLib = require('./daemon.js');
var httpApi = require('./http-api.js');
var ui = require('./ui.js');
var debugExport = require('./debug-export.js');
var tvSound = require('./tv-sound.js');

var VERSION = '0.2.0-beta.1';
var MAX_BODY = 16384;
var DEBUG_TTL_MS = 4 * 3600 * 1000;

module.exports = function (ctx) {
    ctx = ctx || {};

    function readConfig() {
        var raw = null;
        try {
            if (ctx.config && typeof ctx.config.get === 'function') raw = ctx.config.get();
        } catch (e) { raw = null; }
        return raw && typeof raw === 'object' ? raw : {};
    }

    function writeConfig(patch) {
        var cur = readConfig();
        var next = {};
        var keys = Object.keys(cur);
        for (var i = 0; i < keys.length; i++) next[keys[i]] = cur[keys[i]];
        var pKeys = Object.keys(patch || {});
        for (var j = 0; j < pKeys.length; j++) next[pKeys[j]] = patch[pKeys[j]];
        if (ctx.config && typeof ctx.config.set === 'function') {
            try { ctx.config.set(next); } catch (e) { log('config save failed: ' + (e && e.message || e)); }
        }
        return next;
    }

    function readText(file) {
        try { return fs.readFileSync(file, 'utf8'); } catch (e) { return ''; }
    }

    var cfg = readConfig();
    var port = typeof cfg.port === 'number' && cfg.port % 1 === 0 && cfg.port >= 1024 && cfg.port < 65536
        ? cfg.port : httpApi.DEFAULT_PORT;
    var enabled = cfg.enabled !== false;
    var mode = address.chooseMode(cfg.proxy, address.tizenMajor(readText('/etc/tizen-release')));
    var bindHost = mode === 'lan' ? '0.0.0.0' : '127.0.0.1';
    var logs = [];
    var shardEvents = [];
    var manualSnapshots = [];
    var lastExportMeta = null;
    var running = false;
    var lastError = null;
    var queue = Promise.resolve();
    var retryDelays = Array.isArray(ctx.platformRetryDelays)
        ? ctx.platformRetryDelays
        : [3000, 5000, 10000, 15000, 30000, 60000];
    var platformRetryTimer = null;
    var platformRetryAttempt = 0;

    function clearPlatformRetry() {
        if (platformRetryTimer) {
            clearTimeout(platformRetryTimer);
            platformRetryTimer = null;
        }
        platformRetryAttempt = 0;
    }

    function schedulePlatformRetry() {
        if (!running || typeof daemon.needsPlatformRetry !== 'function' || !daemon.needsPlatformRetry()) return;
        if (platformRetryTimer) return;
        if (platformRetryAttempt >= retryDelays.length + 4) return;
        var delayMs = retryDelays[Math.min(platformRetryAttempt, retryDelays.length - 1)];
        platformRetryAttempt++;
        platformRetryTimer = setTimeout(function () {
            platformRetryTimer = null;
            if (!running) return;
            daemon.platformCheck().catch(function () {}).then(function () {
                if (running && daemon.needsPlatformRetry()) {
                    schedulePlatformRetry();
                } else {
                    clearPlatformRetry();
                    if (running && idleAudioState.updatedAt === 0) {
                        probeIdleSpeakerForVisibility();
                    }
                }
            });
        }, delayMs);
        if (platformRetryTimer && platformRetryTimer.unref) platformRetryTimer.unref();
    }

    function displayHost() {
        return mode === 'lan' ? (address.lanAddress(os.networkInterfaces()) || '127.0.0.1') : '127.0.0.1';
    }

    function noop() {}
    function serial(fn) {
        var p = queue.then(fn, fn);
        queue = p.then(noop, noop);
        return p;
    }

    function log(msg) {
        logs.push(new Date().toISOString().slice(11, 19) + ' ' + msg);
        if (logs.length > 80) logs.shift();
    }

    function recordShardEvent(cat, evt, data) {
        var entry = {
            tsUtc: new Date().toISOString(),
            cat: String(cat || 'shard'),
            evt: String(evt || 'event'),
            data: data || null
        };
        shardEvents.push(entry);
        if (shardEvents.length > 200) shardEvents.shift();
        var cfgNow = normalizedConfig();
        if (cfgNow.debugMode && typeof daemon.getRuntimeDir === 'function') {
            var rt = daemon.getRuntimeDir();
            if (rt) debugExport.appendShardEvent(rt, entry);
        }
    }

    function normalizedConfig() {
        var c = readConfig();
        var outMode = c.outputMode === 'stereo-downmix' ? 'stereo-downmix' : 'auto-mch';
        var avOffset = typeof c.avOffsetMs === 'number' && isFinite(c.avOffsetMs)
            ? Math.max(-1000, Math.min(1000, Math.round(c.avOffsetMs))) : 0;
        var gainTrim = typeof c.gainTrimDb === 'number' && isFinite(c.gainTrimDb)
            ? Math.max(-10, Math.min(10, Math.round(c.gainTrimDb))) : 0;
        var dialogBoost = typeof c.dialogBoostDb === 'number' && isFinite(c.dialogBoostDb)
            ? Math.max(0, Math.min(9, Math.round(c.dialogBoostDb))) : 0;
        var nightMode = (c.nightMode === 'light' || c.nightMode === 'strong') ? c.nightMode : 'off';
        var earcDspMode = (c.earcDspMode === 'keep-dsp' || c.earcDspMode === 'off') ? c.earcDspMode : 'bit-exact';
        var tvDspGuard = (c.tvDspGuard === 'keep-tone' || c.tvDspGuard === 'off') ? c.tvDspGuard : 'full';
        var smartCardMode = c.smartCardMode !== false;
        var idleSec = typeof c.idleTimeoutSec === 'number' && isFinite(c.idleTimeoutSec)
            ? Math.max(10, Math.min(3600, Math.round(c.idleTimeoutSec))) : 60;
        var rawDebug = Boolean(c.debugMode);
        var debugUntilMs = typeof c.debugUntilMs === 'number' && isFinite(c.debugUntilMs) ? c.debugUntilMs : 0;
        var now = Date.now();
        var debugActive = rawDebug && (debugUntilMs <= 0 || now < debugUntilMs);
        var debugRemainingSec = debugActive && debugUntilMs > now ? Math.max(0, Math.round((debugUntilMs - now) / 1000)) : 0;
        return {
            enabled: c.enabled !== false,
            outputMode: outMode,
            avOffsetMs: avOffset,
            gainTrimDb: gainTrim,
            dialogBoostDb: dialogBoost,
            nightMode: nightMode,
            earcDspMode: earcDspMode,
            tvDspGuard: tvDspGuard,
            smartCardMode: smartCardMode,
            idleTimeoutSec: idleSec,
            debugMode: debugActive,
            debugUntilMs: debugActive ? debugUntilMs : 0,
            debugRemainingSec: debugRemainingSec,
            port: port
        };
    }

    var PRESETS = [
        { id: 'preset-standard', label: 'Standard', baseDialogDb: 0, nightMode: 'off', bitExact: false },
        { id: 'preset-cinema', label: 'Cinema', baseDialogDb: 3, nightMode: 'light', bitExact: false },
        { id: 'preset-night', label: 'Night', baseDialogDb: 3, nightMode: 'strong', bitExact: false },
        { id: 'preset-bit-exact', label: 'Bit-Exact', baseDialogDb: 0, nightMode: 'off', bitExact: true }
    ];

    function findPreset(rowId) {
        for (var i = 0; i < PRESETS.length; i++) {
            if (PRESETS[i].id === rowId) return PRESETS[i];
        }
        return null;
    }

    function baseDialogForNightMode(nm) {
        return (nm === 'light' || nm === 'strong') ? 3 : 0;
    }

    function isPureBitExact(cfgNow) {
        return cfgNow.gainTrimDb === -10 && cfgNow.dialogBoostDb === 0 && cfgNow.nightMode === 'off';
    }

    function activePresetObj(cfgNow) {
        if (isPureBitExact(cfgNow)) {
            return findPreset('preset-bit-exact');
        }
        if (cfgNow.gainTrimDb < 0) return null;
        for (var i = 0; i < PRESETS.length; i++) {
            var p = PRESETS[i];
            if (!p.bitExact && cfgNow.nightMode === p.nightMode &&
                (cfgNow.dialogBoostDb === p.baseDialogDb || cfgNow.dialogBoostDb === p.baseDialogDb + 3)) {
                return p;
            }
        }
        return null;
    }

    function activePresetId(cfgNow) {
        var p = activePresetObj(cfgNow);
        return p ? p.id : null;
    }

    function dialogExtraValue(cfgNow) {
        if (isPureBitExact(cfgNow)) return 'Off';
        var dlg = cfgNow.dialogBoostDb || 0;
        var base = baseDialogForNightMode(cfgNow.nightMode);
        return dlg > base ? 'On' : 'Off';
    }

    function isExtBitExact(cfgNow) {
        if (cfgNow.earcDspMode === 'bit-exact') return true;
        if (isPureBitExact(cfgNow)) return true;
        if (cfgNow.earcDspMode === 'keep-dsp' && cfgNow.nightMode === 'off' && (cfgNow.dialogBoostDb || 0) === 0) return true;
        return false;
    }

    function activeExtPresetId(cfgNow) {
        if (isExtBitExact(cfgNow)) return 'preset-bit-exact';
        if (cfgNow.earcDspMode !== 'keep-dsp') return null;
        if (cfgNow.nightMode === 'light' && (cfgNow.dialogBoostDb === 3 || cfgNow.dialogBoostDb === 6)) return 'preset-cinema';
        if (cfgNow.nightMode === 'strong' && (cfgNow.dialogBoostDb === 3 || cfgNow.dialogBoostDb === 6)) return 'preset-night';
        return null;
    }

    function extDialogExtraValue(cfgNow) {
        if (isExtBitExact(cfgNow)) return 'Off';
        var dlg = cfgNow.dialogBoostDb || 0;
        var base = baseDialogForNightMode(cfgNow.nightMode);
        return dlg > base ? 'On' : 'Off';
    }

    function shortCodecName(track) {
        var name = String((track && track.codecName) || '').toLowerCase();
        var family = String((track && track.codecFamily) || '').toLowerCase();
        if (name === 'truehd' || family === 'truehd') return 'TrueHD';
        if (name === 'dca' || name === 'dts' || family === 'dts') return 'DTS-HD';
        if (name === 'mlp' || family === 'mlp') return 'MLP';
        if (name === 'flac' || family === 'flac') return 'FLAC';
        if (name.indexOf('pcm_') === 0 || family === 'pcm') return 'PCM';
        if (!name) return 'Audio';
        var up = name.toUpperCase();
        return up.length > 6 ? up.slice(0, 6) : up;
    }

    function shortChannelLabel(track) {
        var ch = track && typeof track.channels === 'number' ? track.channels : 0;
        if (ch >= 8) return '7.1';
        if (ch === 6) return '5.1';
        if (ch === 2) return '2.0';
        if (ch === 1) return '1.0';
        return ch > 0 ? (ch + 'ch') : '';
    }

    function buildCardNote(st, cfgNow, srvStats) {
        if (!enabled) return 'Off';
        var pr = st.platformReport;
        var transient = typeof daemon.needsPlatformRetry === 'function' && daemon.needsPlatformRetry();
        if (pr && !pr.supported) {
            return transient ? 'Checking...' : 'Unsupported';
        }
        if (!running) return 'Stopped';
        if (!srvStats || !srvStats.listening) return 'Port error';

        var trim = cfgNow.gainTrimDb || 0;
        var pureBe = isPureBitExact(cfgNow);
        var ses = st.activeSession;
        if (ses && ses.track) {
            var isExt = isSessionExternalAudio(st);
            var earcBitExact = Boolean(ses.earcActive) && (typeof ses.bitExactActive === 'boolean'
                ? ses.bitExactActive
                : cfgNow.earcDspMode === 'bit-exact');
            if (earcBitExact) {
                return 'eARC Bit-Exact';
            }
            if (isExt && Boolean(ses.arcActive) && (typeof ses.bitExactActive === 'boolean'
                ? ses.bitExactActive
                : cfgNow.earcDspMode === 'bit-exact')) {
                return 'ARC Bit-Exact';
            }
            var codec = shortCodecName(ses.track);
            var ch = shortChannelLabel(ses.track);
            var base = ch ? (codec + ' ' + ch) : codec;
            var trimBypassed = isExt && cfgNow.earcDspMode !== 'off';
            var suffix = trimBypassed
                ? ''
                : (trim > 0 ? (' +' + trim + 'dB') : (trim < 0 && !pureBe ? (' ' + trim + 'dB') : ''));
            var full = base + suffix;
            return full.length <= 20 ? full : base.slice(0, 20);
        }

        if (st.lastAlsa && st.lastAlsa.earcEnabled === 'on' && cfgNow.earcDspMode === 'bit-exact') {
            return 'eARC Bit-Exact';
        }
        if (trim > 0) return 'Ready (+' + trim + ' dB)';
        if (trim < 0 && !pureBe) return 'Ready (' + trim + ' dB)';
        return 'Ready';
    }

    var supportsCardVisibility = typeof ctx.setCardVisible === 'function';
    var speakerPollMs = typeof ctx.speakerPollMs === 'number' && ctx.speakerPollMs >= 20 ? ctx.speakerPollMs : 15000;
    var idleSpeakerTimer = null;
    var idleSpeakerInFlight = false;
    var lastReportedVisible = null;
    var idleAudioState = {
        speakerSelection: null,
        earcOn: null,
        arcOn: null,
        updatedAt: 0
    };

    function isIdleExternalAudio(st) {
        if (idleAudioState.speakerSelection !== null && idleAudioState.speakerSelection !== 0) return true;
        if (idleAudioState.earcOn === true || idleAudioState.arcOn === true) return true;
        if (idleAudioState.earcOn === null && idleAudioState.arcOn === null && st && st.lastAlsa) {
            if (st.lastAlsa.earcEnabled === 'on' || st.lastAlsa.arcEnabled === 'on') return true;
        }
        return false;
    }

    function isSessionHardwareProbed(ses) {
        if (!ses || typeof ses !== 'object') return false;
        if (ses.earcActive === true || ses.arcActive === true || ses.externalAudioActive === true) return true;
        if (ses.standaloneTvSpeakers === true) return true;
        if (typeof ses.speakerSelection === 'number' && ses.speakerSelection >= 0) return true;
        if (typeof ses.speakerSelection === 'number' && ses.speakerSelection < 0) return false;
        return ses.earcActive === false || ses.arcActive === false || ses.externalAudioActive === false;
    }

    function isSessionExternalAudio(st) {
        var ses = st && st.activeSession;
        if (!ses) return false;
        if (ses.earcActive === true || ses.arcActive === true || ses.externalAudioActive === true) return true;
        if (typeof ses.speakerSelection === 'number' && ses.speakerSelection > 0) return true;
        if (!isSessionHardwareProbed(ses)) {
            if (idleAudioState.speakerSelection !== null && idleAudioState.speakerSelection !== 0) return true;
            if (idleAudioState.earcOn === true || idleAudioState.arcOn === true) return true;
        }
        return false;
    }

    function updateIdleAudioFromTvSound(tvState) {
        if (!tvState || !tvState.ok) return;
        if (tvState.speakerSelection !== null && tvState.speakerSelection !== undefined) {
            idleAudioState.speakerSelection = tvState.speakerSelection;
        }
        if (tvState.earcOn !== null && tvState.earcOn !== undefined) {
            idleAudioState.earcOn = tvState.earcOn;
        }
        if (tvState.arcOn !== null && tvState.arcOn !== undefined) {
            idleAudioState.arcOn = tvState.arcOn;
        }
        idleAudioState.updatedAt = Date.now();
    }

    function updateIdleAudioFromSpeakerProbe(probe) {
        if (!probe || !probe.ok) return;
        if (probe.speakerSelection !== null) idleAudioState.speakerSelection = probe.speakerSelection;
        if (probe.earcOn !== null) idleAudioState.earcOn = probe.earcOn;
        if (probe.arcOn !== null) idleAudioState.arcOn = probe.arcOn;
        idleAudioState.updatedAt = Date.now();
    }

    function updateIdleAudioFromAlsa(al) {
        if (!al || typeof al !== 'object') return;
        var changed = false;
        if (typeof al.speakerSelection === 'number' && al.speakerSelection >= 0) {
            idleAudioState.speakerSelection = al.speakerSelection;
            changed = true;
        }
        if (al.earcEnabled === 'on' || al.earcEnabled === 'off') {
            idleAudioState.earcOn = al.earcEnabled === 'on';
            changed = true;
        }
        if (al.arcEnabled === 'on' || al.arcEnabled === 'off') {
            idleAudioState.arcOn = al.arcEnabled === 'on';
            changed = true;
        }
        if (changed) idleAudioState.updatedAt = Date.now();
    }

    function updateIdleAudioFromEndedSession(prevSes) {
        if (!isSessionHardwareProbed(prevSes)) return;
        var changed = false;
        if (typeof prevSes.speakerSelection === 'number' && prevSes.speakerSelection >= 0) {
            idleAudioState.speakerSelection = prevSes.speakerSelection;
            changed = true;
        }
        if (prevSes.earcActive === true) {
            idleAudioState.earcOn = true;
            changed = true;
        } else if (prevSes.earcActive === false && idleAudioState.earcOn === true) {
            idleAudioState.earcOn = false;
            changed = true;
        }
        if (prevSes.arcActive === true) {
            idleAudioState.arcOn = true;
            changed = true;
        } else if (prevSes.arcActive === false && idleAudioState.arcOn === true) {
            idleAudioState.arcOn = false;
            changed = true;
        }
        if (prevSes.standaloneTvSpeakers === true && prevSes.earcActive !== true && prevSes.arcActive !== true) {
            idleAudioState.speakerSelection = 0;
            idleAudioState.earcOn = false;
            idleAudioState.arcOn = false;
            changed = true;
        }
        if (changed) idleAudioState.updatedAt = Date.now();
    }

    function syncCardVisibility() {
        if (!supportsCardVisibility) return;
        var cfgNow = normalizedConfig();
        var st = daemon ? daemon.getState() : null;
        var hasSession = Boolean(st && st.activeSession);
        var visible;
        if (hasSession) {
            visible = true;
        } else if (!cfgNow.smartCardMode) {
            visible = false;
        } else if (!enabled) {
            visible = true;
        } else {
            visible = !isIdleExternalAudio(st);
        }
        if (lastReportedVisible === visible) return;
        lastReportedVisible = visible;
        try { ctx.setCardVisible(visible); } catch (e) {}
    }

    function clearIdleSpeakerPoll() {
        if (idleSpeakerTimer) {
            clearInterval(idleSpeakerTimer);
            idleSpeakerTimer = null;
        }
    }

    function probeIdleSpeakerForVisibility() {
        if (!supportsCardVisibility || !running || !enabled || idleSpeakerInFlight) {
            return Promise.resolve();
        }
        var cfgNow = normalizedConfig();
        var st = daemon ? daemon.getState() : null;
        if (!cfgNow.smartCardMode || (st && st.activeSession)) {
            return Promise.resolve();
        }
        idleSpeakerInFlight = true;
        return tvSound.readSpeakerOutput(ctx.execute).then(function (probe) {
            idleSpeakerInFlight = false;
            if (!running) return;
            updateIdleAudioFromSpeakerProbe(probe);
            syncCardVisibility();
        }, function () {
            idleSpeakerInFlight = false;
        });
    }

    function syncIdleSpeakerPollTimer() {
        if (!supportsCardVisibility || !running || !enabled || !normalizedConfig().smartCardMode) {
            clearIdleSpeakerPoll();
            return;
        }
        if (idleSpeakerTimer) return;
        idleSpeakerTimer = setInterval(function () {
            if (!running || !enabled) {
                clearIdleSpeakerPoll();
                return;
            }
            var cfgNow = normalizedConfig();
            if (!cfgNow.smartCardMode) {
                clearIdleSpeakerPoll();
                return;
            }
            var st = daemon ? daemon.getState() : null;
            if (st && st.activeSession) return;
            probeIdleSpeakerForVisibility();
        }, speakerPollMs);
        if (idleSpeakerTimer && idleSpeakerTimer.unref) idleSpeakerTimer.unref();
    }

    var daemon = daemonLib.createDaemonManager({
        ctx: ctx,
        log: log,
        onDebugEvent: recordShardEvent,
        onSessionStateChange: function (hasSession, curSes, prevSes) {
            if (!hasSession && prevSes) {
                updateIdleAudioFromEndedSession(prevSes);
            }
            if (running) {
                syncCardVisibility();
                if (!hasSession) {
                    probeIdleSpeakerForVisibility();
                }
            }
        },
        getConfig: normalizedConfig,
        ipcPort: ctx.ipcPort
    });

    var server = httpApi.createHttpServer({
        version: VERSION,
        host: bindHost,
        displayHost: displayHost,
        mode: mode,
        port: port,
        getConfig: normalizedConfig,
        onDebugEvent: recordShardEvent,
        isDebugMode: function () { return normalizedConfig().debugMode; },
        daemon: daemon,
        log: log
    });

    function json(res, code, body) {
        if (res.headersSent) return;
        res.writeHead(code, { 'content-type': 'application/json', 'cache-control': 'no-store' });
        res.end(JSON.stringify(body));
    }

    function readJson(req, cb) {
        var chunks = [];
        var size = 0;
        var done = false;
        function finish(err, val) {
            if (done) return;
            done = true;
            cb(err, val);
        }
        req.on('data', function (c) {
            size += c.length;
            if (size > MAX_BODY) {
                try { req.destroy(); } catch (e) {}
                finish(new Error('Request too large'));
                return;
            }
            chunks.push(c);
        });
        req.on('end', function () {
            var raw = chunks.length ? Buffer.concat(chunks).toString('utf8') : '{}';
            try {
                var parsed = JSON.parse(raw || '{}');
                if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) {
                    finish(new Error('Invalid JSON object'));
                    return;
                }
                finish(null, parsed);
            } catch (e) {
                finish(new Error('Invalid JSON'));
            }
        });
        req.on('error', function (err) { finish(err || new Error('Read error')); });
    }

    function snapshot() {
        var s = server.stats();
        var d = daemon.getState();
        s.running = running;
        s.enabled = enabled;
        s.mode = mode;
        s.version = VERSION;
        s.config = normalizedConfig();
        s.daemonRunning = d.daemonRunning;
        s.platformReport = d.platformReport;
        s.activeSession = d.activeSession;
        s.lastAlsa = d.lastAlsa;
        s.lastError = lastError || d.lastError;
        s.logs = logs.slice(-25);
        s.debugMode = s.config.debugMode;
        s.debugRemainingSec = s.config.debugRemainingSec;
        s.supportsCardVisibility = supportsCardVisibility;
        s.lastExportMeta = lastExportMeta;
        return s;
    }

    function readDiskShardEvents(rt) {
        if (!rt) return [];
        var prev = debugExport.readTextFileCapped(path.join(rt, 'shard-events.jsonl.prev'), 16384);
        var cur = debugExport.readTextFileCapped(path.join(rt, 'shard-events.jsonl'), 32768);
        var lines = (prev + '\n' + cur).split(/\r?\n/);
        var parsed = [];
        for (var i = 0; i < lines.length; i++) {
            var l = lines[i].replace(/^\s+|\s+$/g, '');
            if (!l) continue;
            try { parsed.push(JSON.parse(l)); } catch (e) {}
        }
        return parsed.slice(-200);
    }

    function makeReportFilename(iso) {
        var stamp = String(iso || new Date().toISOString())
            .replace(/[:T]/g, '-')
            .replace(/\..*$/, '')
            .replace(/[^0-9-]/g, '');
        return 'audio-bridge-debug-' + stamp + '.txt';
    }

    function generateDebugExport(opts) {
        opts = opts || {};
        var generatedAt = new Date().toISOString();
        var snap = snapshot();
        var netIfs = debugExport.summarizeNetworkInterfaces(os.networkInterfaces());
        var daemonP = daemon.getDaemonDebugSnapshot();
        var sysP = opts.includeSystem === false
            ? Promise.resolve({ ok: false, error: 'Skipped by request', parsed: {} })
            : daemon.collectSystemDiagnostics();

        return Promise.all([daemonP, sysP]).then(function (results) {
            var daemonSnap = results[0] || {};
            var sysSnap = results[1] || {};
            var rt = typeof daemon.getRuntimeDir === 'function' ? daemon.getRuntimeDir() : null;
            var diskShard = readDiskShardEvents(rt);
            var combinedShard = diskShard.length > 0 ? diskShard : shardEvents.slice();
            var formatted = debugExport.formatAiReport({
                generatedAt: generatedAt,
                setup: typeof opts.setup === 'string' ? opts.setup.slice(0, 160) : '',
                symptom: typeof opts.symptom === 'string' ? opts.symptom.slice(0, 260) : '',
                status: snap,
                netInterfaces: netIfs,
                daemon: daemonSnap,
                system: sysSnap,
                shardEvents: combinedShard,
                manualSnapshots: manualSnapshots.slice()
            });
            var filename = makeReportFilename(generatedAt);
            var meta = {
                filename: filename,
                bytes: formatted.bytes,
                sha256: formatted.sha256,
                generatedAt: generatedAt,
                anomalyCount: formatted.anomalies.length,
                anomalies: formatted.anomalies,
                firstFeedToRendererMs: formatted.firstFeedToRendererMs
            };
            lastExportMeta = meta;
            if (rt) {
                debugExport.saveLastExport(rt, formatted.reportText, meta);
            }
            return {
                ok: true,
                filename: filename,
                bytes: formatted.bytes,
                sha256: formatted.sha256,
                generatedAt: generatedAt,
                anomalies: formatted.anomalies,
                firstFeedToRendererMs: formatted.firstFeedToRendererMs,
                reportText: formatted.reportText
            };
        });
    }

    function forwardConfigToDaemon(patch) {
        var st = daemon.getState();
        if (!st.daemonRunning || !st.activeSession) {
            return Promise.resolve({ ok: true, forwarded: false });
        }
        var hasLiveFields = patch.outputMode !== undefined || patch.avOffsetMs !== undefined ||
            patch.gainTrimDb !== undefined || patch.dialogBoostDb !== undefined ||
            patch.nightMode !== undefined || patch.earcDspMode !== undefined ||
            patch.tvDspGuard !== undefined;
        if (!hasLiveFields) {
            return Promise.resolve({ ok: true, forwarded: false });
        }
        var payload = { sessionId: st.activeSession.sessionId };
        if (patch.outputMode !== undefined) payload.outputMode = patch.outputMode;
        if (patch.avOffsetMs !== undefined) payload.avOffsetMs = patch.avOffsetMs;
        if (patch.gainTrimDb !== undefined) payload.gainTrimDb = patch.gainTrimDb;
        if (patch.dialogBoostDb !== undefined) payload.dialogBoostDb = patch.dialogBoostDb;
        if (patch.nightMode !== undefined) payload.nightMode = patch.nightMode;
        if (patch.earcDspMode !== undefined) payload.earcDspMode = patch.earcDspMode;
        if (patch.tvDspGuard !== undefined) payload.tvDspGuard = patch.tvDspGuard;
        var reqFn = typeof daemon.requestIfRunning === 'function' ? daemon.requestIfRunning : daemon.request;
        return reqFn('POST', '/internal/session/config', payload, 3000).then(function (r) {
            if (r && r.status === 200 && r.body && r.body.ok) {
                if (typeof daemon.touchWatchdog === 'function') daemon.touchWatchdog(r.body);
                return { ok: true, forwarded: true };
            }
            if (r && r.status === 404) {
                if (typeof daemon.clearSessionState === 'function') daemon.clearSessionState();
                return { ok: true, forwarded: false };
            }
            var errMsg = (r && r.body && r.body.error) ? String(r.body.error) : ('Daemon HTTP ' + (r ? r.status : 'error'));
            log('config forward failed: ' + errMsg);
            return { ok: false, error: errMsg };
        }, function (err) {
            var errMsg = err && err.message ? err.message : String(err);
            log('config forward error: ' + errMsg);
            return { ok: false, error: errMsg };
        });
    }

    function buildBridgeCard() {
        var st = daemon.getState();
        var cfgNow = normalizedConfig();
        var srvStats = server.stats();
        var note = buildCardNote(st, cfgNow, srvStats);
        if (!enabled) {
            return {
                rows: [
                    { id: 'enable-bridge', label: 'Enable Bridge', value: 'Off', ticked: false }
                ],
                note: note,
                choosable: true
            };
        }
        if (st.activeSession && isSessionExternalAudio(st)) {
            var activeExtId = activeExtPresetId(cfgNow);
            var extRows = [
                { id: 'preset-bit-exact', label: 'Bit-Exact', value: '', ticked: activeExtId === 'preset-bit-exact' },
                { id: 'preset-cinema', label: 'Cinema', value: '', ticked: activeExtId === 'preset-cinema' },
                { id: 'preset-night', label: 'Night', value: '', ticked: activeExtId === 'preset-night' },
                { id: 'dialog-extra', label: 'Extra Dialog +3 dB', value: extDialogExtraValue(cfgNow), ticked: false },
                { id: 'output-mode', label: 'Output', value: cfgNow.outputMode === 'stereo-downmix' ? 'Stereo' : 'MCH', ticked: false }
            ];
            return {
                rows: extRows,
                note: note,
                choosable: true
            };
        }
        var activeId = activePresetId(cfgNow);
        var rows = [];
        for (var i = 0; i < PRESETS.length; i++) {
            var p = PRESETS[i];
            rows.push({
                id: p.id,
                label: p.label,
                value: '',
                ticked: p.id === activeId
            });
        }
        rows.push({
            id: 'dialog-extra',
            label: 'Extra Dialog +3 dB',
            value: dialogExtraValue(cfgNow),
            ticked: false
        });
        return {
            rows: rows,
            note: note,
            choosable: true
        };
    }

    function setEnabledLive(nextEnabled) {
        return serial(function () {
            enabled = !!nextEnabled;
            writeConfig({ enabled: enabled });
            syncCardVisibility();
            syncIdleSpeakerPollTimer();
            if (!running) {
                lastError = null;
                return Promise.resolve({ ok: true, status: snapshot() });
            }
            if (enabled) {
                lastError = null;
                return server.listen().then(function () {
                    syncCardVisibility();
                    syncIdleSpeakerPollTimer();
                    probeIdleSpeakerForVisibility();
                    return { ok: true, status: snapshot() };
                }, function (err) {
                    lastError = err && err.message ? err.message : String(err);
                    return { ok: false, error: lastError, status: snapshot() };
                });
            }
            lastError = null;
            return server.close().then(function () {
                return daemon.stop();
            }).then(function () {
                syncCardVisibility();
                syncIdleSpeakerPollTimer();
                return { ok: true, status: snapshot() };
            });
        });
    }

    return {
        start: function () {
            running = true;
            lastError = null;
            lastReportedVisible = null;
            cfg = readConfig();
            enabled = cfg.enabled !== false;
            syncCardVisibility();
            syncIdleSpeakerPollTimer();
            return serial(function () {
                if (!running) return Promise.resolve();
                var listenP = enabled
                    ? server.listen().catch(function (err) {
                        lastError = err && err.message ? err.message : String(err);
                        log('listen failed: ' + lastError);
                    })
                    : Promise.resolve();
                return listenP.then(function () {
                    if (!running) return Promise.resolve();
                    // Fast idle speaker probe (~30 ms) before heavy .NET platformCheck so soundbar/AVR
                    // users hide the idle card immediately on boot instead of waiting 3-5 s.
                    return probeIdleSpeakerForVisibility().then(function () {
                        if (!running) return Promise.resolve();
                        // One-shot platform check on start (process exits immediately -> 0 MB RAM idle)
                        return daemon.platformCheck().catch(function () {}).then(function () {
                            if (running && typeof daemon.needsPlatformRetry === 'function' && daemon.needsPlatformRetry()) {
                                schedulePlatformRetry();
                            } else {
                                clearPlatformRetry();
                            }
                        });
                    });
                });
            });
        },

        stop: function () {
            running = false;
            clearPlatformRetry();
            clearIdleSpeakerPoll();
            return serial(function () {
                return server.close().then(function () {
                    return daemon.stop();
                });
            });
        },

        status: function () {
            return snapshot();
        },

        card: function () {
            var st = daemon.getState();
            var cfgNow = normalizedConfig();
            if (enabled && cfgNow.smartCardMode && !st.activeSession) {
                return tvSound.readTvSound(ctx.execute).then(function (tvState) {
                    updateIdleAudioFromTvSound(tvState);
                    var stNow = daemon.getState();
                    if (stNow.activeSession) return buildBridgeCard();
                    syncCardVisibility();
                    if (tvState && tvState.ok && tvState.isTvSpeaker && isIdleExternalAudio(stNow)) {
                        return { rows: [], note: 'External audio', choosable: false };
                    }
                    return tvSound.buildIdleTvCard(tvState);
                });
            }
            return buildBridgeCard();
        },

        cardSelect: function (rowId) {
            if (rowId === 'enable-bridge') {
                return setEnabledLive(true).then(function (r) {
                    if (!r || !r.ok) {
                        return { ok: false, note: (r && r.error) ? String(r.error) : 'Enable failed' };
                    }
                    return { ok: true };
                });
            }
            if (!enabled) {
                return Promise.resolve({ ok: false, note: 'Bridge is off' });
            }
            if (rowId === 'tv-sound-standard' || rowId === 'tv-sound-amplify' || rowId === 'tv-auto-volume') {
                if (daemon.getState().activeSession) {
                    return Promise.resolve({ ok: false, note: 'Audio Bridge active' });
                }
                if (rowId === 'tv-sound-standard') {
                    return tvSound.setTvSoundMode(ctx.execute, 1).then(function (r) {
                        return r && r.ok ? { ok: true } : { ok: false, note: (r && r.note) || 'Apply failed' };
                    });
                }
                if (rowId === 'tv-sound-amplify') {
                    return tvSound.setTvSoundMode(ctx.execute, 5).then(function (r) {
                        return r && r.ok ? { ok: true } : { ok: false, note: (r && r.note) || 'Apply failed' };
                    });
                }
                return tvSound.readTvSound(ctx.execute, { force: true }).then(function (tvState) {
                    if (daemon.getState().activeSession) {
                        return { ok: false, note: 'Audio Bridge active' };
                    }
                    if (!tvState || !tvState.ok || !tvState.isTvSpeaker || !tvState.autoVolumeEditable) {
                        return { ok: false, note: 'TV sound unavailable' };
                    }
                    return tvSound.toggleTvAutoVolume(ctx.execute, tvState.autoVolume).then(function (r) {
                        return r && r.ok ? { ok: true } : { ok: false, note: (r && r.note) || 'Apply failed' };
                    });
                });
            }
            var stSel = daemon.getState();
            var isExtSel = Boolean(stSel.activeSession && isSessionExternalAudio(stSel));
            if (rowId === 'output-mode') {
                var omCfg = normalizedConfig();
                var nextOutMode = omCfg.outputMode === 'stereo-downmix' ? 'auto-mch' : 'stereo-downmix';
                var omPatch = { outputMode: nextOutMode };
                return forwardConfigToDaemon(omPatch).then(function (r) {
                    if (!r.ok) return { ok: false, note: r.error || 'Apply failed' };
                    writeConfig(omPatch);
                    return { ok: true };
                });
            }
            var preset = findPreset(rowId);
            if (preset) {
                var curCfg = normalizedConfig();
                var patch;
                if (isExtSel) {
                    if (preset.bitExact) {
                        patch = { earcDspMode: 'bit-exact', dialogBoostDb: 0, nightMode: 'off' };
                    } else if (rowId === 'preset-cinema' || rowId === 'preset-night') {
                        var keepExtExtra = extDialogExtraValue(curCfg) === 'On';
                        patch = {
                            earcDspMode: 'keep-dsp',
                            dialogBoostDb: preset.baseDialogDb + (keepExtExtra ? 3 : 0),
                            nightMode: preset.nightMode
                        };
                    } else {
                        patch = { earcDspMode: 'bit-exact', dialogBoostDb: 0, nightMode: 'off' };
                    }
                } else if (preset.bitExact) {
                    patch = { gainTrimDb: -10, dialogBoostDb: 0, nightMode: 'off' };
                } else {
                    var curPreset = activePresetObj(curCfg);
                    var keepExtra = Boolean(curPreset && !curPreset.bitExact && curCfg.dialogBoostDb > curPreset.baseDialogDb);
                    var nextGain = curCfg.gainTrimDb >= 0 ? curCfg.gainTrimDb : 0;
                    var nextDialog = preset.baseDialogDb + (keepExtra ? 3 : 0);
                    patch = {
                        gainTrimDb: nextGain,
                        dialogBoostDb: nextDialog,
                        nightMode: preset.nightMode
                    };
                }
                return forwardConfigToDaemon(patch).then(function (r) {
                    if (!r.ok) return { ok: false, note: r.error || 'Apply failed' };
                    writeConfig(patch);
                    return { ok: true };
                });
            }
            if (rowId === 'dialog-extra') {
                var dlgCfg = normalizedConfig();
                var dlgPatch;
                if (isExtSel) {
                    if (isExtBitExact(dlgCfg)) {
                        dlgPatch = { earcDspMode: 'keep-dsp', dialogBoostDb: 3, nightMode: 'off' };
                    } else if (dlgCfg.nightMode === 'off') {
                        if ((dlgCfg.dialogBoostDb || 0) > 0) {
                            dlgPatch = { earcDspMode: 'bit-exact', dialogBoostDb: 0, nightMode: 'off' };
                        } else {
                            dlgPatch = { earcDspMode: 'keep-dsp', dialogBoostDb: 3, nightMode: 'off' };
                        }
                    } else {
                        var extBase = baseDialogForNightMode(dlgCfg.nightMode);
                        var nextExtDlg = (dlgCfg.dialogBoostDb || 0) > extBase ? extBase : (extBase + 3);
                        dlgPatch = { earcDspMode: 'keep-dsp', dialogBoostDb: nextExtDlg };
                    }
                } else if (isPureBitExact(dlgCfg)) {
                    dlgPatch = { gainTrimDb: 0, dialogBoostDb: 3, nightMode: 'off' };
                } else {
                    var base = baseDialogForNightMode(dlgCfg.nightMode);
                    var nextDlg = (dlgCfg.dialogBoostDb || 0) > base ? base : (base + 3);
                    dlgPatch = { dialogBoostDb: nextDlg };
                }
                return forwardConfigToDaemon(dlgPatch).then(function (r) {
                    if (!r.ok) return { ok: false, note: r.error || 'Apply failed' };
                    writeConfig(dlgPatch);
                    return { ok: true };
                });
            }
            return Promise.resolve({ ok: false, note: 'Unknown option' });
        },

        route: function (req, res, sub) {
            if ((sub === 'ui' || sub === '' || sub === '/') && req.method === 'GET') {
                res.writeHead(200, { 'content-type': 'text/html; charset=utf-8', 'cache-control': 'no-store' });
                res.end(ui.PAGE);
                return true;
            }
            if (sub === 'status' && req.method === 'GET') {
                if (running && typeof daemon.needsPlatformRetry === 'function' && daemon.needsPlatformRetry() &&
                    typeof daemon.maybeRetryPlatformCheck === 'function') {
                    daemon.maybeRetryPlatformCheck(10000).catch(function () {});
                }
                var stBefore = daemon.getState();
                var refreshP = stBefore.daemonRunning
                    ? daemon.refreshLiveTelemetry().then(function (live) {
                        if (live) return live;
                        return daemon.readAlsaStatus({ maxAgeMs: 15000 });
                    })
                    : daemon.readAlsaStatus({ maxAgeMs: 15000 });
                refreshP.then(function () {
                    var stAfter = daemon.getState();
                    if (!stAfter.activeSession && stAfter.lastAlsaSource === 'exec' &&
                        stAfter.lastAlsaReadAt > idleAudioState.updatedAt) {
                        updateIdleAudioFromAlsa(stAfter.lastAlsa);
                    }
                    syncCardVisibility();
                    json(res, 200, snapshot());
                }, function () {
                    json(res, 200, snapshot());
                });
                return true;
            }
            if (sub === 'toggle' && req.method === 'POST') {
                readJson(req, function (err, body) {
                    if (err || typeof body.enabled !== 'boolean') {
                        json(res, 400, { ok: false, error: err ? err.message : 'Send {"enabled": true|false}' });
                        return;
                    }
                    setEnabledLive(body.enabled).then(function (r) {
                        json(res, r.ok ? 200 : 500, r);
                    });
                });
                return true;
            }
            if (sub === 'config' && req.method === 'POST') {
                readJson(req, function (err, body) {
                    if (err) {
                        json(res, 400, { ok: false, error: err.message });
                        return;
                    }
                    var patch = {};
                    if (body.outputMode === 'auto-mch' || body.outputMode === 'stereo-downmix') patch.outputMode = body.outputMode;
                    if (typeof body.avOffsetMs === 'number' && isFinite(body.avOffsetMs)) patch.avOffsetMs = Math.max(-1000, Math.min(1000, Math.round(body.avOffsetMs)));
                    if (typeof body.gainTrimDb === 'number' && isFinite(body.gainTrimDb)) patch.gainTrimDb = Math.max(-10, Math.min(10, Math.round(body.gainTrimDb)));
                    if (typeof body.dialogBoostDb === 'number' && isFinite(body.dialogBoostDb)) patch.dialogBoostDb = Math.max(0, Math.min(9, Math.round(body.dialogBoostDb)));
                    if (body.nightMode === 'off' || body.nightMode === 'light' || body.nightMode === 'strong') patch.nightMode = body.nightMode;
                    if (body.earcDspMode === 'bit-exact' || body.earcDspMode === 'keep-dsp' || body.earcDspMode === 'off') patch.earcDspMode = body.earcDspMode;
                    if (body.tvDspGuard === 'full' || body.tvDspGuard === 'keep-tone' || body.tvDspGuard === 'off') patch.tvDspGuard = body.tvDspGuard;
                    if (typeof body.smartCardMode === 'boolean') patch.smartCardMode = body.smartCardMode;
                    if (typeof body.idleTimeoutSec === 'number' && isFinite(body.idleTimeoutSec)) patch.idleTimeoutSec = Math.max(10, Math.min(3600, Math.round(body.idleTimeoutSec)));
                    forwardConfigToDaemon(patch).then(function (r) {
                        if (!r.ok) {
                            json(res, 502, { ok: false, error: r.error || 'Live update failed', status: snapshot() });
                            return;
                        }
                        writeConfig(patch);
                        if (patch.smartCardMode !== undefined) {
                            syncCardVisibility();
                            syncIdleSpeakerPollTimer();
                            if (patch.smartCardMode) probeIdleSpeakerForVisibility();
                        }
                        json(res, 200, { ok: true, status: snapshot() });
                    });
                });
                return true;
            }
            if (sub === 'platform-check' && req.method === 'POST') {
                daemon.platformCheck().then(function (rep) {
                    json(res, 200, { ok: Boolean(rep && rep.supported), supported: Boolean(rep && rep.supported), report: rep, status: snapshot() });
                }, function (e) {
                    json(res, 500, { ok: false, error: e && e.message ? e.message : String(e) });
                });
                return true;
            }
            if (sub === 'restore-alsa' && req.method === 'POST') {
                daemon.restoreAlsa().then(function (al) {
                    updateIdleAudioFromAlsa(al);
                    syncCardVisibility();
                    json(res, 200, { ok: true, alsa: al, status: snapshot() });
                }, function (e) {
                    json(res, 500, { ok: false, error: e && e.message ? e.message : String(e) });
                });
                return true;
            }
            if (sub === 'debug/mode' && req.method === 'POST') {
                readJson(req, function (err, body) {
                    if (err || typeof body.enabled !== 'boolean') {
                        json(res, 400, { ok: false, error: err ? err.message : 'Send {"enabled": true|false}' });
                        return;
                    }
                    var on = body.enabled;
                    var untilMs = on ? (Date.now() + DEBUG_TTL_MS) : 0;
                    writeConfig({ debugMode: on, debugUntilMs: untilMs });
                    recordShardEvent('debug', 'mode', { enabled: on, debugUntilMs: untilMs });
                    daemon.setDebugMode(on).then(function (r) {
                        var stNow = snapshot();
                        json(res, 200, {
                            ok: true,
                            debugMode: stNow.debugMode,
                            debugRemainingSec: stNow.debugRemainingSec,
                            forwarded: Boolean(r && r.forwarded),
                            status: stNow
                        });
                    });
                });
                return true;
            }
            if (sub === 'debug/snapshot' && req.method === 'POST') {
                readJson(req, function (err, body) {
                    if (err) {
                        json(res, 400, { ok: false, error: err.message });
                        return;
                    }
                    var label = typeof body.label === 'string' && body.label.replace(/\s+/g, '')
                        ? body.label.replace(/\s+/g, ' ').slice(0, 48)
                        : 'MANUAL_LIVE';
                    daemon.captureLiveSnapshot(label).then(function (snapItem) {
                        manualSnapshots.push(snapItem);
                        if (manualSnapshots.length > 6) manualSnapshots.shift();
                        recordShardEvent('debug', 'manual_snapshot', { label: label });
                        json(res, 200, { ok: true, snapshot: snapItem, status: snapshot() });
                    }, function (e) {
                        json(res, 500, { ok: false, error: e && e.message ? e.message : String(e) });
                    });
                });
                return true;
            }
            if (sub === 'debug/export' && req.method === 'POST') {
                readJson(req, function (err, body) {
                    if (err) {
                        json(res, 400, { ok: false, error: err.message });
                        return;
                    }
                    generateDebugExport({
                        setup: body.setup,
                        symptom: body.symptom,
                        includeSystem: body.includeSystem
                    }).then(function (exp) {
                        recordShardEvent('debug', 'export', { bytes: exp.bytes, anomalies: exp.anomalies.length });
                        exp.status = snapshot();
                        json(res, 200, exp);
                    }, function (e) {
                        json(res, 500, { ok: false, error: e && e.message ? e.message : String(e) });
                    });
                });
                return true;
            }
            if (sub === 'debug/download' && req.method === 'GET') {
                var rtDl = typeof daemon.getRuntimeDir === 'function' ? daemon.getRuntimeDir() : null;
                var cached = rtDl ? debugExport.loadLastExport(rtDl) : null;
                var sendTxt = function (text, filename) {
                    if (res.headersSent) return;
                    var fname = String(filename || makeReportFilename(new Date().toISOString())).replace(/[^A-Za-z0-9._-]/g, '_');
                    res.writeHead(200, {
                        'content-type': 'text/plain; charset=utf-8',
                        'content-disposition': 'attachment; filename="' + fname + '"',
                        'cache-control': 'no-store'
                    });
                    res.end(text);
                };
                if (cached && cached.text) {
                    sendTxt(cached.text, cached.meta && cached.meta.filename);
                    return true;
                }
                generateDebugExport({}).then(function (exp) {
                    sendTxt(exp.reportText, exp.filename);
                }, function (e) {
                    json(res, 500, { ok: false, error: e && e.message ? e.message : String(e) });
                });
                return true;
            }
            if (sub === 'debug/clear' && req.method === 'POST') {
                shardEvents = [];
                manualSnapshots = [];
                logs = [];
                lastExportMeta = null;
                if (typeof daemon.clearDebugLogs === 'function') daemon.clearDebugLogs();
                json(res, 200, { ok: true, cleared: true, status: snapshot() });
                return true;
            }
            return false;
        }
    };
};
