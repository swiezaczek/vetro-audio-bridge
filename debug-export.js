'use strict';

var fs = require('fs');
var path = require('path');
var urlModule = require('url');
var crypto = require('crypto');

var MAX_REPORT_BYTES = 400 * 1024;
var MAX_SHARD_JSONL_BYTES = 100 * 1024;

function maskPrivateIpv4(ip) {
    var s = String(ip || '');
    s = s.replace(/\b192\.168\.\d{1,3}\.\d{1,3}\b/g, '192.168.X.X');
    s = s.replace(/\b10\.\d{1,3}\.\d{1,3}\.\d{1,3}\b/g, '10.X.X.X');
    s = s.replace(/\b172\.(?:1[6-9]|2\d|3[0-1])\.\d{1,3}\.\d{1,3}\b/g, '172.X.X.X');
    return s;
}

function redactUrl(rawUrl) {
    if (!rawUrl || typeof rawUrl !== 'string') return '';
    var trimmed = rawUrl.replace(/^\s+|\s+$/g, '');
    if (!trimmed) return '';
    if (!/^https?:\/\//i.test(trimmed)) {
        var mFileExt = /(\.[a-z0-9]{1,7})$/i.exec(trimmed);
        return '[file' + (mFileExt ? (':' + mFileExt[1].toLowerCase()) : '') + ']';
    }
    try {
        var parsed = urlModule.parse(trimmed, false);
        var host = String(parsed.hostname || '').toLowerCase();
        var hash = host ? crypto.createHash('sha256').update(host, 'utf8').digest('hex').slice(0, 8) : '00000000';
        var cat = 'remote';
        if (!host) cat = 'unknown';
        else if (host === '127.0.0.1' || host === 'localhost' || host === '::1') cat = 'loopback';
        else if (host.indexOf('192.168.') === 0 || host.indexOf('10.') === 0 ||
            /^172\.(?:1[6-9]|2\d|3[0-1])\./.test(host) || /\.local$/.test(host)) {
            cat = 'lan';
        }
        var p = String(parsed.pathname || '');
        var extM = /(\.[a-z0-9]{1,7})$/i.exec(p);
        var ext = extM ? extM[1].toLowerCase() : '';
        var q = String(parsed.query || '');
        var qCount = q ? q.split('&').filter(function (x) { return x.length > 0; }).length : 0;
        var proto = parsed.protocol || 'http:';
        return proto + '//[' + cat + ':' + hash + ']' + ext + (qCount > 0 ? ('?params=' + qCount) : '');
    } catch (e) {
        return '[REDACTED_URL]';
    }
}

