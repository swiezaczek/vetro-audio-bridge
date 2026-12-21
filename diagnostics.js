'use strict';

var BUNDLE_DIR = '/tmp/vetro-audio-bridge';
var BUNDLE_PATH = BUNDLE_DIR + '/tizen-audio-bins.tar.gz';
var BUNDLE_TMP_PATH = BUNDLE_PATH + '.tmp';
var MAX_BUNDLE_BYTES = 32 * 1024 * 1024;
var MAX_REPORT_BYTES = 256 * 1024;

function buildSystemProbeCommand() {
    return [
        'echo "=== ARCH & TIZEN ==="',
        'uname -m 2>/dev/null || true',
        'cat /etc/tizen-release 2>/dev/null || true',
        'grep "^MemTotal:" /proc/meminfo 2>/dev/null || true',
        'echo "=== MUSE SERVICE ==="',
        'systemctl cat muse-server.service 2>/dev/null | grep -iE "ExecStart|Memory|User|Smack" || true',
        'echo "=== MUSE MAPS ==="',
        'MPID=$(pidof muse-server 2>/dev/null | awk \'{print $1}\'); [ -n "$MPID" ] && grep -E "libmmfplayer|libgstffmpeg|libgstmmpcmsink|libavcodec|libgstreamer" /proc/$MPID/maps 2>/dev/null || true',
        'echo "=== PATHS ==="',
        'ls -la /usr/share/dotnet/shared/Microsoft.NETCore.App/ /etc/mmfw_player.ini /hal/etc/multimedia/mmfw_player.ini /opt/usr/apps/multimedia/models/plusplayer_whitelist_conf.ini /etc/multimedia/models/plusplayer_whitelist_conf.ini /etc/multimedia/plusplayer_whitelist_conf.ini /hal/etc/multimedia/plusplayer_whitelist_conf.ini /etc/plusplayer_whitelist_conf.ini /usr/etc/plusplayer_whitelist_conf.ini /usr/lib*/gstreamer-1.0/libgstaudiobuffersplit.so /usr/share/wrt/app/src/runtime.js 2>/dev/null || true',
        'echo "=== LIB SHA256 ==="',
        'sha256sum /usr/lib*/libmmfplayer.so.0.* /usr/lib*/gstreamer-1.0/libgstffmpeg.so /usr/lib*/gstreamer-1.0/libgstmmpcmsink.so 2>/dev/null || true',
        'echo "=== HDMI ==="',
        'grep -Hi hdmi /sys/class/video4linux/video*/name 2>/dev/null; ls /sys/devices/platform/sdp-power/devices/sdp-hdmi 2>/dev/null; grep -E "hdmi|vab_" /proc/modules 2>/dev/null; for k in memory/system/source_type memory/pm/state; do vconftool get $k 2>/dev/null; done || true'
    ].join('; ');
}

function buildAudioProbeCommand() {
    return [
        'echo "=== GSTREAMER ==="',
        'gst-inspect-1.0 2>/dev/null | grep -iE "ffdec_(truehd|dca|ac3|eac3)|avdec_(truehd|dca|ac3|eac3)|mmpcm|mmpure|alsasink|rglimiter|audioconvert" || true',
        'echo "=== ALSA CARDS ==="',
        'cat /proc/asound/cards 2>/dev/null || true',
        'echo "=== ALSA CONTROLS ==="',
        'for c in 0 1 2 3; do amixer -c $c controls 2>/dev/null | grep -iE "main out|earc|arc|spdif|pass through|mch pcm|dnse|dec0|dec1|speaker|symphony|atmos|sound mode" | sed "s/^/c$c: /"; done',
        'amixer -c 0 cget \'name=mch pcm output channel\' 2>/dev/null || true',
        'amixer -c 0 cget \'name=main out source select\' 2>/dev/null | grep -E "Item #|: *values=" || true',
        'echo "=== SPEAKER SELECTION ==="',
        'vconftool get file/private/sound/feature/SpeakerSelection 2>/dev/null || buxton2ctl get system file/private/sound/feature/SpeakerSelection 2>/dev/null || true',
        'echo "=== FOREGROUND ==="',
        'for k in memory/appfw/current_fullscreen_appid memory/appfw/current_partial_appid memory/eden/show_status; do vconftool get $k 2>/dev/null; done || true',
        'echo "=== AVOC ==="',
        'busctl introspect org.tizen.tv.avoc /org/tizen/tv/avoc 2>/dev/null | grep -E "SoundMode|AutoVolume|AiAudio|7band|Earc|GameMode|Nordig" || true'
    ].join('; ');
}

