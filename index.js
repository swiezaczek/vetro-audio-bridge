'use strict';

var fs = require('fs');
var os = require('os');
var path = require('path');
var configLib = require('./config.js');
var helperLib = require('./helper-manager.js');
var ppWhitelist = require('./pp-whitelist.js');
var wrtProfile = require('./wrt-profile.js');
var ui = require('./ui.js');

var VERSION = '1.0.0';
var MAX_BODY = 16384;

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
    return [
        cfg.enabled ? 'true' : 'false',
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
        Number(cfg.httpBufferingTimeSec).toFixed(2)
    ].join('|');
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
    var lastHttpStatus = { mounted: false, isStock: true, ppAllowAllHttpApps: null };
    var lastWrtStatus = { mounted: false, currentSha256: '', isStock: true };
    var queue = Promise.resolve();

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
        var cur = getConfig();
        var merged = {};
        var ck = Object.keys(cur);
        for (var i = 0; i < ck.length; i++) merged[ck[i]] = cur[ck[i]];
        var pk = Object.keys(patch || {});
        for (var j = 0; j < pk.length; j++) merged[pk[j]] = patch[pk[j]];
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

    function syncHttpRouting(enableRoute) {
        if (typeof ctx.execute !== 'function') {
            return Promise.resolve(lastHttpStatus);
        }
        if (!enableRoute) {
            return execChecked(ppWhitelist.buildUninstallCommand(), 8000, 'ppWhitelistUninstall').then(function (r) {
                lastHttpStatus = ppWhitelist.parseStatusOutput(r && r.stdout);
                log('http routing off: mounted=' + lastHttpStatus.mounted + ' allowHttp=' + lastHttpStatus.ppAllowAllHttpApps);
                return lastHttpStatus;
            });
        }
        var readStockPromise;
        if (ctx.ppStockWhitelistPath) {
            readStockPromise = execChecked(ppWhitelist.buildStatusCommand(), 4000, 'ppWhitelistStatus').then(function (r) {
                var st = ppWhitelist.parseStatusOutput(r && r.stdout);
                if (st.mounted) {
                    return execChecked(ppWhitelist.buildUninstallCommand(), 8000, 'ppWhitelistPreUnmount');
                }
                return r;
            }).then(function () {
                return fs.readFileSync(ctx.ppStockWhitelistPath, 'utf8');
            });
        } else {
            readStockPromise = execChecked(ppWhitelist.buildReadStockCommand(), 8000, 'ppWhitelistReadStock').then(function (r) {
                return ppWhitelist.extractMarkedJson(r && r.stdout);
            });
        }

        function rollbackHttp(err) {
            return ctx.execute(ppWhitelist.buildUninstallCommand(), 6000).then(function (ur) {
                if (ur && ur.stdout) lastHttpStatus = ppWhitelist.parseStatusOutput(ur.stdout);
                throw err;
            }, function () {
                throw err;
            });
        }

        return readStockPromise.then(function (stockText) {
            var transformed = ppWhitelist.transformWhitelistJson(stockText);
            if (!transformed.originalAllowHttp) {
                return execChecked(ppWhitelist.buildStatusCommand(), 4000, 'ppWhitelistStockStatus').then(function (r) {
                    lastHttpStatus = ppWhitelist.parseStatusOutput(r && r.stdout);
                    log('http routing already false in stock: mounted=' + lastHttpStatus.mounted);
                    return lastHttpStatus;
                });
            }
            var stageInput = writeStageTemp('.vab-pp-in-', '.ini', transformed.source);
            return execChecked(ppWhitelist.buildInstallFromFileCommand(stageInput), 10000, 'ppWhitelistInstall').then(function (res) {
                try { if (fs.existsSync(stageInput)) fs.unlinkSync(stageInput); } catch (e) {}
                return res;
            }, function (err) {
                try { if (fs.existsSync(stageInput)) fs.unlinkSync(stageInput); } catch (e) {}
                throw err;
            }).then(function () {
                return execChecked(ppWhitelist.buildStatusCommand(), 4000, 'ppWhitelistPostStatus');
            }).then(function (r) {
                var st = ppWhitelist.parseStatusOutput(r && r.stdout);
                if (!st.mounted || st.ppAllowAllHttpApps !== false) {
                    throw new Error('ppWhitelist mount verification failed (mounted=' + st.mounted + ' allowHttp=' + st.ppAllowAllHttpApps + ')');
                }
                lastHttpStatus = st;
                log('http routing on: mounted=' + lastHttpStatus.mounted + ' allowHttp=' + lastHttpStatus.ppAllowAllHttpApps);
                return lastHttpStatus;
            });
        }).catch(rollbackHttp);
    }

    function syncWrtProfile(enableWrt) {
        if (typeof ctx.execute !== 'function') {
            return Promise.resolve(lastWrtStatus);
        }
        if (!enableWrt) {
            return execChecked(wrtProfile.buildUninstallCommand(), 8000, 'wrtUninstall').then(function (r) {
                lastWrtStatus = wrtProfile.parseStatusOutput(r && r.stdout);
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

    function refreshLiveStatus() {
        if (typeof ctx.execute !== 'function') {
            return Promise.resolve({
                version: VERSION,
                running: running,
                config: getConfig(),
                unitState: lastHelperStatus.unitState,
                nativeAudioState: lastHelperStatus.nativeAudioState || 'inactive',
                nativeAudioConflict: Boolean(lastHelperStatus.nativeAudioConflict),
                helper: lastHelperStatus.helper,
                httpRouting: lastHttpStatus,
                wrt: lastWrtStatus,
                lastError: lastError,
                logs: logs.slice()
            });
        }
        return helper.readStatus().catch(function () {
            return lastHelperStatus;
        }).then(function (hs) {
            lastHelperStatus = hs;
            return ctx.execute(ppWhitelist.buildStatusCommand(), 4000).catch(function () {
                return null;
            });
        }).then(function (pr) {
            if (pr && pr.stdout) lastHttpStatus = ppWhitelist.parseStatusOutput(pr.stdout);
            return ctx.execute(wrtProfile.buildStatusCommand(), 4000).catch(function () {
                return null;
            });
        }).then(function (wr) {
            if (wr && wr.stdout) lastWrtStatus = wrtProfile.parseStatusOutput(wr.stdout);
            return {
                version: VERSION,
                running: running,
                config: getConfig(),
                unitState: lastHelperStatus.unitState,
                nativeAudioState: lastHelperStatus.nativeAudioState || 'inactive',
                nativeAudioConflict: Boolean(lastHelperStatus.nativeAudioConflict),
                helper: lastHelperStatus.helper,
                httpRouting: lastHttpStatus,
                wrt: lastWrtStatus,
                lastError: lastError,
                logs: logs.slice()
            };
        });
    }

    function applyConfigChange(patch) {
        return serial(function () {
            var prev = getConfig();
            var next = saveConfig(patch);
            lastError = null;
            var watcherRestarted = false;
            var p;
            if (!next.enabled) {
                // Keep 0 MB idle RAM when disabled and guarantee stock restoration without race
                p = helper.stopUnitOnly().catch(function () {}).then(function () {
                    return syncHttpRouting(false).catch(function (hErr) {
                        log('http routing unmount error: ' + (hErr && hErr.message || hErr));
                    });
                }).then(function () {
                    return helper.restoreNow();
                });
            } else {
                p = helper.readStatus().catch(function () {
                    return { unitState: 'inactive', nativeAudioState: 'inactive', nativeAudioConflict: false, helper: null };
                }).then(function (st) {
                    lastHelperStatus = st;
                    if (running && st.unitState !== 'active') {
                        watcherRestarted = true;
                        return helper.startWatcher(next);
                    }
                    return helper.writeHelperConfig(next);
                }).then(function () {
                    var prevWantHttp = Boolean(prev.enabled && prev.routeHttpToMuse);
                    var nextWantHttp = Boolean(next.enabled && next.routeHttpToMuse);
                    var needsHttpMount = nextWantHttp && !lastHttpStatus.mounted && lastHttpStatus.ppAllowAllHttpApps !== false;
                    if (prevWantHttp !== nextWantHttp || watcherRestarted || needsHttpMount || (!nextWantHttp && lastHttpStatus.mounted)) {
                        return syncHttpRouting(nextWantHttp).catch(function (hErr) {
                            if (nextWantHttp) {
                                saveConfig({ routeHttpToMuse: false });
                            }
                            throw hErr;
                        });
                    }
                    return null;
                });
            }
            if (prev.wrtDeviceProfile !== next.wrtDeviceProfile) {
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
                log('config updated: enabled=' + next.enabled + ' gain=+' + next.tvParityGainDb + 'dB fc=+' + next.dialogBoostDb + 'dB extra=' + next.extraDialog + ' night=' + next.nightMode + ' outMode=' + next.outputMode + ' guard=' + next.tvDspGuardMode + ' httpRoute=' + next.routeHttpToMuse + ' wrt=' + next.wrtDeviceProfile);
                var expectedFp = expectedHelperFingerprint(next);
                function waitHelperSync(live, left) {
                    if (!next.enabled || !running || typeof ctx.execute !== 'function' || left <= 0) {
                        return live;
                    }
                    if (live.unitState !== 'active' || !live.helper || typeof live.helper.configFingerprint !== 'string' || live.helper.configFingerprint === expectedFp) {
                        return live;
                    }
                    return delayMs(40).then(function () {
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
                return refreshLiveStatus().then(function (live) {
                    return waitHelperSync(live, 6);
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
        var p;
        if (cfg.enabled) {
            p = helper.startWatcher(cfg).then(function () {
                return syncHttpRouting(Boolean(cfg.routeHttpToMuse));
            });
        } else {
            p = helper.stopUnitOnly().catch(function () {}).then(function () {
                return syncHttpRouting(false).catch(function () {});
            }).then(function () {
                return helper.restoreNow().catch(function () {});
            });
        }
        return p.then(function () {
            if (cfg.wrtDeviceProfile) {
                return syncWrtProfile(true);
            }
            return null;
        }).then(function () {
            lastError = null;
            return refreshLiveStatus();
        }, function (err) {
            return refreshLiveStatus().catch(function () {}).then(function () {
                throw err;
            });
        });
    }

    function start() {
        return serial(function () {
            running = true;
            lastError = null;
            log('starting Lossless Audio Bridge v' + VERSION);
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
            return refreshLiveStatus().then(function (live) {
                var cfg = getConfig();
                var unitActive = live.unitState === 'active';
                var needsWatcher = cfg.enabled ? !unitActive : unitActive;
                var wantHttp = Boolean(cfg.enabled && cfg.routeHttpToMuse);
                var httpSt = live.httpRouting || lastHttpStatus;
                var needsHttp = wantHttp ? (!httpSt.mounted && httpSt.ppAllowAllHttpApps !== false) : Boolean(httpSt.mounted);
                var wrtSt = live.wrt || lastWrtStatus;
                var needsWrt = cfg.wrtDeviceProfile ? !wrtSt.mounted : Boolean(wrtSt.mounted);
                if (!needsWatcher && !needsHttp && !needsWrt) {
                    if (lastError) lastError = null;
                    return null;
                }
                log('root agent connected — syncing runtime (watcher=' + needsWatcher + ' http=' + needsHttp + ' wrt=' + needsWrt + ')');
                var step = Promise.resolve();
                if (needsWatcher) {
                    if (cfg.enabled) {
                        step = step.then(function () { return helper.startWatcher(cfg); });
                    } else {
                        step = step.then(function () { return helper.stopUnitOnly().catch(function () {}); })
                            .then(function () { return helper.restoreNow().catch(function () {}); });
                    }
                }
                if (needsHttp || (needsWatcher && cfg.enabled)) {
                    step = step.then(function () { return syncHttpRouting(wantHttp); });
                }
                if (needsWrt) {
                    step = step.then(function () { return syncWrtProfile(Boolean(cfg.wrtDeviceProfile)); });
                }
                return step.then(function () {
                    lastError = null;
                    return refreshLiveStatus();
                });
            }).catch(function (err) {
                lastError = String(err && err.message || err);
                log('onAgent sync error: ' + lastError);
            });
        });
    }

    function stop() {
        return serial(function () {
            running = false;
            log('stopping Lossless Audio Bridge — restoring stock...');
            return syncWrtProfile(false).catch(function (e) {
                log('wrt unmount error: ' + (e && e.message || e));
            }).then(function () {
                return syncHttpRouting(false).catch(function (e) {
                    log('http routing unmount error: ' + (e && e.message || e));
                });
            }).then(function () {
                return helper.stopAndCleanup();
            }).then(function (rr) {
                lastHelperStatus = { unitState: 'inactive', nativeAudioState: 'inactive', nativeAudioConflict: false, helper: { state: 'restored-stock' } };
                log('stopped cleanly: ' + JSON.stringify(rr || {}));
            }, function (err) {
                lastError = String(err && err.message || err);
                log('stop error: ' + lastError);
            });
        });
    }

    function status() {
        var cfg = getConfig();
        var h = lastHelperStatus.helper || {};
        return {
            version: VERSION,
            running: running,
            state: h.state || lastHelperStatus.unitState || (running ? 'starting' : 'stopped'),
            musePid: h.musePid || 0,
            output: h.output || 'unknown',
            effectiveDsp: Boolean(h.effectiveDsp),
            outputMode: h.effectiveOutputMode || cfg.outputMode,
            nightMode: cfg.nightMode,
            extraDialog: cfg.extraDialog,
            tvDspGuardState: h.tvDspGuardState || (cfg.enabled && cfg.tvDspGuardMode !== 'off' ? 'standby' : 'off'),
            spdifFormat: h.spdifFormat || 'unknown',
            passThrough: h.passThrough || 'unknown',
            httpRouting: lastHttpStatus,
            wrtMounted: Boolean(lastWrtStatus.mounted),
            nativeAudioConflict: Boolean(lastHelperStatus.nativeAudioConflict),
            liveDspSupported: true,
            enabled: cfg.enabled,
            lastError: lastError
        };
    }

    function card() {
        var cfg = getConfig();
        var h = lastHelperStatus.helper || {};
        var outputName = h.output || '';
        var active = configLib.activePresetId(cfg, outputName);
        var outModeLbl = (h.effectiveOutputMode || cfg.outputMode) === 'stereo-downmix' ? '2.0' : 'MCH';
        var dspLbl = !cfg.enabled ? 'Stock' : (h.effectiveDsp ? ('F32LE ' + outModeLbl) : ('Bit-Exact ' + outModeLbl));
        var note = outputName ? ('Output: ' + outputName + ' · ' + dspLbl) : 'Layer 0A · Live DSP';
        return {
            note: note,
            choosable: true,
            rows: [
                { id: 'preset.cinema',      label: 'Cinema',             value: '+6 dB + Limiter',     ticked: active === 'preset.cinema' },
                { id: 'preset.dialog',      label: 'Clear Dialog',       value: '+6 dB / FC +6 dB',    ticked: active === 'preset.dialog' },
                { id: 'preset.night',       label: 'Night',              value: 'DNSE Night +3/+3 dB', ticked: active === 'preset.night' },
                { id: 'preset.bitexact',    label: 'Bit-Exact',          value: '0 dB S24LE',          ticked: active === 'preset.bitexact' },
                { id: 'preset.off',         label: 'Stock (Off)',        value: 'Restored',            ticked: active === 'preset.off' },
                { id: 'toggle.extraDialog', label: 'Extra Dialog +3 dB', value: cfg.extraDialog ? 'On (+3 dB)' : 'Off', ticked: Boolean(cfg.extraDialog) }
            ]
        };
    }

    function cardSelect(rowId) {
        var cfg = getConfig();
        var h = lastHelperStatus.helper || {};
        var outputName = h.output || '';
        var ext = configLib.isExternalOutput(outputName);
        var patch = null;
        if (rowId === 'toggle.extraDialog') {
            var nextExtra = !cfg.extraDialog;
            patch = { extraDialog: nextExtra };
            if (nextExtra) {
                if (!cfg.enabled) patch.enabled = true;
                if (!cfg.limiterEnabled && cfg.tvParityGainDb === 0 && cfg.dialogBoostDb === 0) {
                    patch.limiterEnabled = true;
                }
                if (ext && cfg.earcDspMode === 'bit-exact') {
                    patch.earcDspMode = 'keep-dsp';
                }
            }
        } else {
            patch = configLib.presetForId(rowId, { output: outputName });
        }
        if (!patch) return Promise.resolve({ ok: false, note: 'Unknown preset' });
        return applyConfigChange(patch).then(function () {
            return { ok: true, rows: card().rows };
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
                saveConfig({ enabled: false, wrtDeviceProfile: false });
                // Stop watcher FIRST so --restore-only never races with the running watcher on /proc/<pid>/mem!
                return helper.stopUnitOnly().catch(function () {}).then(function () {
                    return syncWrtProfile(false).catch(function () {});
                }).then(function () {
                    return syncHttpRouting(false).catch(function () {});
                }).then(function () {
                    return helper.restoreNow();
                }).then(function (rr) {
                    lastHelperStatus = {
                        unitState: 'inactive',
                        nativeAudioState: lastHelperStatus.nativeAudioState || 'inactive',
                        nativeAudioConflict: Boolean(lastHelperStatus.nativeAudioConflict),
                        helper: { state: 'restored-stock' }
                    };
                    return rr;
                });
            }).then(function (r) {
                sendJson(res, 200, r);
            }, function (err) {
                sendJson(res, 500, { error: String(err && err.message || err) });
            });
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