function redactText(text) {
    if (text == null) return '';
    var s = String(text);
    if (!s) return '';
    s = s.replace(/\x00/g, '');
    s = s.replace(/https?:\/\/[^\s\x22\x27<>]+/g, '[REDACTED_URL]');
    s = s.replace(/((?:authorization|cookie|set-cookie)\s*[:=]\s*)[^\r\n]+/gi, '$1[REDACTED]');
    s = s.replace(/([?&](?:token|key|apikey|api_key|auth|sig|signature|pass|password|secret)=)[^&\s\x22\x27]+/gi, '$1[REDACTED]');
    s = s.replace(/\/s\/[0-9a-fA-F]{32}\//g, '/s/[REDACTED_TOKEN]/');
    s = maskPrivateIpv4(s);
    s = s.replace(/\b(?:[0-9a-fA-F]{2}[:-]){5}[0-9a-fA-F]{2}\b/g, 'XX:XX:XX:XX:XX:XX');
    s = s.replace(/((?:serial|duid|device_id|mac_addr)\s*[:=]\s*)[^\r\n]+/gi, '$1[REDACTED]');
    return s;
}

function summarizeNetworkInterfaces(ifaces) {
    var out = [];
    if (!ifaces || typeof ifaces !== 'object') return out;
    var names = Object.keys(ifaces);
    for (var i = 0; i < names.length; i++) {
        var name = names[i];
        var list = ifaces[name];
        if (!Array.isArray(list)) continue;
        for (var j = 0; j < list.length; j++) {
            var item = list[j];
            if (!item) continue;
            var fam = String(item.family || '');
            var addr = String(item.address || '');
            var masked = addr;
            if (fam === 'IPv4' || fam === '4') {
                masked = addr === '127.0.0.1' ? '127.0.0.1' : maskPrivateIpv4(addr);
                if (masked === addr && addr.indexOf('127.') !== 0) {
                    masked = 'PUBLIC_IPV4';
                }
            } else if (addr && addr !== '::1') {
                masked = addr.indexOf('fe80') === 0 ? 'fe80::[REDACTED]' : '[IPV6_REDACTED]';
            }
            out.push({
                iface: name,
                family: fam,
                internal: Boolean(item.internal),
                address: masked
            });
        }
    }
    return out;
}

function buildSystemSnapshotCommand() {
    return [
        'echo "===SEC:TIME==="',
        'date -u +%Y-%m-%dT%H:%M:%SZ 2>/dev/null || true',
        'cat /proc/uptime 2>/dev/null || true',
        'echo "===SEC:OS==="',
        'uname -a 2>/dev/null || true',
        'cat /etc/tizen-release 2>/dev/null || true',
        'tr -d "\\000" < /proc/device-tree/model 2>/dev/null || cat /proc/device-tree/model 2>/dev/null || true',
        'echo ""',
        'grep -iE "model|version|firmware|tizen|platform|board" /etc/info.ini /etc/version 2>/dev/null | grep -ivE "serial|duid|mac|key|pass" | head -n 40 || true',
        'echo "===SEC:DOTNET_LIBS==="',
        '/usr/bin/dotnet --version 2>/dev/null || true',
        'ls -laL /usr/lib/libavformat* /usr/lib/libavcodec* /usr/lib/libavutil* /usr/lib/libswresample* /usr/local/lib/libavcodec* /usr/local/lib/libavutil* /usr/lib/libppi-mm-audioout* 2>/dev/null | head -n 50 || true',
        'echo "===SEC:ASOUND==="',
        'cat /proc/asound/cards 2>/dev/null || true',
        'echo "---DEVICES---"',
        'cat /proc/asound/devices 2>/dev/null || true',
        'echo "---PCM---"',
        'cat /proc/asound/pcm 2>/dev/null || true',
        'echo "---DEV_SND---"',
        'ls -la /dev/snd 2>/dev/null | head -n 40 || true',
        'echo "---COMPR---"',
        'for f in /proc/asound/card*/compr*/info /proc/asound/card*/compr*/status; do [ -r "$f" ] && echo "[$f]" && head -n 20 "$f"; done 2>/dev/null || true',
        'echo "---ELD---"',
        'for f in /proc/asound/card*/eld*; do [ -r "$f" ] && echo "[$f]" && head -n 30 "$f"; done 2>/dev/null || true',
        'echo "===SEC:AMIXER_CONTROLS==="',
        'CARD=0',
        'if ! amixer -c 0 controls >/dev/null 2>&1; then',
        '  if amixer -c 1 controls >/dev/null 2>&1; then CARD=1; elif amixer -c 2 controls >/dev/null 2>&1; then CARD=2; fi',
        'fi',
        'echo "active_card=$CARD"',
        'amixer -c $CARD controls 2>/dev/null | head -n 300 || true',
        'echo "===SEC:AMIXER_CGET==="',
        'for n in $(amixer -c $CARD controls 2>/dev/null | grep -iE "earc|arc|spdif|hdmi|pass|dec1|main out|avsync|delay|latency|lip|pcm|mat|edid|caps|sound|speaker|optical|bt|wifi|remote|qsymphony|audio info|spdiftx|all out" | cut -d, -f1 | cut -d= -f2 | head -n 48); do',
        '  amixer -c $CARD cget numid=$n 2>/dev/null || true',
        'done',
        'for c in "mch pcm output channel" "main out source connect" "dec1 out all lock state" "connction main" "dsp1 working state" "mm out skip cnt" "mm out repeat cnt" "main out current pts"; do amixer -c $CARD cget "name=$c" 2>/dev/null || true; done',
        'echo "===SEC:TV_DSP==="',
        'echo "spk=$(vconftool get file/private/sound/feature/SpeakerSelection 2>/dev/null)"',
        'echo "auto_vol_vconf=$(vconftool get db/menu/user_set/auto_volume 2>/dev/null)"',
        'echo "aitech=$(vconftool get db/aitech/enable 2>/dev/null)"',
        'echo "sm0=$(busctl --timeout=1 call org.tizen.tv.avoc /org/tizen/tv/avoc org.tizen.tv.avoc.AvOutputControl GetSoundMode u 0 2>/dev/null)"',
        'echo "sm1=$(busctl --timeout=1 call org.tizen.tv.avoc /org/tizen/tv/avoc org.tizen.tv.avoc.AvOutputControl GetSoundMode u 1 2>/dev/null)"',
        'echo "av0=$(busctl --timeout=1 call org.tizen.tv.avoc /org/tizen/tv/avoc org.tizen.tv.avoc.AvOutputControl GetAutoVolume u 0 2>/dev/null)"',
        'echo "av1=$(busctl --timeout=1 call org.tizen.tv.avoc /org/tizen/tv/avoc org.tizen.tv.avoc.AvOutputControl GetAutoVolume u 1 2>/dev/null)"',
        'echo "ai=$(busctl --timeout=1 call org.tizen.tv.avoc /org/tizen/tv/avoc org.tizen.tv.avoc.AvOutputControl GetAiAudioSceneBased 2>/dev/null)"',
        'echo "chk_sm=$(busctl --timeout=1 call org.tizen.tv.avoc /org/tizen/tv/avoc org.tizen.tv.avoc.AvOutputControl CheckSoundMode 2>/dev/null)"',
        'echo "chk_av=$(busctl --timeout=1 call org.tizen.tv.avoc /org/tizen/tv/avoc org.tizen.tv.avoc.AvOutputControl CheckAutoVolume 2>/dev/null)"',
        'for c in "dnse ai sound" "dnse scene info" "dnse auto vol" "ai ava enable"; do amixer -c 0 cget "name=$c" 2>/dev/null || true; done',
        'amixer -c 1 cget "name=amp eq enable" 2>/dev/null || true',
        'echo "===SEC:DMESG==="',
        'dmesg 2>/dev/null | wc -l || true',
        'echo "---FILTERED---"',
        'dmesg 2>/dev/null | grep -iE "ADBG|AV_SYNC|Codec\\[|UnderFlw|FirstFeed|MCH PCM|dev\\[7\\]|comprC2D|DEC1|earc|spdif|hdmi|arc|sdp_alsa|IsrI2sTx4|pass.?through|edid|cec|(^|[^a-z])oom([^a-z]|$)|killed process|segfault|uep|selp|smack|audio-bridge|dotnet" | tail -n 250 || true',
        'echo "===SEC:SERVICE_SYS==="',
        'systemctl status vetro-audio-bridge.service --no-pager 2>/dev/null | head -n 30 || true',
        'echo "---LOAD_MEM---"',
        'cat /proc/loadavg 2>/dev/null || true',
        'free -m 2>/dev/null || head -n 12 /proc/meminfo 2>/dev/null || true',
        'ps -eo pid,pcpu,pmem,rss,comm 2>/dev/null | grep -iE "dotnet|vetro|node|avplay|player" | head -n 20 || true'
    ].join('\n');
}

function parseSystemSnapshot(rawStdout) {
    var out = {
        TIME: '',
        OS: '',
        DOTNET_LIBS: '',
        ASOUND: '',
        AMIXER_CONTROLS: '',
        AMIXER_CGET: '',
        TV_DSP: '',
        DMESG: '',
        SERVICE_SYS: ''
    };
    var text = String(rawStdout || '');
    var markerRe = /^===SEC:([A-Z0-9_]+)===$/gm;
    var matches = [];
    var m;
    while ((m = markerRe.exec(text)) !== null) {
        matches.push({ name: m[1], idx: m.index, end: m.index + m[0].length });
    }
    for (var i = 0; i < matches.length; i++) {
        var cur = matches[i];
        var nextIdx = (i + 1 < matches.length) ? matches[i + 1].idx : text.length;
        var slice = text.slice(cur.end, nextIdx).replace(/^\r?\n/, '').replace(/\r?\n$/, '');
        if (out.hasOwnProperty(cur.name)) {
            out[cur.name] = slice;
        }
    }
    return out;
}

function parseDmesgTimestamp(line) {
    var m = /\[\s*(\d+\.\d+)\s*\]/.exec(String(line || ''));
    return m ? parseFloat(m[1]) : null;
}

function extractFirstFeedToRendererMs(dmesgText) {
    var lines = String(dmesgText || '').split(/\r?\n/);
    var lastFirstFeedSec = null;
    var bestDeltaMs = null;
    for (var i = 0; i < lines.length; i++) {
        var l = lines[i];
        if (l.indexOf('FirstFeed') >= 0) {
            var t1 = parseDmesgTimestamp(l);
            if (t1 !== null) lastFirstFeedSec = t1;
        } else if (lastFirstFeedSec !== null && /MCH PCM Renderer|Renderer Start/i.test(l)) {
            var t2 = parseDmesgTimestamp(l);
            if (t2 !== null) {
                var dMs = Math.round((t2 - lastFirstFeedSec) * 100000) / 100;
                if (dMs >= 0 && dMs <= 5000) bestDeltaMs = dMs;
                lastFirstFeedSec = null;
            }
        }
    }
    return bestDeltaMs;
}

function extractAmixerValuesFromRaw(rawSnapshot) {
    var text = String(rawSnapshot || '');
    var res = {};
    var blocks = text.split(/numid=\d+/);
    for (var i = 1; i < blocks.length; i++) {
        var b = blocks[i];
        var nameM = /name=\x27([^\x27]+)\x27/.exec(b);
        if (!nameM) continue;
        var valM = /:\s*values=([^\r\n]+)/.exec(b);
        if (!valM) continue;
        var rawVal = valM[1].replace(/^\s+|\s+$/g, '');
        var itemRe = /Item\s+#(\d+)\s+\x27([^\x27]+)\x27/g;
        var im;
        var resolved = rawVal;
        while ((im = itemRe.exec(b)) !== null) {
            if (im[1] === rawVal) { resolved = im[2]; break; }
        }
        res[nameM[1]] = resolved;
    }
    return res;
}

function hasEventNamed(events, needle) {
    if (!Array.isArray(events)) return false;
    for (var i = 0; i < events.length; i++) {
        var e = events[i];
        if (!e) continue;
        var s = String(e.evt || e.name || '') + ' ' + String(e.cat || '') + ' ' + String(e.msg || '');
        if (s.indexOf(needle) >= 0) return true;
    }
    return false;
}

function analyzeAnomalies(bundleData) {
    var list = [];
    bundleData = bundleData || {};
    var st = bundleData.status || {};
    var pr = st.platformReport || null;
    var daemonSnap = bundleData.daemon || {};
    var live = daemonSnap.live || null;
    var session = (live && live.activeSession) || (live && live.lastSession) || daemonSnap.diskLastSession || null;
    var sysParsed = (bundleData.system && bundleData.system.parsed) || {};
    var dmesgAll = String(sysParsed.DMESG || '');
    var setupStr = String(bundleData.setup || '') + ' ' + String(bundleData.symptom || '');
    var daemonEvents = (live && live.events) || daemonSnap.diskEvents || [];
    var nodeEvents = bundleData.shardEvents || [];
    var manualSnaps = bundleData.manualSnapshots || [];

    var liveSnaps = (session && Array.isArray(session.liveSnapshots)) ? session.liveSnapshots : [];
    for (var sIdx = 0; sIdx < liveSnaps.length; sIdx++) {
        var ls = liveSnaps[sIdx];
        if (ls && ls.dmesg && Array.isArray(ls.dmesg.lines)) {
            dmesgAll += '\n' + ls.dmesg.lines.join('\n');
        }
    }

    if (pr && pr.supported === false) {
        list.push({
            severity: 'CRITICAL',
            code: 'PLATFORM_UNSUPPORTED',
            message: 'Platform check failed: ' + (pr.error || (pr.missingSymbols || []).join(', ') || 'unsupported')
        });
    }

    if (daemonSnap.crashLog) {
        list.push({
            severity: 'CRITICAL',
            code: 'DAEMON_CRASH_LOG_PRESENT',
            message: 'Unhandled exception or crash log found in runtime/daemon-crash.log.'
        });
    }

    if (daemonSnap.launchError) {
        list.push({
            severity: 'CRITICAL',
            code: 'DAEMON_LAUNCH_ERROR',
            message: 'Last daemon launch failed: ' + String(daemonSnap.launchError).slice(0, 140)
        });
    }

    if (/\b(?:oom|oom-killer|segfault)\b|out of memory|killed process|uep.*not signed|\bselp\b.*(?:deny|denied|block|fail)/i.test(dmesgAll)) {
        list.push({
            severity: 'CRITICAL',
            code: 'KERNEL_OOM_OR_SEGV_IN_DMESG',
            message: 'Kernel dmesg contains OOM / segfault / UEP / SELP fault markers.'
        });
    }

    if (!session) {
        list.push({
            severity: 'INFO',
            code: 'NO_PLAYBACK_CAPTURED',
            message: 'No active or persisted playback session found yet. Play a lossless track for 10-20s with Audio Bridge enabled for full playback telemetry.'
        });
    } else {
        var sAlsa = session.alsa || {};
        var t1 = sAlsa.lastAfterActivate || null;
        var t2Snap = null;
        for (var i = 0; i < liveSnaps.length; i++) {
            if (liveSnaps[i] && liveSnaps[i].tag === 'T2_LIVE_PLAYING') {
                t2Snap = liveSnaps[i];
                break;
            }
        }
        if (!t2Snap && liveSnaps.length > 0) t2Snap = liveSnaps[0];

        var sStatus = session.status || {};
        var outFmt = sStatus.outputFormat || {};
        var isAutoMch = outFmt.mode !== 'stereo-downmix';
        var earcOnAtT1 = t1 && String(t1.earcEnabled).toLowerCase() === 'on';

        if (earcOnAtT1 && isAutoMch && t1.spdifFormat && t1.spdifFormat !== 'MCH PCM') {
            list.push({
                severity: 'CRITICAL',
                code: 'EARC_FORMAT_MISMATCH',
                message: 'eARC is ON and outputMode is auto-mch, but spdif out format at T1_AFTER_ACTIVATE was "' + t1.spdifFormat + '" instead of "MCH PCM".'
            });
        }

        if (t2Snap && t2Snap.alsa && t2Snap.alsa.rawSnapshot) {
            var t2Vals = extractAmixerValuesFromRaw(t2Snap.alsa.rawSnapshot);
            var t2Mute = t2Vals['main out mute'];
            var t2Fmt = t2Vals['spdif out format'];
            var t2Earc = t2Vals['earc out enable'];
            var t2Pt = t2Vals['pass through out'];
            if (t2Mute === 'on') {
                list.push({
                    severity: 'CRITICAL',
                    code: 'EARC_CLOBBERED_POST_START',
                    message: 'During T2_LIVE_PLAYING (+2.5s), main out mute became "on" (TV policy daemon or AVPlay muted DEC1).'
                });
            }
            if ((earcOnAtT1 || t2Earc === 'on') && isAutoMch && t2Fmt && t2Fmt !== 'MCH PCM') {
                list.push({
                    severity: 'CRITICAL',
                    code: 'EARC_CLOBBERED_POST_START',
                    message: 'During T2_LIVE_PLAYING (+2.5s), spdif out format reverted/changed to "' + t2Fmt + '" instead of "MCH PCM".'
                });
            }
            if ((earcOnAtT1 || t2Earc === 'on') && t2Pt === 'on') {
                list.push({
                    severity: 'WARN',
                    code: 'EARC_PASSTHROUGH_STUCK_ON',
                    message: 'pass through out is "on" during DEC1 PCM playback, which can silence MCH PCM on eARC.'
                });
            }
        }

        if (/earc|soundbar|avr|sonos|denon|samsung\s*q|arc/i.test(setupStr)) {
            var curEarc = (st.lastAlsa && st.lastAlsa.earcEnabled) || (t1 && t1.earcEnabled) || 'unknown';
            if (curEarc !== 'on') {
                list.push({
                    severity: 'WARN',
                    code: 'EARC_DETECTION_SUSPECT',
                    message: 'User mentioned eARC/AVR/soundbar ("' + setupStr.slice(0, 60).replace(/\s+/g, ' ') + '"), but "earc out enable" reported "' + curEarc + '". Check Section 4 amixer controls for model-specific control names.'
                });
            }
        }

        var guardMode = (t1 && t1.tvDspGuard) || sStatus.tvDspGuard || (st.config && st.config.tvDspGuard) || 'full';
        var tvSpkActive = (t1 && t1.standaloneTvSpeakers === true) || sStatus.standaloneTvSpeakers === true ||
            (t1 && String(t1.earcEnabled).toLowerCase() === 'off' && String(t1.arcEnabled).toLowerCase() === 'off' && t1.standaloneTvSpeakers !== false);
        var guardEngagedAtT1 = t1 && t1.tvDspGuardEngaged === true;
        var guardEngagedNow = sStatus.tvDspGuardEngaged === true;
        if (guardMode !== 'off' && tvSpkActive && !guardEngagedAtT1 && !guardEngagedNow) {
            list.push({
                severity: 'WARN',
                code: 'TV_DSP_GUARD_NOT_ENGAGED',
                message: 'TV DSP Guard is set to "' + guardMode + '" on standalone TV speakers, but did not report engaged during playback.'
            });
        }

        var peaks = session.pcmPeaks || {};
        var chDb = Array.isArray(peaks.channelsDb) ? peaks.channelsDb : [];
        var audioOut = session.audioOut || {};
        if ((audioOut.writtenFrames || 0) > 0 && chDb.length > 0) {
            var maxDb = -144.0;
            for (var c = 0; c < chDb.length; c++) {
                if (typeof chDb[c] === 'number' && chDb[c] > maxDb) maxDb = chDb[c];
            }
            if (maxDb <= -120.0) {
                list.push({
                    severity: 'CRITICAL',
                    code: 'PCM_ALL_ZERO_OUTPUT',
                    message: 'Decoder wrote ' + audioOut.writtenFrames + ' frames to DEC1, but all sampled output channels are <= -120 dBFS (silent PCM).'
                });
            }
        }

        var dec = session.decoder || {};
        if ((dec.decodeErrorCount || 0) > 0) {
            list.push({
                severity: 'WARN',
                code: 'DECODE_ERRORS_DETECTED',
                message: 'AudioDecoder logged ' + dec.decodeErrorCount + ' decode errors (last rc=' + dec.lastDecodeErrorRc + ').'
            });
        }
        if (dec.firstRawFrame && (dec.firstRawFrame.rawSr <= 0 || dec.firstRawFrame.rawSr > 768000)) {
            list.push({
                severity: 'CRITICAL',
                code: 'ABI_RAW_FRAME_MISMATCH',
                message: 'Suspicious raw AVFrame sampleRate=' + dec.firstRawFrame.rawSr + ' before fallback — possible FFmpeg struct offset mismatch on this firmware.'
            });
        }

        var syncStats = session.syncStats || {};
        if ((syncStats.maxAbsDriftMs || 0) > 250) {
            list.push({
                severity: 'WARN',
                code: 'HIGH_DRIFT',
                message: 'Peak A/V drift reached ' + syncStats.maxAbsDriftMs + ' ms (avg ' + (syncStats.driftAvgMs || 0) + ' ms).'
            });
        }
        var counters = session.counters || {};
        if ((counters.resyncCount || 0) >= 2) {
            list.push({
                severity: 'WARN',
                code: 'FREQUENT_RESYNC',
                message: 'Session triggered ' + counters.resyncCount + ' hard resyncs (holds=' + (counters.holdCount || 0) + ').'
            });
        }
        if ((audioOut.lastUnderrunCount || sStatus.underruns || 0) > 0) {
            list.push({
                severity: 'WARN',
                code: 'UNDERRUNS_DETECTED',
                message: 'PpiAudioOut reported underruns=' + (audioOut.lastUnderrunCount || sStatus.underruns) + ' (enobufs=' + (audioOut.enobufsCount || 0) + ').'
            });
        }

        var httpInfo = dec.http || {};
        if ((httpInfo.stallReconnectCount || 0) > 0 || (httpInfo.errorReconnectCount || 0) > 0 || (httpInfo.lastHttpStatus || 0) >= 400) {
            list.push({
                severity: 'WARN',
                code: 'HTTP_NETWORK_ISSUES',
                message: 'HttpRangeAvio observed stalls=' + (httpInfo.stallReconnectCount || 0) + ', reconnectErrors=' + (httpInfo.errorReconnectCount || 0) + ', lastStatus=' + (httpInfo.lastHttpStatus || 0) + (httpInfo.lastNetworkError ? (' (' + httpInfo.lastNetworkError + ')') : '')
            });
        }
    }

    if (/UnderFlw/i.test(dmesgAll)) {
        list.push({
            severity: 'WARN',
            code: 'UNDERFLW_IN_DMESG',
            message: 'Kernel dmesg shows "UnderFlw" events in hardware DSP pipeline.'
        });
    }
    if (/dev\[7\] buffer empty/i.test(dmesgAll)) {
        list.push({
            severity: 'WARN',
            code: 'DEV7_EMPTY_IN_DMESG',
            message: 'Kernel dmesg shows "dev[7] buffer empty" stalls on comprC2D7.'
        });
    }
    if (/AV_SYNC\(UNLOCK\)/i.test(dmesgAll)) {
        list.push({
            severity: 'WARN',
            code: 'AV_SYNC_UNLOCK_IN_DMESG',
            message: 'Kernel dmesg shows "AV_SYNC(UNLOCK)" transitions.'
        });
    }

    if (hasEventNamed(nodeEvents, 'watchdog_expired') || hasEventNamed(daemonEvents, 'daemon_session_expired')) {
        list.push({
            severity: 'CRITICAL',
            code: 'WATCHDOG_EXPIRED',
            message: 'Watchdog expired during playback (missing /session/sync heartbeats > 12-15s), forcing ALSA restore.'
        });
    }

    if ((st.rejected403 || 0) > 0) {
        list.push({
            severity: 'WARN',
            code: 'HTTP_403_REJECTED',
            message: 'HTTP API rejected ' + st.rejected403 + ' requests with 403 (check LAN IP / Host header allowlist).'
        });
    }

    if (manualSnaps.length > 0 && !session) {
        list.push({
            severity: 'INFO',
            code: 'MANUAL_SNAPSHOTS_PRESENT',
            message: manualSnaps.length + ' manual snapshot(s) captured while idle.'
        });
    }

    var firstFeedMs = extractFirstFeedToRendererMs(dmesgAll);
    return {
        anomalies: list,
        firstFeedToRendererMs: firstFeedMs
    };
}

function capBlock(str, maxChars) {
    var s = String(str || '');
    if (s.length <= maxChars) return s;
    var half = Math.floor(maxChars * 0.45);
    return s.slice(0, half) + '\n... [TRIMMED ' + (s.length - maxChars) + ' CHARS] ...\n' + s.slice(s.length - half);
}

function safeJsonPretty(obj, maxChars) {
    var txt;
    try { txt = JSON.stringify(obj, null, 2); } catch (e) { txt = String(obj); }
    return capBlock(txt, maxChars || 24000);
}

function formatJsonlEvents(arr, maxChars) {
    if (!Array.isArray(arr) || arr.length === 0) return '(none)';
    var lines = [];
    for (var i = 0; i < arr.length; i++) {
        try {
            lines.push(typeof arr[i] === 'string' ? arr[i] : JSON.stringify(arr[i]));
        } catch (e) {}
    }
    return capBlock(lines.join('\n'), maxChars || 32000);
}

function formatAiReport(bundleData) {
    bundleData = bundleData || {};
    var nowIso = bundleData.generatedAt || new Date().toISOString();
    var st = bundleData.status || {};
    var cfg = st.config || {};
    var daemonSnap = bundleData.daemon || {};
    var live = daemonSnap.live || null;
    var session = (live && live.activeSession) || (live && live.lastSession) || daemonSnap.diskLastSession || null;
    var sys = bundleData.system || {};
    var sysParsed = sys.parsed || {};
    var triage = analyzeAnomalies(bundleData);
    var anomalies = triage.anomalies;

    var uptimeAnchor = '';
    if (sysParsed.TIME) {
        uptimeAnchor = sysParsed.TIME.replace(/\r?\n/g, ' | ');
    } else if (live && live.uptimeSec != null) {
        uptimeAnchor = (live.utcIso || nowIso) + ' | uptime=' + live.uptimeSec + 's';
    } else {
        uptimeAnchor = nowIso + ' | uptime=unknown';
    }

    var out = [];
    out.push('# Vetro Lossless Audio Bridge — AI-Ready Full Debug Report');
    out.push('Generated (UTC): ' + nowIso);
    out.push('Shard Version: ' + (st.version || 'unknown') + ' | Full Debug Mode: ' + (cfg.debugMode ? 'ON' : 'OFF (Always-On Blackbox)'));
    out.push('Clock Anchor (UTC / /proc/uptime): ' + uptimeAnchor);
    out.push('Privacy: Debrid URLs, query tokens, Authorization/Cookie headers, private LAN IPs, MACs, and session tokens are automatically redacted.');
    if (bundleData.setup) out.push('User Setup (Soundbar/AVR/TV): ' + String(bundleData.setup));
    if (bundleData.symptom) out.push('User Symptom: ' + String(bundleData.symptom));
    if (triage.firstFeedToRendererMs !== null) {
        out.push('Measured dmesg FirstFeed -> MCH PCM Renderer Start: ' + triage.firstFeedToRendererMs + ' ms');
    }
    out.push('');
    out.push('## 0. AI Triage & Auto-Detected Anomalies');
    if (anomalies.length === 0) {
        out.push('- [OK] No automated anomalies detected.');
    } else {
        for (var i = 0; i < anomalies.length; i++) {
            out.push('- [' + anomalies[i].severity + '] ' + anomalies[i].code + ': ' + anomalies[i].message);
        }
    }

    out.push('');
    out.push('## 1. Environment, Libraries & Platform Report');
    if (sys.error) {
        out.push('System snapshot note/error: ' + sys.error);
    }
    out.push('### OS & Hardware');
    out.push(capBlock(sysParsed.OS || '(unavailable)', 4000));
    out.push('### .NET & Native System Libraries');
    out.push(capBlock(sysParsed.DOTNET_LIBS || '(unavailable)', 4000));
    out.push('### Platform Check Report');
    out.push(safeJsonPretty(st.platformReport || null, 4000));
    out.push('### Network Interfaces (Redacted)');
    out.push(safeJsonPretty(bundleData.netInterfaces || [], 2000));
    out.push('### Service & Memory/CPU');
    out.push(capBlock(sysParsed.SERVICE_SYS || '(unavailable)', 4000));

    out.push('');
    out.push('## 2. Shard Config, Mode & Live Status');
    out.push(safeJsonPretty({
        enabled: st.enabled,
        running: st.running,
        listening: st.listening,
        mode: st.mode,
        port: st.port,
        daemonRunning: st.daemonRunning,
        rejected403: st.rejected403 || 0,
        httpErrors: st.errors || 0,
        lastError: st.lastError || null,
        config: cfg,
        lastAlsa: st.lastAlsa || null
    }, 6000));

    out.push('');
    out.push('## 3. ALSA Audio Topology (/proc/asound & compr*)');
    out.push(capBlock(sysParsed.ASOUND || '(unavailable)', 12000));

    out.push('');
    out.push('## 4. ALSA Mixer Controls (Current State)');
    out.push('### Full Control List (amixer controls)');
    out.push(capBlock(sysParsed.AMIXER_CONTROLS || '(unavailable)', 14000));
    out.push('### Detailed Audio / eARC / ARC / SPDIF / DEC1 Controls (amixer cget)');
    out.push(capBlock(sysParsed.AMIXER_CGET || '(unavailable)', 28000));
    out.push('### TV Sound & DSP State (AVOC / vconf / dnse)');
    out.push(capBlock(sysParsed.TV_DSP || '(unavailable)', 4000));

    out.push('');
    out.push('## 5. In-Playback Hardware Snapshots (T0 / T1 / T2_LIVE / T3 / Manual)');
    if (session) {
        out.push('### ALSA State Machine (Resolve / T0_BEFORE / T1_AFTER / T3_RESTORE)');
        out.push(safeJsonPretty({
            alsa: session.alsa || null,
            t3AfterRestore: session.t3AfterRestore || null
        }, 12000));
        out.push('### Live Snapshots Captured During Playback');
        out.push(safeJsonPretty(session.liveSnapshots || [], 32000));
    } else {
        out.push('(no playback session recorded)');
    }
    if (Array.isArray(bundleData.manualSnapshots) && bundleData.manualSnapshots.length > 0) {
        out.push('### Manual Snapshots');
        out.push(safeJsonPretty(bundleData.manualSnapshots, 16000));
    }

    out.push('');
    out.push('## 6. Playback Session Summary, Track Table & Sync/Drift Timeline');
    if (session) {
        var sessionMeta = {
            sessionId: session.sessionId,
            reason: session.reason,
            openedAtUtc: session.openedAtUtc,
            capturedAtUtc: session.capturedAtUtc,
            uptimeSec: session.uptimeSec,
            firstFrameLatencyMs: session.firstFrameLatencyMs,
            counters: session.counters,
            syncStats: session.syncStats,
            pcmPeaks: session.pcmPeaks,
            status: session.status,
            decoder: session.decoder,
            resampler: session.resampler,
            audioOut: session.audioOut,
            lastError: session.lastError
        };
        out.push(safeJsonPretty(sessionMeta, 26000));
        out.push('### Sync Timeline Samples');
        out.push(formatJsonlEvents(session.syncSamples || [], 24000));
    } else {
        out.push('(no playback session summary)');
    }

    out.push('');
    out.push('## 7. Daemon Flight Recorder Events (C# .NET JSONL)');
    var mergedDaemonEvts = [];
    if (live && Array.isArray(live.events) && live.events.length > 0) {
        mergedDaemonEvts = live.events;
    } else if (Array.isArray(daemonSnap.diskEvents)) {
        mergedDaemonEvts = daemonSnap.diskEvents;
    }
    out.push(formatJsonlEvents(mergedDaemonEvts, 36000));

    out.push('');
    out.push('## 8. Shard & HTTP API Trace (Node.js)');
    out.push(formatJsonlEvents(bundleData.shardEvents || [], 24000));
    if (Array.isArray(st.logs) && st.logs.length > 0) {
        out.push('### Node Status Ring Logs');
        out.push(capBlock(st.logs.join('\n'), 4000));
    }

    out.push('');
    out.push('## 9. Kernel Audio / eARC / DSP Log (dmesg filtered)');
    out.push(capBlock(sysParsed.DMESG || '(unavailable)', 32000));

    out.push('');
    out.push('## 10. Daemon Crash / Launch Error Log');
    out.push(capBlock(daemonSnap.crashLog || daemonSnap.launchError || '(none)', 8000));

    var rawBody = redactText(out.join('\n'));
    var maxBodyBudget = MAX_REPORT_BYTES - 256;
    if (Buffer.byteLength(rawBody, 'utf8') > maxBodyBudget) {
        rawBody = capBlock(rawBody, Math.floor(maxBodyBudget * 0.85));
    }
    var bodyBytes = Buffer.byteLength(rawBody, 'utf8');
    var sha8 = crypto.createHash('sha256').update(rawBody, 'utf8').digest('hex').slice(0, 8);
    var footer = '\n=== END OF AUDIO BRIDGE DEBUG REPORT (bodyBytes=' + bodyBytes + ' | sha256=' + sha8 + ') ===\n';
    var fullReport = rawBody + footer;

    return {
        reportText: fullReport,
        bytes: Buffer.byteLength(fullReport, 'utf8'),
        sha256: sha8,
        anomalies: anomalies,
        firstFeedToRendererMs: triage.firstFeedToRendererMs
    };
}

function appendShardEvent(runtimeDir, evtObj) {
    if (!runtimeDir) return;
    try {
        var file = path.join(runtimeDir, 'shard-events.jsonl');
        if (fs.existsSync(file)) {
            var st = fs.statSync(file);
            if (st.size >= MAX_SHARD_JSONL_BYTES) {
                try { fs.renameSync(file, file + '.prev'); } catch (e) {}
            }
        }
        var line = redactText(JSON.stringify(evtObj)) + '\n';
        fs.appendFileSync(file, line, { encoding: 'utf8', mode: 384 });
    } catch (e) {}
}

function readTextFileCapped(filePath, maxBytes) {
    try {
        if (!filePath || !fs.existsSync(filePath)) return '';
        var stat = fs.statSync(filePath);
        var cap = maxBytes || 65536;
        if (stat.size <= cap) {
            return fs.readFileSync(filePath, 'utf8');
        }
        var fd = fs.openSync(filePath, 'r');
        try {
            var buf = Buffer.alloc ? Buffer.alloc(cap) : new Buffer(cap);
            var n = fs.readSync(fd, buf, 0, cap, stat.size - cap);
            return '...[head truncated]...\n' + buf.slice(0, n).toString('utf8');
        } finally {
            fs.closeSync(fd);
        }
    } catch (e) {
        return '';
    }
}

function readJsonFileSafe(filePath) {
    try {
        if (!filePath || !fs.existsSync(filePath)) return null;
        var raw = fs.readFileSync(filePath, 'utf8');
        return raw ? JSON.parse(raw) : null;
    } catch (e) {
        return null;
    }
}

function saveLastExport(runtimeDir, reportText, meta) {
    if (!runtimeDir) return null;
    try {
        var txtPath = path.join(runtimeDir, 'last-debug-export.txt');
        var metaPath = path.join(runtimeDir, 'last-debug-export.meta.json');
        var tmpTxt = txtPath + '.tmp';
        fs.writeFileSync(tmpTxt, reportText, { encoding: 'utf8', mode: 384 });
        fs.renameSync(tmpTxt, txtPath);
        if (meta) {
            var tmpMeta = metaPath + '.tmp';
            fs.writeFileSync(tmpMeta, JSON.stringify(meta), { encoding: 'utf8', mode: 384 });
            fs.renameSync(tmpMeta, metaPath);
        }
        return txtPath;
    } catch (e) {
        return null;
    }
}

function loadLastExport(runtimeDir) {
    if (!runtimeDir) return null;
    var txtPath = path.join(runtimeDir, 'last-debug-export.txt');
    var metaPath = path.join(runtimeDir, 'last-debug-export.meta.json');
    var text = readTextFileCapped(txtPath, MAX_REPORT_BYTES + 1024);
    if (!text) return null;
    var meta = readJsonFileSafe(metaPath) || {};
    return { text: text, meta: meta };
}

function clearRuntimeDebugFiles(runtimeDir) {
    if (!runtimeDir) return;
    var names = [
        'daemon-events.jsonl',
        'daemon-events.jsonl.prev',
        'shard-events.jsonl',
        'shard-events.jsonl.prev',
        'last-session-debug.json',
        'last-session-debug.json.tmp',
        'daemon-crash.log',
        'last-launch-error.txt',
        'last-debug-export.txt',
        'last-debug-export.meta.json'
    ];
    for (var i = 0; i < names.length; i++) {
        try {
            var p = path.join(runtimeDir, names[i]);
            if (fs.existsSync(p)) fs.unlinkSync(p);
        } catch (e) {}
    }
}

module.exports = {
    MAX_REPORT_BYTES: MAX_REPORT_BYTES,
    redactUrl: redactUrl,
    redactText: redactText,
    summarizeNetworkInterfaces: summarizeNetworkInterfaces,
    buildSystemSnapshotCommand: buildSystemSnapshotCommand,
    parseSystemSnapshot: parseSystemSnapshot,
    extractFirstFeedToRendererMs: extractFirstFeedToRendererMs,
    analyzeAnomalies: analyzeAnomalies,
    formatAiReport: formatAiReport,
    appendShardEvent: appendShardEvent,
    readTextFileCapped: readTextFileCapped,
    readJsonFileSafe: readJsonFileSafe,
    saveLastExport: saveLastExport,
    loadLastExport: loadLastExport,
    clearRuntimeDebugFiles: clearRuntimeDebugFiles
};
