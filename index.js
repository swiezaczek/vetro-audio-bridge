'use strict';

var fs = require('fs');
var os = require('os');
var path = require('path');
var configLib = require('./config.js');
var helperLib = require('./helper-manager.js');
var ppWhitelist = require('./pp-whitelist.js');
var wrtProfile = require('./wrt-profile.js');
var diagnostics = require('./diagnostics.js');
var ui = require('./ui.js');

var VERSION = '1.5.10-beta';
var MAX_BODY = 16384;
var STOP_BUDGET_MS = 9000;
var PARENT_GRACE_SEC = 45;

function readJsonBody(req, maxBytes) {
    return new Promise(function (resolve, reject) {
        var chunks = [];
        var total = 0;
        var done = false;
        req.on('data', function (chunk) {
            if (done) return;
            total += chunk.length;
            if (total > maxBytes) {
                done = true;
                reject(new Error('body too large'));
                return;
            }
            chunks.push(chunk);
        });
        req.on('end', function () {
            if (done) return;
            done = true;
            var raw = Buffer.concat(chunks).toString('utf8').replace(/^\s+|\s+$/g, '');
            if (!raw) { resolve({}); return; }
            try { resolve(JSON.parse(raw)); } catch (e) { reject(new Error('invalid JSON')); }
        });
        req.on('error', function (err) {
            if (done) return;
            done = true;
            reject(err);
        });
    });
}

function delayMs(ms) {
    return new Promise(function (resolve) { setTimeout(resolve, ms); });
}

function expectedHelperFingerprint(cfg) {
    var parts = [
        cfg.enabled ? 'true' : 'false',
        cfg.soundMode,
        cfg.cinemaStyle,
        cfg.nightStyle,
        Number(cfg.tvParityGainDb).toFixed(2),
        Number(cfg.dialogBoostDb).toFixed(2),
        cfg.extraDialog ? 'true' : 'false',
        cfg.limiterEnabled ? 'true' : 'false',
        cfg.nightMode ? 'true' : 'false',
        cfg.earcDspMode,
        cfg.outputMode,
        cfg.tvDspGuardMode,
        String(cfg.fastRenderingMs),
        cfg.vodBufferTuning ? 'true' : 'false',
        String(cfg.httpMaxRingBufferBytes),
        Number(cfg.httpBufferingTimeSec).toFixed(2),
        cfg.ac3DialogBoost ? 'true' : 'false',
        cfg.eac3DialogBoost ? 'true' : 'false',
        cfg.hdmiPassthrough ? 'true' : 'false',
        cfg.hdmiPassthroughEdid ? 'true' : 'false'
    ];
    var spMode = cfg.hwSpatialMode || 'off';
    var spFb = cfg.hwSpatialAutoFallback !== false;
    var spDelay = Number(cfg.hwAudioDelayMs || 0);
    if (spMode !== 'off' || !spFb || spDelay !== 0) {
        parts.push(spMode, spFb ? 'true' : 'false', String(spDelay));
    }
    return parts.join('|');
}

function isNightAgcActiveConfig(cfg) {
    return Boolean(cfg && cfg.enabled && cfg.soundMode === 'night' && cfg.tvDspGuardMode !== 'off' && cfg.nightStyle !== 'gentle');
}

function nightVolumeExitProfile(prev, next) {
    if (prev && (prev.nightStyle === 'spatial' || prev.tvDspGuardMode === 'keep-tone')) return 'gentle';
    if (!next || !next.enabled || next.soundMode === 'original' || next.tvDspGuardMode === 'off') return 'full';
    if (next.soundMode === 'night' && next.nightStyle === 'gentle') return 'gentle';
    if (next.soundMode === 'cinema' && (next.cinemaStyle === 'living-room' || next.cinemaStyle === '3d-surround' || next.cinemaStyle === 'pure')) return 'gentle';
    return 'full';
}

function shouldRunNightVolumeGuard(prev, next) {
    if (!next || next.nightVolumeGuard === false) return false;
    return isNightAgcActiveConfig(prev) && !isNightAgcActiveConfig(next);
}

function sendJson(res, code, obj) {
    if (res.writableEnded || res.finished) return;
    var body = JSON.stringify(obj);
    res.writeHead(code, {
        'Content-Type': 'application/json; charset=utf-8',
        'Cache-Control': 'no-store'
    });
    res.end(body);
}

function sendHtml(res, code, html) {
    if (res.writableEnded || res.finished) return;
    res.writeHead(code, {
        'Content-Type': 'text/html; charset=utf-8',
        'Cache-Control': 'no-store'
    });
    res.end(html);
}

