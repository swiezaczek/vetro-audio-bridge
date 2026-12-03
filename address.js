'use strict';

function normalize(addr) {
    var a = String(addr || '').toLowerCase().replace(/%.*$/, '');
    var m = /^::ffff:(\d{1,3}(?:\.\d{1,3}){3})$/.exec(a);
    return m ? m[1] : a;
}

function ownAddresses(ifaces) {
    var list = [];
    var names = Object.keys(ifaces || {});
    for (var i = 0; i < names.length; i++) {
        var entries = ifaces[names[i]] || [];
        for (var j = 0; j < entries.length; j++) {
            var a = entries[j];
            if (a && a.address) list.push(normalize(a.address));
        }
    }
    return list;
}

function isLocal(remote, ifaces) {
    var a = normalize(remote);
    if (!a) return false;
    if (/^127\.\d{1,3}\.\d{1,3}\.\d{1,3}$/.test(a) || a === '::1') return true;
    return ownAddresses(ifaces).indexOf(a) >= 0;
}

function lanAddress(ifaces) {
    var names = Object.keys(ifaces || {});
    for (var i = 0; i < names.length; i++) {
        var entries = ifaces[names[i]] || [];
        for (var j = 0; j < entries.length; j++) {
            var a = entries[j];
            if (!a || a.internal || (a.family !== 'IPv4' && a.family !== 4)) continue;
            if (!/^\d{1,3}(?:\.\d{1,3}){3}$/.test(a.address) || /^(127|169\.254)\./.test(a.address)) continue;
            return a.address;
        }
    }
    return null;
}

function tizenMajor(text) {
    var m = /(\d+)\.\d+/.exec(String(text || ''));
    return m ? parseInt(m[1], 10) : 0;
}

function chooseMode(setting, tizen) {
    if (setting === 'loopback' || setting === 'lan') return setting;
    return tizen >= 9 ? 'lan' : 'loopback';
}

function isAllowedHost(rawHost, expectedPort, ifaces) {
    if (typeof rawHost !== 'string') return false;
    var s = rawHost.replace(/^\s+|\s+$/g, '');
    if (!s || /[\s@\/\\?#\u0000-\u001f\u007f]/.test(s)) return false;

    var hostPart = null;
    var portPart = null;
    var v6m = /^\[([^\]]+)\]:(\d{1,5})$/.exec(s);
    if (v6m) {
        hostPart = normalize(v6m[1]);
        portPart = parseInt(v6m[2], 10);
    } else {
        var v4m = /^([^:]+):(\d{1,5})$/.exec(s);
        if (!v4m) return false;
        hostPart = normalize(v4m[1]);
        portPart = parseInt(v4m[2], 10);
    }

    if (!hostPart || portPart !== expectedPort) return false;
    return hostPart === '127.0.0.1' ||
        hostPart === 'localhost' ||
        hostPart === '::1' ||
        ownAddresses(ifaces).indexOf(hostPart) >= 0;
}

module.exports = {
    normalize: normalize,
    ownAddresses: ownAddresses,
    isLocal: isLocal,
    lanAddress: lanAddress,
    tizenMajor: tizenMajor,
    chooseMode: chooseMode,
    isAllowedHost: isAllowedHost
};