function buildQsymphonyProbeCommand() {
    var alsaControls = [
        "'symphony sound enable'",
        "'symphony sound mode'",
        "'symphony soundbar info'",
        "'symphony dsp version'",
        "'symphony stereo mode'",
        "'wifi symphony tv enable'",
        "'wifi speaker connected'",
        "'wifi speaker position'",
        "'sound blend mode'",
        "'sound object gain control'",
        "'main out delay'",
        "'speaker out delay'",
        "'spdif out delay'",
        "'speaker out gain'",
        "'spdif out gain'"
    ].join(' ');
    var buxtonKeys = [
        'db/acm-service/speakersystemmode',
        'db/acm/ext_last_symphony_info',
        'db/acm/ext_last_symphony_name',
        'db/acm/qsymphonyConfigure',
        'db/ssc/QSymphonyAvailable',
        'db/ssc/last_connection_route',
        'db/ssc/private_last_qsymphony_connection',
        'db/ssc/show_symphony',
        'db/hdmicec_service/ext_audio_vendor_id',
        'db/sp-kpi/soundbar_status_code',
        'memory/acm-service/receiver_format_support',
        'memory/acm-service/receiver_atmos_support',
        'memory/nam/wifi_qsymphony_info',
        'memory/ssc/connected_external_model_info'
    ].join(' ');
    return [
        'echo "=== Q-SYMPHONY ==="',
        'for n in ' + alsaControls + '; do amixer -c 0 cget "name=$n" 2>/dev/null || true; done',
        'amixer -c 1 cget \'name=amp center speaker mode\' 2>/dev/null || true',
        // [QS3]: Check buxton2ctl once; skip 14x vconftool fallback forks on missing keys when buxton2ctl is installed
        'HB=0; command -v buxton2ctl >/dev/null 2>&1 && HB=1',
        'for k in ' + buxtonKeys + '; do case "$k" in memory/*) L=memory;; *) L=system;; esac; if [ $HB = 1 ]; then echo "$k=$(buxton2ctl get "$L" "$k" 2>/dev/null || true)"; else echo "$k=$(vconftool get "$k" 2>/dev/null || true)"; fi; done'
    ].join('; ');
}

function buildArchiveCommand(opts) {
    var includeSdp = Boolean(opts && opts.includeSdpAlsa === true);
    var includeHdmi = Boolean(opts && opts.includeHdmiModules === true);
    var parts = [
        'mkdir -p ' + BUNDLE_DIR,
        'rm -f ' + BUNDLE_TMP_PATH,
        'FILES=""',
        'for f in /usr/lib*/libmmfplayer.so.0.* /usr/lib*/gstreamer-1.0/libgstffmpeg.so /usr/lib*/gstreamer-1.0/libgstmmpcmsink.so /etc/mmfw_player.ini /hal/etc/multimedia/mmfw_player.ini /opt/usr/apps/multimedia/models/plusplayer_whitelist_conf.ini /etc/multimedia/models/plusplayer_whitelist_conf.ini /etc/multimedia/plusplayer_whitelist_conf.ini /hal/etc/multimedia/plusplayer_whitelist_conf.ini /etc/plusplayer_whitelist_conf.ini /usr/etc/plusplayer_whitelist_conf.ini /usr/share/wrt/app/src/runtime.js; do [ -f "$f" ] && FILES="$FILES $f"; done'
    ];
    if (includeSdp) {
        parts.push('SDP=$(find /lib/modules /usr/lib/modules -name "sdp_alsa.ko" -type f 2>/dev/null | awk \'NR==1{print}\')');
        parts.push('[ -n "$SDP" ] && [ -f "$SDP" ] && FILES="$FILES $SDP"');
    }
    if (includeHdmi) {
        parts.push('KREL=$(uname -r 2>/dev/null); KD=/lib/modules/$KREL/kernel; [ -d "$KD" ] || KD=/usr/lib/modules/$KREL/kernel');
        parts.push('for f in "$KD/crypto/cmac.ko" "$KD/soc/sdp_hdmi.ko" "$KD/tztv_hdmi_switch_api.ko" /lib/firmware/hdmiedid/4K_1/2.0/hdmi* /lib/firmware/hdmiedid/4K_1/2.1FS/hdmi*; do [ -f "$f" ] && FILES="$FILES $f"; done');
    }
    parts.push('[ -n "$FILES" ] || { echo "ERR=no-files"; exit 1; }');
    parts.push('tar -czf ' + BUNDLE_TMP_PATH + ' $FILES || { rm -f ' + BUNDLE_TMP_PATH + '; exit 1; }');
    parts.push('chmod 0644 ' + BUNDLE_TMP_PATH);
    parts.push('chsmack -a _ ' + BUNDLE_TMP_PATH + ' 2>/dev/null || true');
    parts.push('mv -f ' + BUNDLE_TMP_PATH + ' ' + BUNDLE_PATH);
    parts.push('BYTES=$(wc -c < ' + BUNDLE_PATH + ' | tr -d " ")');
    parts.push('SHA256=$(sha256sum ' + BUNDLE_PATH + ' 2>/dev/null | awk \'{print $1}\')');
    parts.push('echo "BYTES=$BYTES"');
    parts.push('echo "SHA256=$SHA256"');
    parts.push('echo "FILES=$FILES"');
    return parts.join('; ');
}

function buildCleanupCommand() {
    return 'rm -f ' + BUNDLE_PATH + ' ' + BUNDLE_TMP_PATH;
}