module.exports = function (ctx) {
    ctx = ctx || {};
    var logs = [];
    var running = false;
    var lastError = null;
    var lastHelperStatus = { unitState: 'inactive', nativeAudioState: 'inactive', nativeAudioConflict: false, helper: null };
    var lastHttpStatus = { available: null, path: '', mounted: false, isStock: true, ppAllowAllHttpApps: null, reason: '' };
    var lastWrtStatus = { mounted: false, currentSha256: '', isStock: true };
    var lastSysStatusAt = 0;
    var SYS_STATUS_CACHE_TTL_MS = 30000;
    var refreshInFlight = null;
    var refreshGen = 0;
    var lastDiagnosticReport = '';
    var lastNightVolumeGuard = null;
    var nightSession = { active: false, entryVol: null, agcObserved: false };
    var queue = Promise.resolve();

    function isFreshDiskHelper(h, maxAgeMs) {
        if (!h || !h.updatedAtUtc) return false;
        var ageMs = Date.now() - Date.parse(h.updatedAtUtc);
        return isFinite(ageMs) && ageMs >= -1000 && ageMs < maxAgeMs;
    }

    function isDiskNightAgcEngaged(h) {
        if (!h || typeof h !== 'object') return false;
        if (h.nightAgcEverEngaged === true) return true;
        if (h.nightAutoVolActive === true) return true;
        if (h.tvDspGuardState === 'active' && (h.tvAutoVolActive === true || h.alsaAutoVol === 1)) return true;
        return false;
    }

    function syncNightSessionFromHelper(h) {
        if (nightSession.active && isDiskNightAgcEngaged(h)) {
            nightSession.agcObserved = true;
        }
    }

    function invalidateStatusCache() {
        lastSysStatusAt = 0;
        refreshInFlight = null;
        refreshGen++;
    }

    function noop() {}
    function serial(fn) {
        var p = queue.then(fn, fn);
        queue = p.then(noop, noop);
        return p;
    }

    function log(msg) {
        var line = new Date().toISOString().slice(11, 19) + ' ' + String(msg);
        logs.push(line);
        if (logs.length > 80) logs.shift();
    }

    function readRawConfig() {
        try {
            if (ctx.config && typeof ctx.config.get === 'function') {
                return ctx.config.get();
            }
        } catch (e) {}
        return {};
    }

    function getConfig() {
        return configLib.normalize(readRawConfig());
    }

    function saveConfig(patch) {
        patch = patch && typeof patch === 'object' ? patch : {};
        var cur = getConfig();
        var merged = {};
        var ck = Object.keys(cur);
        for (var i = 0; i < ck.length; i++) merged[ck[i]] = cur[ck[i]];
        var pk = Object.keys(patch);
        for (var j = 0; j < pk.length; j++) merged[pk[j]] = patch[pk[j]];
        // Keep soundMode and nightMode synchronized when caller patches only one of them
        if (patch.soundMode === undefined && patch.nightMode !== undefined) {
            if (patch.nightMode === true) {
                merged.soundMode = 'night';
            } else if (cur.soundMode === 'night') {
                merged.soundMode = 'cinema';
            }
        } else if (patch.soundMode !== undefined && patch.nightMode === undefined) {
            merged.nightMode = patch.soundMode === 'night';
        }
        var next = configLib.normalize(merged);
        if (ctx.config && typeof ctx.config.set === 'function') {
            try { ctx.config.set(next); } catch (e) { log('config save error: ' + (e && e.message || e)); }
        }
        return next;
    }

    var helper = helperLib.createHelperManager({
        pluginDir: ctx.dir || __dirname,
        execute: ctx.execute,
        log: log
    });

    function execChecked(cmd, timeoutMs, label) {
        if (typeof ctx.execute !== 'function') {
            return Promise.reject(new Error('exec permission unavailable'));
        }
        return ctx.execute(cmd, timeoutMs).then(function (r) {
            if (r && r.timed_out) {
                throw new Error((label || 'exec') + ' timed out');
            }
            if (r && typeof r.exit_code === 'number' && r.exit_code !== 0) {
                var detail = String(r.stderr || r.stdout || '').replace(/\s+/g, ' ').trim();
                throw new Error((label || 'exec') + ' failed (rc=' + r.exit_code + ')' + (detail ? ': ' + detail.slice(0, 160) : ''));
            }
            return r;
        });
    }

    function writeStageTemp(prefix, ext, source) {
        var name = prefix + process.pid + '-' + Date.now() + ext;
        var tmpPath = path.join(os.tmpdir(), name);
        try {
            fs.writeFileSync(tmpPath, source, 'utf8');
            return tmpPath;
        } catch (e) {
            var fallback = path.join(ctx.dir || __dirname, name);
            fs.writeFileSync(fallback, source, 'utf8');
            return fallback;
        }
    }

    function syncHttpRouting(enableRoute, opts) {
        if (typeof ctx.execute !== 'function') {
            return Promise.resolve(lastHttpStatus);
        }
        if (!enableRoute) {
            var skipStatus = Boolean(opts && opts.skipStatus);
            return execChecked(ppWhitelist.buildUninstallCommand(lastHttpStatus.path, { skipStatus: skipStatus }), 8000, 'ppWhitelistUninstall').then(function (r) {
                var parsed = ppWhitelist.parseStatusOutput(r && r.stdout);
                if (skipStatus && !parsed.mounted && parsed.ppAllowAllHttpApps === null && lastHttpStatus.available) {
                    parsed.available = true;
                    parsed.path = parsed.path || lastHttpStatus.path;
                    parsed.isStock = true;
                    parsed.reason = '';
                }
                lastHttpStatus = parsed;
                log('http routing off: mounted=' + lastHttpStatus.mounted + ' allowHttp=' + lastHttpStatus.ppAllowAllHttpApps);
                return lastHttpStatus;
            });
        }
        var resolvedPath = '';
        var readStockPromise;
        if (ctx.ppStockWhitelistPath) {
            readStockPromise = execChecked(ppWhitelist.buildStatusCommand(), 4000, 'ppWhitelistStatus').then(function (r) {
                var st = ppWhitelist.parseStatusOutput(r && r.stdout);
                resolvedPath = st.path || ppWhitelist.STOCK_WHITELIST_PATH;
                if (st.mounted) {
                    return execChecked(ppWhitelist.buildUninstallCommand(resolvedPath), 8000, 'ppWhitelistPreUnmount');
                }
                return r;
            }).then(function () {
                if (!fs.existsSync(ctx.ppStockWhitelistPath)) {
                    return { path: '', text: '' };
                }
                return { path: resolvedPath, text: fs.readFileSync(ctx.ppStockWhitelistPath, 'utf8') };
            });
        } else {
            readStockPromise = execChecked(ppWhitelist.buildReadStockCommand(), 8000, 'ppWhitelistReadStock').then(function (r) {
                var out = r && r.stdout;
                var p = ppWhitelist.extractMarkedPath(out);
                var txt = ppWhitelist.extractMarkedJson(out);
                // Legacy mock compatibility: if stdout has JSON but no PP_PATH line, fall back to STOCK_WHITELIST_PATH
                if (!p && txt && !/PP_PATH=/.test(String(out || ''))) {
                    p = ppWhitelist.STOCK_WHITELIST_PATH;
                }
                resolvedPath = p;
                return { path: p, text: txt };
            });
        }

        function rollbackHttp(err) {
            return ctx.execute(ppWhitelist.buildUninstallCommand(resolvedPath), 6000).then(function (ur) {
                if (ur && ur.stdout) lastHttpStatus = ppWhitelist.parseStatusOutput(ur.stdout);
                throw err;
            }, function () {
                throw err;
            });
        }

        return readStockPromise.then(function (stockInfo) {
            var targetPath = stockInfo && stockInfo.path ? stockInfo.path : '';
            var stockText = stockInfo && stockInfo.text ? stockInfo.text : '';
            if (!targetPath || !stockText) {
                lastHttpStatus = {
                    available: false,
                    path: targetPath,
                    mounted: false,
                    isStock: false,
                    ppAllowAllHttpApps: null,
                    reason: 'not-found'
                };
                log('http routing unavailable (not-found) — continuing without bind-mount');
                return lastHttpStatus;
            }
            var transformed = ppWhitelist.tryTransformWhitelistJson(stockText);
            if (!transformed.supported) {
                lastHttpStatus = {
                    available: false,
                    path: targetPath,
                    mounted: false,
                    isStock: false,
                    ppAllowAllHttpApps: null,
                    reason: 'unsupported-schema'
                };
                log('http routing unavailable (unsupported-schema: ' + transformed.reason + ') — continuing without bind-mount');
                return lastHttpStatus;
            }
            if (!transformed.originalAllowHttp) {
                // buildReadStockCommand already unmounted any prior bind-mount and read stock JSON
                lastHttpStatus = {
                    available: true,
                    path: targetPath,
                    mounted: false,
                    isStock: true,
                    ppAllowAllHttpApps: false,
                    reason: 'ok'
                };
                log('http routing already false in stock (' + targetPath + '): mounted=false');
                return lastHttpStatus;
            }
            var stageInput = writeStageTemp('.vab-pp-in-', '.ini', transformed.source);
            return execChecked(ppWhitelist.buildInstallFromFileCommand(stageInput, targetPath), 10000, 'ppWhitelistInstall').then(function (res) {
                try { if (fs.existsSync(stageInput)) fs.unlinkSync(stageInput); } catch (e) {}
                return res;
            }, function (err) {
                try { if (fs.existsSync(stageInput)) fs.unlinkSync(stageInput); } catch (e) {}
                throw err;
            }).then(function (installRes) {
                // [N6]: buildInstallFromFileCommand verifies /proc/1/mountinfo inline and emits PP_MOUNTED_OK=1.
                // Skip redundant ppWhitelistPostStatus FIFO when inline verification succeeded.
                var out = String((installRes && installRes.stdout) || '');
                if (/PP_MOUNTED_OK=1/.test(out)) {
                    var mountedPath = ppWhitelist.extractMarkedPath(out) || targetPath;
                    lastHttpStatus = {
                        available: true,
                        path: mountedPath,
                        mounted: true,
                        isStock: false,
                        ppAllowAllHttpApps: false,
                        reason: 'ok'
                    };
                    log('http routing on (' + mountedPath + '): mounted=true allowHttp=false');
                    return lastHttpStatus;
                }
                return execChecked(ppWhitelist.buildStatusCommand(targetPath), 4000, 'ppWhitelistPostStatus').then(function (r) {
                    var st = ppWhitelist.parseStatusOutput(r && r.stdout);
                    if (!st.mounted || st.ppAllowAllHttpApps !== false) {
                        throw new Error('ppWhitelist mount verification failed (mounted=' + st.mounted + ' allowHttp=' + st.ppAllowAllHttpApps + ')');
                    }
                    lastHttpStatus = st;
                    log('http routing on (' + (st.path || targetPath) + '): mounted=' + lastHttpStatus.mounted + ' allowHttp=' + lastHttpStatus.ppAllowAllHttpApps);
                    return lastHttpStatus;
                });
            });
        }).catch(rollbackHttp);
    }

    function syncWrtProfile(enableWrt, opts) {
        if (typeof ctx.execute !== 'function') {
            return Promise.resolve(lastWrtStatus);
        }
        if (!enableWrt) {
            var skipSha = Boolean(opts && opts.skipSha);
            return execChecked(wrtProfile.buildUninstallCommand({ skipSha: skipSha }), 8000, 'wrtUninstall').then(function (r) {
                var parsed = wrtProfile.parseStatusOutput(r && r.stdout);
                if (skipSha && !parsed.mounted && !parsed.currentSha256 && lastWrtStatus.currentSha256) {
                    parsed.currentSha256 = lastWrtStatus.currentSha256;
                    parsed.isStock = parsed.currentSha256 === wrtProfile.STOCK_RUNTIME_SHA256;
                }
                lastWrtStatus = parsed;
                log('wrt profile off: mounted=' + lastWrtStatus.mounted + ' stock=' + lastWrtStatus.isStock);
                return lastWrtStatus;
            });
        }
        // Read stock runtime.js (unmounting any previous bind mount first if needed), verify SHA-256 fail-closed, patch in Node, mount in PID 1
        return execChecked(wrtProfile.buildStatusCommand(), 4000, 'wrtStatus').then(function (r) {
            var st = wrtProfile.parseStatusOutput(r && r.stdout);
            if (st.mounted) {
                return execChecked(wrtProfile.buildUninstallCommand(), 8000, 'wrtPreUnmount');
            }
            return r;
        }).then(function () {
            var stockPath = ctx.wrtStockRuntimePath || wrtProfile.STOCK_RUNTIME_PATH;
            var stockText = fs.readFileSync(stockPath, 'utf8');
            var patched = wrtProfile.patchRuntimeSource(stockText);
            var stageInput = writeStageTemp('.vab-wrt-in-', '.js', patched.source);
            return execChecked(wrtProfile.buildInstallFromFileCommand(stageInput), 10000, 'wrtInstall').then(function (res) {
                try { if (fs.existsSync(stageInput)) fs.unlinkSync(stageInput); } catch (e) {}
                return res;
            }, function (err) {
                try { if (fs.existsSync(stageInput)) fs.unlinkSync(stageInput); } catch (e) {}
                throw err;
            });
        }).then(function () {
            return execChecked(wrtProfile.buildStatusCommand(), 4000, 'wrtPostStatus');
        }).then(function (r) {
            lastWrtStatus = wrtProfile.parseStatusOutput(r && r.stdout);
            log('wrt profile on: mounted=' + lastWrtStatus.mounted);
            return lastWrtStatus;
        });
    }

    function buildLivePayload() {
        return {
            version: VERSION,
            running: running,
            config: getConfig(),
            unitState: lastHelperStatus.unitState,
            nativeAudioState: lastHelperStatus.nativeAudioState || 'inactive',
            nativeAudioConflict: Boolean(lastHelperStatus.nativeAudioConflict),
            helper: lastHelperStatus.helper,
            lastVerify: tryReadLastVerify(),
            httpRouting: lastHttpStatus,
            wrt: lastWrtStatus,
            lastNightVolumeGuard: lastNightVolumeGuard,
            lastError: lastError,
            logs: logs.slice()
        };
    }

    function refreshLiveStatus(forceSystemCheck) {
        if (typeof ctx.execute !== 'function') {
            return Promise.resolve(buildLivePayload());
        }
        // [N2]: Zero-root-FIFO fast-path across ALL unitState values (active, inactive / Engine Off, failed, error)
        // within SYS_STATUS_CACHE_TTL_MS, plus in-flight coalescing so concurrent UI polls never flood the root FIFO.
        if (!forceSystemCheck && lastSysStatusAt > 0 && (Date.now() - lastSysStatusAt) < SYS_STATUS_CACHE_TTL_MS) {
            if (lastHelperStatus.unitState === 'active') {
                var diskHelper = tryReadDiskHelper();
                if (diskHelper) {
                    lastHelperStatus = {
                        unitState: lastHelperStatus.unitState,
                        nativeAudioState: lastHelperStatus.nativeAudioState || 'inactive',
                        nativeAudioConflict: Boolean(lastHelperStatus.nativeAudioConflict),
                        helper: diskHelper
                    };
                    return Promise.resolve(buildLivePayload());
                }
            } else {
                return Promise.resolve(buildLivePayload());
            }
        }
        if (!forceSystemCheck && refreshInFlight) {
            return refreshInFlight;
        }
        var myGen = refreshGen;
        var cfg = getConfig();
        var skipWrtSha = !cfg.wrtDeviceProfile && !lastWrtStatus.mounted && Boolean(lastWrtStatus.currentSha256);
        var p = helper.readStatus().catch(function () {
            return lastHelperStatus;
        }).then(function (hs) {
            if (myGen !== refreshGen) return null;
            lastHelperStatus = hs;
            return ctx.execute(ppWhitelist.buildStatusCommand(lastHttpStatus.path), 4000).catch(function () {
                return null;
            });
        }).then(function (pr) {
            if (myGen !== refreshGen) return null;
            if (pr && pr.stdout) lastHttpStatus = ppWhitelist.parseStatusOutput(pr.stdout);
            return ctx.execute(wrtProfile.buildStatusCommand({ skipShaIfUnmounted: skipWrtSha }), 4000).catch(function () {
                return null;
            });
        }).then(function (wr) {
            if (myGen === refreshGen) {
                if (wr && wr.stdout) {
                    var parsedWrt = wrtProfile.parseStatusOutput(wr.stdout);
                    if (!parsedWrt.mounted && !parsedWrt.currentSha256 && lastWrtStatus.currentSha256) {
                        parsedWrt.currentSha256 = lastWrtStatus.currentSha256;
                        parsedWrt.isStock = parsedWrt.currentSha256 === wrtProfile.STOCK_RUNTIME_SHA256;
                    }
                    lastWrtStatus = parsedWrt;
                }
                lastSysStatusAt = Date.now();
            }
            if (refreshInFlight === p) refreshInFlight = null;
            return buildLivePayload();
        }, function (err) {
            if (refreshInFlight === p) refreshInFlight = null;
            throw err;
        });
        refreshInFlight = p;
        return p;
    }

    function runNightVolumeGuardIfNeeded(prev, next) {
        if (!shouldRunNightVolumeGuard(prev, next)) {
            return Promise.resolve(null);
        }
        var profile = nightVolumeExitProfile(prev, next);
        var diskH = tryReadDiskHelper();
        syncNightSessionFromHelper(diskH);
        var entryVol = (nightSession.active && typeof nightSession.entryVol === 'number' && nightSession.entryVol > 0)
            ? nightSession.entryVol
            : null;
        var agcObserved = Boolean(nightSession.agcObserved);
        nightSession = { active: false, entryVol: null, agcObserved: false };

        // [NV2]: Fast-skip root FIFO vconftool/dotnet spawn when fresh disk status.json (< 3 s) proves external output (speakerSelection != 0).
        // Fail-closed: if status.json is missing, stale, or speakerSelection is null/0, always check volume guard.
        if (diskH && typeof diskH.speakerSelection === 'number' && diskH.speakerSelection !== 0 && isFreshDiskHelper(diskH, 3000)) {
            var skipped = {
                at: new Date().toISOString(),
                ok: true,
                adjusted: false,
                from: null,
                to: null,
                delta: 0,
                profile: profile,
                reason: 'external-output-cached'
            };
            lastNightVolumeGuard = skipped;
            log('night volume guard: external-output-cached (spk=' + diskH.speakerSelection + ', ' + profile + ')');
            return Promise.resolve(skipped);
        }
        // If disk status.json matches the current Night config fingerprint and explicitly proves Night AGC (AV=1)
        // never engaged during this Night session (watcher writes status.json immediately whenever nightAgcEverEngaged
        // flips false -> true, so an unchanged idle status.json remains authoritative across idle periods),
        // skip stepping down TV Master Volume.
        if (!agcObserved && diskH &&
            diskH.state === 'active' &&
            diskH.configFingerprint === expectedHelperFingerprint(prev) &&
            diskH.nightAgcEverEngaged === false &&
            diskH.nightAutoVolActive !== true &&
            diskH.alsaAutoVol !== 1) {
            var skippedInactive = {
                at: new Date().toISOString(),
                ok: true,
                adjusted: false,
                from: null,
                to: null,
                delta: 0,
                profile: profile,
                reason: 'night-agc-inactive'
            };
            lastNightVolumeGuard = skippedInactive;
            log('night volume guard: night-agc-inactive (' + profile + ')');
            return Promise.resolve(skippedInactive);
        }
        return helper.stepDownNightVolume(profile, entryVol).then(function (vr) {
            if (vr && typeof vr === 'object') {
                lastNightVolumeGuard = {
                    at: new Date().toISOString(),
                    ok: Boolean(vr.ok),
                    adjusted: Boolean(vr.adjusted),
                    from: typeof vr.from === 'number' ? vr.from : null,
                    to: typeof vr.to === 'number' ? vr.to : null,
                    delta: typeof vr.delta === 'number' ? vr.delta : 0,
                    profile: vr.profile || profile,
                    reason: vr.reason || ''
                };
                if (vr.adjusted) {
                    log('night volume guard: TV volume ' + vr.from + ' -> ' + vr.to + ' (' + lastNightVolumeGuard.profile + (entryVol ? ', floor=' + entryVol : '') + ')');
                } else if (vr.reason) {
                    log('night volume guard: ' + vr.reason + ' (' + lastNightVolumeGuard.profile + (entryVol ? ', floor=' + entryVol : '') + ')');
                }
            }
            return vr;
        }).catch(function (vErr) {
            log('night volume guard error (continuing): ' + (vErr && vErr.message || vErr));
            return null;
        });
    }

    // [N4]: Shared stopUnitOnly -> optional unmount steps -> skip redundant restoreNow when clean-stopped (or cold-boot not-loaded).
    function stopAndRestoreIfNeeded(opts) {
        opts = opts || {};
        var clean = false;
        var notLoaded = false;
        return helper.stopUnitOnly().then(function (sr) {
            clean = Boolean(sr && sr.cleanStopped);
            notLoaded = Boolean(sr && sr.unitState === 'inactive' && sr.loadState === 'not-found');
            return sr;
        }, function () { return null; }).then(function () {
            return opts.between ? opts.between() : null;
        }).then(function () {
            if (clean) {
                log((opts.tag || 'stop') + ': watcher clean-stopped — skipping redundant restoreNow');
                return opts.attachVerify
                    ? { ok: true, message: 'clean-stopped-by-watcher', verify: tryReadLastVerify() }
                    : { ok: true, message: 'clean-stopped-by-watcher' };
            }
            if (opts.skipIfNotLoaded && notLoaded && !fs.existsSync(helperLib.DLL_PATH)) {
                log((opts.tag || 'stop') + ': unit not loaded & no staged DLL — skipping restoreNow');
                return { ok: true, message: 'already-stopped-not-loaded' };
            }
            return opts.swallowRestoreErr ? helper.restoreNow().catch(function () {}) : helper.restoreNow();
        });
    }

    function applyConfigChange(patch) {
        return serial(function () {
            var prev = getConfig();
            var next = saveConfig(patch);
            lastError = null;
            var watcherRestarted = false;
            var prevNeedsHelper = configLib.needsHelper(prev);
            var nextNeedsHelper = configLib.needsHelper(next);
            var prevWantHttp = Boolean(prev.enabled && prev.routeHttpToMuse);
            var nextWantHttp = Boolean(next.enabled && next.routeHttpToMuse);
            var httpKnownUnavailable = lastHttpStatus.available === false;
            var needsHttpMount = nextWantHttp && !httpKnownUnavailable && !lastHttpStatus.mounted && lastHttpStatus.ppAllowAllHttpApps !== false;
            var httpChangeNeeded = prevWantHttp !== nextWantHttp || needsHttpMount || (!nextWantHttp && lastHttpStatus.mounted);
            var wrtChangeNeeded = prev.wrtDeviceProfile !== next.wrtDeviceProfile;
            var hdmiChangeNeeded = prev.hdmiPassthrough !== next.hdmiPassthrough || prev.hdmiPassthroughEdid !== next.hdmiPassthroughEdid;
            // [N3]: Fast path for pure live DSP/preset/HDMI changes when watcher is already active and no mount toggles changed.
            // Cuts 5 root FIFOs down to 1 (writeHelperConfig) + 0-FIFO RAM disk status.json fingerprint sync.
            var isFastDspPath = Boolean(
                running && prevNeedsHelper && nextNeedsHelper &&
                prev.enabled === next.enabled &&
                lastHelperStatus.unitState === 'active' &&
                !httpChangeNeeded && !wrtChangeNeeded
            );
            if (!isFastDspPath) {
                invalidateStatusCache();
            }
            var enteringNightAgc = !isNightAgcActiveConfig(prev) && isNightAgcActiveConfig(next);
            var stayingNightAgc = isNightAgcActiveConfig(prev) && isNightAgcActiveConfig(next);
            var captureEntryVol = enteringNightAgc && next.nightVolumeGuard !== false;
            if (enteringNightAgc) {
                var preDiskH = tryReadDiskHelper();
                var preVol = (preDiskH && isFreshDiskHelper(preDiskH, 3000) && typeof preDiskH.speakerVolume === 'number' && preDiskH.speakerVolume > 0)
                    ? preDiskH.speakerVolume
                    : null;
                nightSession = { active: true, entryVol: preVol, agcObserved: false };
            } else if (stayingNightAgc) {
                nightSession.active = true;
                syncNightSessionFromHelper(tryReadDiskHelper());
            } else if (!isNightAgcActiveConfig(prev) && !isNightAgcActiveConfig(next)) {
                nightSession = { active: false, entryVol: null, agcObserved: false };
            }
            function writeCfgAndRecordEntryVol() {
                return helper.writeHelperConfig(next, captureEntryVol ? { captureSpeakerVolume: true } : null).then(function (wr) {
                    if (captureEntryVol && nightSession.active && wr && typeof wr.speakerVolume === 'number' && wr.speakerVolume > 0) {
                        nightSession.entryVol = wr.speakerVolume;
                    }
                    return wr;
                });
            }
            var p = runNightVolumeGuardIfNeeded(prev, next).then(function () {
                if (!nextNeedsHelper) {
                    return stopAndRestoreIfNeeded({
                        tag: 'disable',
                        between: function () {
                            return syncHttpRouting(false).catch(function (hErr) {
                                log('http routing unmount error: ' + (hErr && hErr.message || hErr));
                            });
                        }
                    });
                }
                if (isFastDspPath) {
                    return writeCfgAndRecordEntryVol();
                }
                return helper.readStatus().catch(function () {
                    return { unitState: 'inactive', nativeAudioState: 'inactive', nativeAudioConflict: false, helper: null };
                }).then(function (st) {
                    lastHelperStatus = st;
                    if (running && st.unitState !== 'active') {
                        watcherRestarted = true;
                        return helper.startWatcher(next, { parentGraceSec: PARENT_GRACE_SEC, ppWhitelistPath: lastHttpStatus.path || '' });
                    }
                    return writeCfgAndRecordEntryVol();
                }).then(function () {
                    if (httpChangeNeeded || (watcherRestarted && nextWantHttp)) {
                        return syncHttpRouting(nextWantHttp).catch(function (hErr) {
                            if (nextWantHttp) {
                                saveConfig({ routeHttpToMuse: false });
                            }
                            throw hErr;
                        });
                    }
                    return null;
                });
            });
            if (wrtChangeNeeded) {
                p = p.then(function () {
                    return syncWrtProfile(next.wrtDeviceProfile).catch(function (wErr) {
                        if (next.wrtDeviceProfile) {
                            saveConfig({ wrtDeviceProfile: false });
                        }
                        throw wErr;
                    });
                });
            }
            return p.then(function () {
                log('config updated: enabled=' + next.enabled + ' mode=' + next.soundMode + ' style=' + next.cinemaStyle + ' nightStyle=' + next.nightStyle + ' nightVolGuard=' + next.nightVolumeGuard + ' gain=+' + next.tvParityGainDb + 'dB fc=+' + next.dialogBoostDb + 'dB extra=' + next.extraDialog + ' night=' + next.nightMode + ' outMode=' + next.outputMode + ' guard=' + next.tvDspGuardMode + ' ac3=' + next.ac3DialogBoost + ' eac3=' + next.eac3DialogBoost + ' hdmiPt=' + next.hdmiPassthrough + ' hdmiEdid=' + next.hdmiPassthroughEdid + ' httpRoute=' + next.routeHttpToMuse + ' wrt=' + next.wrtDeviceProfile);
                var expectedFp = expectedHelperFingerprint(next);
                var syncBudget = hdmiChangeNeeded ? 70 : 24;
                function isHdmiSettled(live) {
                    if (!hdmiChangeNeeded) return true;
                    var hp = live && live.helper && live.helper.hdmiPassthrough;
                    if (!hp || typeof hp.state !== 'string') return true;
                    if (!next.hdmiPassthrough) return hp.state === 'disabled';
                    return hp.state !== 'restoring';
                }
                function waitHelperSync(live, left) {
                    if (!nextNeedsHelper || !running || typeof ctx.execute !== 'function' || left <= 0) {
                        syncNightSessionFromHelper(live && live.helper);
                        return live;
                    }
                    if (live.unitState !== 'active' || !live.helper || typeof live.helper.configFingerprint !== 'string') {
                        syncNightSessionFromHelper(live && live.helper);
                        return live;
                    }
                    if (live.helper.configFingerprint === expectedFp && isHdmiSettled(live)) {
                        syncNightSessionFromHelper(live.helper);
                        return live;
                    }
                    return delayMs(50).then(function () {
                        var diskHelper = tryReadDiskHelper();
                        if (diskHelper) {
                            return {
                                unitState: live.unitState,
                                nativeAudioState: live.nativeAudioState || 'inactive',
                                nativeAudioConflict: Boolean(live.nativeAudioConflict),
                                helper: diskHelper
                            };
                        }
                        return helper.readStatus().catch(function () { return lastHelperStatus; });
                    }).then(function (hs) {
                        lastHelperStatus = hs;
                        live.unitState = hs.unitState;
                        live.nativeAudioState = hs.nativeAudioState || 'inactive';
                        live.nativeAudioConflict = Boolean(hs.nativeAudioConflict);
                        live.helper = hs.helper;
                        return waitHelperSync(live, left - 1);
                    });
                }
                if (isFastDspPath) {
                    // [N3]: Reuse cached mount state (httpRouting/wrt unchanged); read disk status.json and wait for fingerprint sync.
                    var diskNow = tryReadDiskHelper();
                    if (diskNow) {
                        lastHelperStatus = {
                            unitState: lastHelperStatus.unitState,
                            nativeAudioState: lastHelperStatus.nativeAudioState || 'inactive',
                            nativeAudioConflict: Boolean(lastHelperStatus.nativeAudioConflict),
                            helper: diskNow
                        };
                    }
                    return Promise.resolve(waitHelperSync(buildLivePayload(), syncBudget)).then(function (syncedLive) {
                        if (syncedLive && syncedLive.helper && typeof syncedLive.helper.configFingerprint === 'string' &&
                            (syncedLive.helper.configFingerprint !== expectedFp || !isHdmiSettled(syncedLive))) {
                            // Watcher may have died silently during fast path — fall back to full status refresh once.
                            invalidateStatusCache();
                            return refreshLiveStatus(true);
                        }
                        return syncedLive;
                    });
                }
                invalidateStatusCache();
                return refreshLiveStatus(true).then(function (live) {
                    return waitHelperSync(live, syncBudget);
                });
            }, function (err) {
                lastError = String(err && err.message || err);
                log('config apply error: ' + lastError);
                throw err;
            });
        });
    }

    function bootRuntime() {
        var cfg = getConfig();
        var wantHelper = configLib.needsHelper(cfg);
        var p;
        if (wantHelper) {
            // [N6]: ALWAYS keep startWatcher BEFORE syncHttpRouting (ExecStopPost safety net must arm first).
            p = helper.startWatcher(cfg, { parentGraceSec: PARENT_GRACE_SEC, ppWhitelistPath: lastHttpStatus.path || '' }).then(function () {
                if (cfg.enabled) {
                    return syncHttpRouting(Boolean(cfg.routeHttpToMuse));
                }
                return syncHttpRouting(false).catch(function () {});
            });
        } else {
            p = stopAndRestoreIfNeeded({
                tag: 'bootRuntime(disabled)',
                skipIfNotLoaded: true,
                swallowRestoreErr: true,
                between: function () { return syncHttpRouting(false).catch(function () {}); }
            });
        }
        return p.then(function () {
            if (cfg.wrtDeviceProfile) {
                return syncWrtProfile(true);
            }
            return null;
        }).then(function () {
            lastError = null;
            invalidateStatusCache();
            return refreshLiveStatus(true);
        }, function (err) {
            invalidateStatusCache();
            return refreshLiveStatus(true).catch(function () {}).then(function () {
                throw err;
            });
        });
    }

    function start() {
        return serial(function () {
            running = true;
            lastError = null;
            var bootCfg = getConfig();
            if (isNightAgcActiveConfig(bootCfg)) {
                nightSession = { active: true, entryVol: null, agcObserved: isDiskNightAgcEngaged(tryReadDiskHelper()) };
            } else {
                nightSession = { active: false, entryVol: null, agcObserved: false };
            }
            log('starting Lossless Audio Bridge v' + VERSION);
            var prevVerify = tryReadLastVerify();
            if (prevVerify && typeof prevVerify.allRxpStock === 'boolean') {
                log('last stock verify (' + (prevVerify.source || 'prev') + ' @ ' + (prevVerify.timestamp || '?') + '): ok=' + prevVerify.ok + ' diskFw=' + prevVerify.firmwareDiskOk + ' allRxpStock=' + prevVerify.allRxpStock + ' pid=' + (prevVerify.musePid || 0));
            }
            return bootRuntime().catch(function (err) {
                // Never leave an unhandled rejection when Vetro starts plugins before root agent connects;
                // onAgent(true) will bring the watcher up as soon as the agent connects.
                lastError = String(err && err.message || err);
                log('start deferred/error: ' + lastError);
                return { ok: false, error: lastError };
            });
        });
    }

    function onAgent(connected) {
        if (!connected || !running) return;
        serial(function () {
            if (!running) return null;
            invalidateStatusCache();
            return refreshLiveStatus(true).then(function (live) {
                var cfg = getConfig();
                var unitActive = live.unitState === 'active';
                var wantHelper = configLib.needsHelper(cfg);
                var needsWatcher = wantHelper ? !unitActive : unitActive;
                var wantHttp = Boolean(cfg.enabled && cfg.routeHttpToMuse);
                var httpSt = live.httpRouting || lastHttpStatus;
                var needsHttp = wantHttp ? (httpSt.available !== false && !httpSt.mounted && httpSt.ppAllowAllHttpApps !== false) : Boolean(httpSt.mounted);
                var wrtSt = live.wrt || lastWrtStatus;
                var needsWrt = cfg.wrtDeviceProfile ? !wrtSt.mounted : Boolean(wrtSt.mounted);
                if (!needsWatcher && !needsHttp && !needsWrt) {
                    if (lastError) lastError = null;
                    return null;
                }
                log('root agent connected — syncing runtime (watcher=' + needsWatcher + ' http=' + needsHttp + ' wrt=' + needsWrt + ')');
                var step = Promise.resolve();
                if (needsWatcher) {
                    if (wantHelper) {
                        step = step.then(function () { return helper.startWatcher(cfg, { parentGraceSec: PARENT_GRACE_SEC, ppWhitelistPath: httpSt.path || '' }); });
                    } else {
                        step = step.then(function () {
                            return stopAndRestoreIfNeeded({ tag: 'onAgent(disabled)', swallowRestoreErr: true });
                        });
                    }
                }
                if (needsHttp || (needsWatcher && wantHttp)) {
                    step = step.then(function () { return syncHttpRouting(wantHttp); });
                }
                if (needsWrt) {
                    step = step.then(function () { return syncWrtProfile(Boolean(cfg.wrtDeviceProfile)); });
                }
                return step.then(function () {
                    lastError = null;
                    invalidateStatusCache();
                    return refreshLiveStatus(true);
                });
            }).catch(function (err) {
                lastError = String(err && err.message || err);
                log('onAgent sync error: ' + lastError);
            });
        });
    }

    function stop() {
        running = false;
        invalidateStatusCache();
        var cleanup = serial(function () {
            log('stopping Lossless Audio Bridge — restoring stock (budget ' + STOP_BUDGET_MS + 'ms)...');
            lastDiagnosticReport = '';
            // [N1]: Stop watcher unit FIRST so watcher runs clean teardown (and ExecStopPost handles pp-whitelist if watcher crashed),
            // remove redundant diagnostics cleanup (rm -rf WORK_DIR already removes bundle), skip WRT sha256sum, and only respawn idle wrt-loader if actually unmounted.
            return helper.stopAndCleanup().then(function (rr) {
                return syncWrtProfile(false, { skipSha: true }).catch(function (e) {
                    log('wrt unmount error: ' + (e && e.message || e));
                }).then(function () {
                    if (lastHttpStatus.mounted || lastHttpStatus.available !== false) {
                        return syncHttpRouting(false, { skipStatus: true }).catch(function (e) {
                            log('http routing unmount error: ' + (e && e.message || e));
                        });
                    }
                    return null;
                }).then(function () {
                    return rr;
                });
            }).then(function (rr) {
                lastHelperStatus = { unitState: 'inactive', nativeAudioState: 'inactive', nativeAudioConflict: false, helper: { state: 'restored-stock' } };
                invalidateStatusCache();
                var stopSummary = rr && typeof rr === 'object' ? {
                    ok: rr.ok,
                    message: rr.message,
                    verifyOk: rr.verify ? rr.verify.ok : undefined,
                    allRxpStock: rr.verify ? rr.verify.allRxpStock : undefined
                } : {};
                log('stopped cleanly: ' + JSON.stringify(stopSummary));
            }, function (err) {
                lastError = String(err && err.message || err);
                log('stop error: ' + lastError);
            });
        });

        return new Promise(function (resolve) {
            var settled = false;
            var timer = setTimeout(function () {
                if (settled) return;
                settled = true;
                log('stop budget (' + STOP_BUDGET_MS + 'ms) reached — returning cleanly');
                resolve();
            }, STOP_BUDGET_MS);
            if (timer && typeof timer.unref === 'function') timer.unref();
            cleanup.then(function () {
                if (settled) return;
                settled = true;
                clearTimeout(timer);
                resolve();
            }, function () {
                if (settled) return;
                settled = true;
                clearTimeout(timer);
                resolve();
            });
        });
    }

    // Bug Fix #3: read fresh /tmp/vetro-audio-bridge/status.json (0644 + SMACK "_") directly instead of stale cached lastHelperStatus.helper
    function tryReadDiskHelper() {
        var statusPath = ctx.statusPath || helperLib.STATUS_PATH;
        try {
            if (statusPath && fs.existsSync(statusPath)) {
                var raw = fs.readFileSync(statusPath, 'utf8');
                if (raw) {
                    var parsed = JSON.parse(raw);
                    if (parsed && typeof parsed === 'object') return parsed;
                }
            }
        } catch (e) {}
        return null;
    }

    function tryReadLastVerify() {
        var verifyPath = ctx.lastVerifyPath || helperLib.LAST_VERIFY_PATH;
        try {
            if (verifyPath && fs.existsSync(verifyPath)) {
                var raw = fs.readFileSync(verifyPath, 'utf8');
                if (raw) {
                    var parsed = JSON.parse(raw);
                    if (parsed && typeof parsed === 'object' && !Array.isArray(parsed) && typeof parsed.allRxpStock === 'boolean') {
                        return parsed;
                    }
                }
            }
        } catch (e) {}
        return null;
    }

    function readFreshHelper() {
        var h = tryReadDiskHelper() || lastHelperStatus.helper || {};
        syncNightSessionFromHelper(h);
        return h;
    }

    function formatOutputLabel(outputName) {
        var s = String(outputName || '').toLowerCase();
        if (s === 'tv-speakers') return 'TV Speakers';
        if (s === 'earc') return 'eARC';
        if (s === 'arc') return 'ARC';
        if (s === 'hdmi') return 'HDMI';
        if (s === 'optical') return 'Optical';
        if (s === 'bluetooth') return 'Bluetooth';
        if (s === 'symphony') return 'Q-Symphony';
        if (s === 'optical-symphony') return 'Q-Symphony (Optical)';
        if (s === 'wifi-symphony') return 'Q-Symphony (Wi-Fi)';
        if (s === 'wifi-speaker') return 'Wi-Fi';
        if (s === 'sound-share') return 'SoundShare';
        if (s === 'headphones') return 'Headphones';
        if (s === 'line-out') return 'Line Out';
        if (s === 'usb-headset') return 'USB Audio';
        if (s === 'auracast') return 'Auracast';
        return outputName ? String(outputName) : 'TV';
    }

    function formatShortOutput(outputName) {
        var s = String(outputName || '').toLowerCase();
        if (s === 'tv-speakers') return 'TV';
        if (s === 'earc') return 'eARC';
        if (s === 'arc') return 'ARC';
        if (s === 'hdmi') return 'HDMI';
        if (s === 'optical') return 'Optical';
        if (s === 'bluetooth') return 'BT';
        if (s === 'symphony' || s === 'optical-symphony' || s === 'wifi-symphony') return 'Q-Sym';
        if (s === 'wifi-speaker') return 'Wi-Fi';
        if (s === 'sound-share') return 'Share';
        if (s === 'headphones') return 'HP';
        if (s === 'line-out') return 'Line';
        if (s === 'usb-headset') return 'USB';
        if (s === 'auracast') return 'Aura';
        return 'TV';
    }

    function isDigitalPassThroughOutput(outputName) {
        var s = String(outputName || '').toLowerCase();
        return s === 'earc' || s === 'arc' || s === 'hdmi' || s === 'optical' || s === 'optical-symphony' || s === 'symphony';
    }

    function isAtmosCapableCodec(cUp) {
        return cUp === 'EAC3' || cUp === 'MAT' || cUp === 'AC4' || cUp === 'TRUEHD';
    }

    function formatShortStream(activePath, codec, atmosPresent) {
        if (!activePath || activePath === 'idle') return '';
        if (activePath === 'hdmi-earc-loopback') return 'HDMI-IN';
        var cRaw = String(codec || '').replace(/^\s+|\s+$/g, '');
        var cUp = cRaw.toUpperCase();
        if (atmosPresent && activePath !== 'sw-mmpcmsink' && isAtmosCapableCodec(cUp)) return 'Dolby Atmos';
        if (cUp === 'EAC3') return 'DD+';
        if (cUp === 'AC3') return 'Dolby';
        if (cUp === 'TRUEHD') return 'TrueHD';
        if (cUp === 'DTS' || cUp === 'DTS LBR') return 'DTS';
        if (cUp === 'AAC' || cUp === 'HEAAC LTP') return 'AAC';
        if (cUp === 'OPUS') return 'Opus';
        if (cUp === 'MPEG') return 'MPEG';
        if (cUp === 'MAT') return 'MAT';
        if (cUp === 'AC4') return 'AC-4';
        if (cUp === 'MCH PCM' || cUp === 'LPCM' || cUp === 'PCM') {
            return activePath === 'sw-mmpcmsink' ? 'Lossless' : 'PCM';
        }
        if (!cUp || cUp === 'UNKNOWN' || cUp === 'NONE' || cUp === '0' || cUp === 'IAMF') {
            if (activePath === 'sw-mmpcmsink') return 'Lossless';
            if (activePath === 'plusplayer') return 'Streaming';
            if (activePath === 'hw-mmaudiosink') return 'TV Audio';
            return '';
        }
        return cRaw;
    }

    function status() {
        var cfg = getConfig();
        var h = readFreshHelper();
        var outStr = h.output || 'unknown';
        var isQsymph = outStr === 'symphony' || outStr === 'wifi-symphony' || outStr === 'optical-symphony';
        var symphonyTelemetry = isQsymph ? {
            transport: outStr === 'wifi-symphony' ? 'wifi' : (outStr === 'optical-symphony' ? 'optical' : 'hdmi'),
            symphonyOn: Boolean(h.symphonyOn),
            wifiSymphonyTv: Boolean(h.wifiSymphonyTv),
            mode: h.symphonyMode != null ? h.symphonyMode : null,
            stereoMode: h.symphonyStereoMode != null ? h.symphonyStereoMode : null,
            dspVersion: h.symphonyDspVersion != null ? h.symphonyDspVersion : null,
            soundbarInfo: h.symphonySoundbarInfo != null ? h.symphonySoundbarInfo : null,
            mainOutDelayMs: h.mainOutDelayMs != null ? h.mainOutDelayMs : null,
            spdifOutDelayMs: h.spdifOutDelayMs != null ? h.spdifOutDelayMs : null,
            soundObjectGain: h.soundObjectGain != null ? h.soundObjectGain : null
        } : null;
        return {
            version: VERSION,
            running: running,
            state: h.state || lastHelperStatus.unitState || (running ? 'starting' : 'stopped'),
            musePid: h.musePid || 0,
            mmpcmPatched: Boolean(h.mmpcmPatched),
            output: outStr,
            wifiSymphonyTv: Boolean(h.wifiSymphonyTv),
            symphony: symphonyTelemetry,
            activePath: h.activePath || (h.mmpcmActive ? 'sw-mmpcmsink' : 'idle'),
            dec0Locked: Boolean(h.dec0Locked),
            dec0Codec: h.dec0Codec || 'unknown',
            atmosPresent: Boolean(h.atmosPresent),
            swChannels: h.swChannels != null ? h.swChannels : null,
            soundMode: cfg.soundMode,
            cinemaStyle: cfg.cinemaStyle,
            nightStyle: cfg.nightStyle,
            nightVolumeGuard: cfg.nightVolumeGuard,
            lastNightVolumeGuard: lastNightVolumeGuard,
            effectiveDsp: Boolean(h.effectiveDsp),
            outputMode: h.effectiveOutputMode || cfg.outputMode,
            nightMode: cfg.nightMode,
            nightAutoVolActive: Boolean(h.nightAutoVolActive),
            extraDialog: cfg.extraDialog,
            tvDspGuardMode: cfg.tvDspGuardMode,
            tvDspGuardState: h.tvDspGuardState || (cfg.enabled && cfg.soundMode !== 'original' && cfg.tvDspGuardMode !== 'off' ? 'standby' : 'off'),
            tvEqActive: Boolean(h.tvEqActive),
            tvEqBands: h.tvEqBands || null,
            tv3dActive: Boolean(h.tv3dActive),
            tvAutoVolActive: Boolean(h.tvAutoVolActive),
            tvAiBoostActive: Boolean(h.tvAiBoostActive),
            alsaAutoVol: h.alsaAutoVol != null ? h.alsaAutoVol : null,
            alsaSoundMode: h.alsaSoundMode != null ? h.alsaSoundMode : null,
            tvDspGuardEvents: Array.isArray(h.tvDspGuardEvents) ? h.tvDspGuardEvents : [],
            spdifFormat: h.spdifFormat || 'unknown',
            passThrough: h.passThrough || 'unknown',
            mchPcmOutCh: h.mchPcmOutCh || 'n/a',
            firmwareProfile: h.firmwareProfile || '',
            discoveryMode: h.discoveryMode || '',
            lastVerify: tryReadLastVerify(),
            httpRouting: lastHttpStatus,
            wrtMounted: Boolean(lastWrtStatus.mounted),
            nativeAudioConflict: Boolean(lastHelperStatus.nativeAudioConflict),
            liveDspSupported: h.liveDspSupported !== false,
            capabilities: h.capabilities || null,
            fingerprint: h.fingerprint || (h.capabilities && h.capabilities.fingerprint) || '',
            enabled: cfg.enabled,
            ac3DialogBoost: cfg.ac3DialogBoost,
            effectiveForceSwAc3: Boolean(h.effectiveForceSwAc3),
            eac3DialogBoost: cfg.eac3DialogBoost,
            effectiveForceSwEac3: Boolean(h.effectiveForceSwEac3),
            hdmiPassthroughEnabled: cfg.hdmiPassthrough,
            hdmiPassthroughEdid: cfg.hdmiPassthroughEdid,
            hdmiPassthrough: h.hdmiPassthrough || null,
            lastError: lastError
        };
    }

    function card() {
        var cfg = getConfig();
        var h = readFreshHelper();
        var outputName = h.output || '';
        var ext = configLib.isExternalOutput(outputName);
        var rawPt = String(h.passThrough || '').toLowerCase() === 'on' || String(h.passThrough || '') === '1';
        var isPt = rawPt && isDigitalPassThroughOutput(outputName);
        var activePath = h.activePath || (h.mmpcmActive ? 'sw-mmpcmsink' : 'idle');
        var isHwOrPp = activePath === 'hw-mmaudiosink' || activePath === 'plusplayer';
        var active = configLib.activePresetId(cfg);
        var outShort = formatShortOutput(outputName);

        if (!cfg.enabled) {
            if (cfg.hdmiPassthrough) {
                var hp = h.hdmiPassthrough || null;
                var hpState = hp && hp.state ? String(hp.state) : 'starting';
                var hpVal = hpState === 'loopback-active'
                    ? (hp.activePort ? ('HDMI ' + hp.activePort + ' eARC') : 'Active')
                    : (hpState === 'armed-idle' ? 'Armed' : hpState);
                return {
                    note: 'HDMI-IN Only',
                    choosable: false,
                    rows: [
                        { id: 'status.hdmi', label: 'HDMI-IN Passthrough', value: hpVal.slice(0, 24), ticked: hpState === 'loopback-active' || hpState === 'armed-idle' }
                    ]
                };
            }
            return {
                note: 'Open Web UI',
                choosable: false,
                rows: [
                    { id: 'status.off', label: 'Engine Off', value: '', ticked: false }
                ]
            };
        }

        if (ext && isPt) {
            return {
                note: (outShort + ' · Pass-Through').slice(0, 22),
                choosable: false,
                rows: [
                    { id: 'status.pt', label: 'Pass-Through', value: 'Bitstream', ticked: true }
                ]
            };
        }

        var streamShort = formatShortStream(activePath, h.dec0Codec, h.atmosPresent);
        var note;
        if (ext && isHwOrPp) {
            note = (outShort + ' · TV App').slice(0, 22);
        } else if (streamShort) {
            note = (outShort + ' · ' + streamShort).slice(0, 22);
        } else {
            note = formatOutputLabel(outputName).slice(0, 22);
        }

        var cinemaVal = cfg.cinemaStyle === 'spatial-smooth' ? 'Smooth'
            : (cfg.cinemaStyle === 'amplify-3d' ? 'Loud'
            : (cfg.cinemaStyle === '3d-surround' ? '3D'
            : (cfg.cinemaStyle === 'living-room' ? 'Warm'
            : (cfg.cinemaStyle === 'pure' ? 'Pure' : ''))));

        var nightVal = cfg.nightStyle === 'gentle' ? 'Gentle' : (cfg.nightStyle === 'spatial' ? 'Spatial' : '');

        var rows = [
            { id: 'preset.cinema',    label: 'Cinema',           value: cinemaVal, ticked: active === 'preset.cinema' },
            { id: 'preset.dialog',    label: 'Clear Dialog',     value: '',        ticked: active === 'preset.dialog' },
            { id: 'preset.maxdialog', label: 'Max Dialog',       value: '',        ticked: active === 'preset.maxdialog' },
            { id: 'preset.night',     label: 'Night',            value: nightVal,  ticked: active === 'preset.night' },
            { id: 'preset.original',  label: 'Original (TV Stock)', value: '',        ticked: active === 'preset.original' }
        ];

        return {
            note: note,
            choosable: true,
            rows: rows
        };
    }

    function cardSelect(rowId) {
        var cfg = getConfig();
        var h = readFreshHelper();
        var outputName = h.output || '';
        var patch = null;
        if (rowId === 'toggle.amplify' || rowId === 'cycle.tvDspGuard') {
            patch = { tvDspGuardMode: cfg.tvDspGuardMode === 'full' ? 'keep-tone' : 'full' };
        } else {
            patch = configLib.presetForId(rowId, { output: outputName });
        }
        if (!patch) return Promise.resolve({ ok: false, note: 'Unknown preset' });
        return applyConfigChange(patch).then(function () {
            // Bug Fix #2: return note & choosable so plugin-host.js preserves the card header!
            var nextCard = card();
            return { ok: true, rows: nextCard.rows, note: nextCard.note, choosable: nextCard.choosable };
        }, function (err) {
            return { ok: false, note: String(err && err.message || err).slice(0, 80) };
        });
    }

    function route(req, res, sub) {
        var cleanSub = String(sub || '').replace(/^\/+/, '').split('?')[0];
        var method = String(req && req.method || 'GET').toUpperCase();

        if (method === 'GET' && cleanSub === 'ui') {
            sendHtml(res, 200, ui.renderPage(VERSION));
            return true;
        }
        if (method === 'GET' && cleanSub === 'status') {
            refreshLiveStatus().then(function (st) {
                sendJson(res, 200, st);
            }, function (err) {
                sendJson(res, 500, { error: String(err && err.message || err) });
            });
            return true;
        }
        if (method === 'POST' && cleanSub === 'config') {
            readJsonBody(req, MAX_BODY).then(function (body) {
                return applyConfigChange(body);
            }).then(function (st) {
                sendJson(res, 200, st);
            }, function (err) {
                sendJson(res, 400, { error: String(err && err.message || err) });
            });
            return true;
        }
        if (method === 'POST' && cleanSub === 'verify') {
            serial(function () {
                return helper.verifyStock();
            }).then(function (r) {
                sendJson(res, 200, r);
            }, function (err) {
                sendJson(res, 500, { error: String(err && err.message || err) });
            });
            return true;
        }
        if (method === 'POST' && cleanSub === 'restore') {
            serial(function () {
                lastDiagnosticReport = '';
                invalidateStatusCache();
                var prevRestoreCfg = getConfig();
                var nextRestoreCfg = saveConfig({ enabled: false, wrtDeviceProfile: false, hdmiPassthrough: false });
                // Step down TV Master Volume FIRST if exiting Night Deep, then stop watcher BEFORE --restore-only!
                return runNightVolumeGuardIfNeeded(prevRestoreCfg, nextRestoreCfg).then(function () {
                    return stopAndRestoreIfNeeded({
                        tag: 'POST /restore',
                        attachVerify: true,
                        between: function () {
                            return syncWrtProfile(false).catch(function () {}).then(function () {
                                return syncHttpRouting(false).catch(function () {});
                            }).then(function () {
                                if (typeof ctx.execute === 'function') {
                                    return ctx.execute(diagnostics.buildCleanupCommand(), 2000).catch(function () {});
                                }
                            });
                        }
                    });
                }).then(function (rr) {
                    lastHelperStatus = {
                        unitState: 'inactive',
                        nativeAudioState: lastHelperStatus.nativeAudioState || 'inactive',
                        nativeAudioConflict: Boolean(lastHelperStatus.nativeAudioConflict),
                        helper: { state: 'restored-stock' }
                    };
                    invalidateStatusCache();
                    return rr;
                });
            }).then(function (r) {
                sendJson(res, 200, r);
            }, function (err) {
                sendJson(res, 500, { error: String(err && err.message || err) });
            });
            return true;
        }
        if (method === 'POST' && cleanSub === 'diagnostics/report') {
            serial(function () {
                var sysOut = '';
                var audioOut = '';
                return execChecked(diagnostics.buildSystemProbeCommand(), 12000, 'diagnostics system probe').then(function (r1) {
                    sysOut = String(r1 && r1.stdout || '');
                    return execChecked(diagnostics.buildAudioProbeCommand(), 12000, 'diagnostics audio probe');
                }).then(function (r2) {
                    audioOut = String(r2 && r2.stdout || '');
                    // [QS3]: Skip 30-44 fork Q-Symphony diagnostics probe when TV is on standalone tv-speakers with no Q-Symphony flags
                    var hPre = readFreshHelper();
                    var isStandaloneTv = hPre && hPre.output === 'tv-speakers' && !hPre.symphonyOn && !hPre.wifiSymphonyTv;
                    if (isStandaloneTv) {
                        return { stdout: '=== Q-SYMPHONY ===\n(skipped: standalone tv-speakers)\n' };
                    }
                    return execChecked(diagnostics.buildQsymphonyProbeCommand(), 12000, 'diagnostics q-symphony probe').catch(function (qErr) {
                        return { stdout: '=== Q-SYMPHONY ===\n(probe error: ' + String(qErr && qErr.message || qErr) + ')\n' };
                    });
                }).then(function (r3) {
                    var qsymphOut = String(r3 && r3.stdout || '');
                    var h = readFreshHelper();
                    var report = diagnostics.formatFullReport({
                        version: VERSION,
                        timestamp: new Date().toISOString(),
                        fingerprint: h.fingerprint || '',
                        state: h.state || lastHelperStatus.unitState || 'unknown',
                        output: h.output || 'unknown',
                        activePath: h.activePath || 'idle',
                        firmwareProfile: h.firmwareProfile || '',
                        message: h.message || '',
                        hdmiPassthrough: h.hdmiPassthrough || null,
                        spatialBridge: h.spatialBridge || null,
                        mainOutSource: h.mainOutSource != null ? h.mainOutSource : null,
                        mainOutSourceName: h.mainOutSourceName || '',
                        systemProbe: sysOut,
                        audioProbe: audioOut,
                        qsymphonyProbe: qsymphOut
                    });
                    lastDiagnosticReport = report;
                    log('diagnostics report collected (' + Buffer.byteLength(report, 'utf8') + ' B)');
                    return {
                        ok: true,
                        report: report,
                        bytes: Buffer.byteLength(report, 'utf8'),
                        filename: 'audio-bridge-diagnostics.txt'
                    };
                });
            }).then(function (r) {
                sendJson(res, 200, r);
            }, function (err) {
                sendJson(res, 500, { error: String(err && err.message || err) });
            });
            return true;
        }
        if (method === 'GET' && cleanSub === 'diagnostics/report.txt') {
            if (!lastDiagnosticReport) {
                sendJson(res, 404, { error: 'No diagnostic report generated yet' });
                return true;
            }
            if (!res.writableEnded && !res.finished) {
                res.writeHead(200, {
                    'Content-Type': 'text/plain; charset=utf-8',
                    'Content-Disposition': 'attachment; filename="audio-bridge-diagnostics.txt"',
                    'Cache-Control': 'no-store'
                });
                res.end(lastDiagnosticReport);
            }
            return true;
        }
        if (method === 'POST' && cleanSub === 'diagnostics/bundle') {
            readJsonBody(req, MAX_BODY).then(function (body) {
                var includeSdp = Boolean(body && body.includeSdpAlsa === true);
                var includeHdmi = Boolean(body && body.includeHdmiModules === true);
                return serial(function () {
                    return execChecked(diagnostics.buildArchiveCommand({ includeSdpAlsa: includeSdp, includeHdmiModules: includeHdmi }), 30000, 'diagnostics bundle').then(function (r) {
                        var parsed = diagnostics.parseArchiveOutput(r && r.stdout);
                        if (!parsed.bytes || !parsed.files.length) {
                            throw new Error('Diagnostics archive was empty');
                        }
                        log('diagnostics bundle built (' + parsed.bytes + ' B, ' + parsed.files.length + ' files' + (includeSdp ? ', +sdp_alsa.ko' : '') + (includeHdmi ? ', +hdmi' : '') + ')');
                        return {
                            ok: true,
                            bytes: parsed.bytes,
                            sha256: parsed.sha256,
                            files: parsed.files,
                            includeSdpAlsa: includeSdp,
                            includeHdmiModules: includeHdmi,
                            filename: 'tizen-audio-bins.tar.gz'
                        };
                    });
                });
            }).then(function (r) {
                sendJson(res, 200, r);
            }, function (err) {
                sendJson(res, 500, { error: String(err && err.message || err) });
            });
            return true;
        }
        if (method === 'GET' && cleanSub === 'diagnostics/bundle') {
            var bundlePath = ctx.bundlePath || diagnostics.BUNDLE_PATH;
            var st;
            try {
                st = fs.statSync(bundlePath);
            } catch (e) {
                sendJson(res, 404, { error: 'Diagnostics bundle not found. Generate it first.' });
                return true;
            }
            if (!st || !st.isFile() || st.size <= 0 || st.size > diagnostics.MAX_BUNDLE_BYTES) {
                sendJson(res, 404, { error: 'Diagnostics bundle invalid or exceeds size limit.' });
                return true;
            }
            if (!res.writableEnded && !res.finished) {
                res.writeHead(200, {
                    'Content-Type': 'application/gzip',
                    'Content-Disposition': 'attachment; filename="tizen-audio-bins.tar.gz"',
                    'Content-Length': String(st.size),
                    'Cache-Control': 'no-store'
                });
                var stream = fs.createReadStream(bundlePath);
                stream.on('error', function () {
                    if (!res.writableEnded && !res.finished) {
                        try { res.end(); } catch (e) {}
                    }
                });
                stream.pipe(res);
            }
            return true;
        }
        return false;
    }

    return {
        start: start,
        stop: stop,
        onAgent: onAgent,
        status: status,
        route: route,
        card: card,
        cardSelect: cardSelect
    };
};