function parseArchiveOutput(stdout) {
    var text = String(stdout || '');
    var lines = text.split(/\r?\n/);
    var bytes = 0;
    var sha256 = '';
    var files = [];
    for (var i = 0; i < lines.length; i++) {
        var line = lines[i];
        if (line.indexOf('BYTES=') === 0) {
            var n = parseInt(line.slice(6).replace(/^\s+|\s+$/g, ''), 10);
            if (!isNaN(n) && n >= 0) bytes = n;
        } else if (line.indexOf('SHA256=') === 0) {
            sha256 = line.slice(7).replace(/^\s+|\s+$/g, '');
        } else if (line.indexOf('FILES=') === 0) {
            var rawFiles = line.slice(6).replace(/^\s+|\s+$/g, '');
            if (rawFiles) {
                files = rawFiles.split(/\s+/);
            }
        }
    }
    return {
        bytes: bytes,
        sha256: sha256,
        files: files
    };
}

function formatFullReport(info) {
    info = info || {};
    var lines = [
        '=== Lossless Audio Bridge Diagnostics ===',
        'Version: ' + String(info.version || 'unknown'),
        'Timestamp: ' + String(info.timestamp || new Date().toISOString()),
        'Fingerprint: ' + String(info.fingerprint || '(unavailable)'),
        'State: ' + String(info.state || 'unknown') + ' | Output: ' + String(info.output || 'unknown') + ' | Path: ' + String(info.activePath || 'idle'),
    ];
    if (info.firmwareProfile || info.message) {
        lines.push('Firmware: ' + String(info.firmwareProfile || 'n/a') + (info.message ? (' | Detail: ' + String(info.message)) : ''));
    }
    if (info.hdmiPassthrough && typeof info.hdmiPassthrough === 'object') {
        var hp = info.hdmiPassthrough;
        var srcTag = info.mainOutSource != null ? (String(info.mainOutSource) + (info.mainOutSourceName ? ('/' + info.mainOutSourceName) : '')) : (info.mainOutSourceName || 'unknown');
        lines.push('HDMI-IN: ' + String(hp.state || 'unknown') + (hp.reason ? (' (' + hp.reason + ')') : '') + ' | loopback=' + Boolean(hp.loopbackActive) + ' | edid=' + Boolean(hp.edidHooked) + ' | port=' + (hp.activePort != null ? hp.activePort : 'none') + ' | mainOutSrc=' + srcTag);
    }
    if (info.spatialBridge && typeof info.spatialBridge === 'object') {
        var sb = info.spatialBridge;
        lines.push('HW-Spatial: mode=' + String(sb.mode || 'off') + ' | state=' + String(sb.state || 'disabled') + ' | codec=' + String(sb.codec || 'none') + ' | atmos=' + Boolean(sb.atmosPresent) + ' | frames=' + Number(sb.framesSent || 0) + ' | underruns=' + Number(sb.underruns || 0) + ' | alsaOk=' + Boolean(sb.alsaDiscoveryOk) + ' | kmod=' + Boolean(sb.moduleLoaded) + (sb.failClosedReason ? (' | reason=' + sb.failClosedReason) : ''));
    }
    lines.push(
        '',
        '--- System Probe ---',
        String(info.systemProbe || '(empty)').replace(/\s+$/, ''),
        '',
        '--- Audio Probe ---',
        String(info.audioProbe || '(empty)').replace(/\s+$/, '')
    );
    if (info.qsymphonyProbe !== undefined && info.qsymphonyProbe !== null && String(info.qsymphonyProbe).replace(/\s+$/, '')) {
        lines.push('');
        lines.push('--- Q-Symphony Probe ---');
        lines.push(String(info.qsymphonyProbe).replace(/\s+$/, ''));
    }
    lines.push('');
    var out = lines.join('\n');
    if (Buffer.byteLength(out, 'utf8') > MAX_REPORT_BYTES) {
        var suffix = '\n[... truncated to 256 KB ...]\n';
        var maxPrefixBytes = MAX_REPORT_BYTES - Buffer.byteLength(suffix, 'utf8');
        var buf = typeof Buffer.from === 'function' ? Buffer.from(out, 'utf8') : new Buffer(out, 'utf8');
        out = buf.slice(0, maxPrefixBytes).toString('utf8') + suffix;
    }
    return out;
}

module.exports = {
    BUNDLE_DIR: BUNDLE_DIR,
    BUNDLE_PATH: BUNDLE_PATH,
    BUNDLE_TMP_PATH: BUNDLE_TMP_PATH,
    MAX_BUNDLE_BYTES: MAX_BUNDLE_BYTES,
    MAX_REPORT_BYTES: MAX_REPORT_BYTES,
    buildSystemProbeCommand: buildSystemProbeCommand,
    buildAudioProbeCommand: buildAudioProbeCommand,
    buildQsymphonyProbeCommand: buildQsymphonyProbeCommand,
    buildArchiveCommand: buildArchiveCommand,
    buildCleanupCommand: buildCleanupCommand,
    parseArchiveOutput: parseArchiveOutput,
    formatFullReport: formatFullReport
};
