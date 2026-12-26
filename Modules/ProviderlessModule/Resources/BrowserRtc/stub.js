/*
 * WebRTC stub (ProviderlessModule). Opens a data channel straight to the clinic node and shows the app in a frame;
 * the service worker (/__pa/sw.js) hands every request of that frame to this page, which sends it over the channel.
 * The tunnel only delivered this page and passes the offer/answer; page content travels inside DTLS end to end.
 *
 * Wire format (same as RtcFrame.cs): [u8 type][u32 stream id BE][payload].
 */
(function () {
    'use strict';

    var T = { REQ: 1, REQ_DATA: 2, REQ_END: 3, RES: 4, RES_DATA: 5, RES_END: 6, ERR: 7, CANCEL: 8, WIN: 9, PING: 10, PONG: 11 };
    var WINDOW = 256 * 1024, CHUNK = 16 * 1024;
    var cfg = {};
    try { cfg = JSON.parse(document.getElementById('pa-config').textContent || '{}'); } catch (e) { }
    var STUN = (cfg.stun || []).map(function (u) { return { urls: u }; });
    var CONNECT_TIMEOUT = (cfg.timeout || 12) * 1000;

    var frame = document.getElementById('pa-frame');
    var waitBox = document.getElementById('pa-wait');
    var waitText = document.getElementById('pa-wait-text');
    var pip = document.getElementById('pa-pip');
    var panel = document.getElementById('pa-panel');
    var MODE_KEY = 'pa.pref';   // the user's preferred method on this device: "plain", or none = direct
    var LIMIT = cfg.plainLimit || null;
    var canPlain = !!(cfg.fallback || cfg.fallbackUrl);
    var plainReason = '', quota = null, quotaTimer = null;

    var pc = null, dc = null, connected = false, everConnected = false, plainMode = false;
    var nextId = 1;
    var streams = {};       // id -> stream
    var queue = [];         // requests waiting for a connection
    var lastPong = 0, pingTimer = null, reconnectDelay = 1000, reconnectTimer = null;
    var swReg = null;

    // ---------- UI ----------
    function status(kind, text) {
        pip.className = kind;
        pip.style.display = 'flex';
        pip.querySelector('span').textContent = text || '';
        pip.title = (kind === 'direct' ? 'Direct connection to the clinic node (WebRTC)' :
            kind === 'reconnecting' ? 'Reconnecting to the clinic node…' : 'Not direct: plain HTTP') + ' - click to change';
        if (panel.style.display === 'block') renderPanel();
    }

    // ---------- connection switch (bottom right) ----------
    function el(tag, cls, text) { var e = document.createElement(tag); if (cls) e.className = cls; if (text) e.textContent = text; return e; }
    function button(text, main, onclick) { var b = el('button', main ? 'main' : '', text); b.type = 'button'; b.onclick = onclick; return b; }
    function limitText() {
        return 'Plain HTTP goes through the tunnel and its free traffic is limited: after about ' + LIMIT.mb +
            ' MB per ' + (LIMIT.minutes >= 60 ? Math.round(LIMIT.minutes / 60) + ' h' : LIMIT.minutes + ' min') +
            ' this browser is slowed down to ' + LIMIT.kbps + ' KB/s.';
    }
    function preferred() { try { return localStorage.getItem(MODE_KEY) === 'plain' ? 'plain' : 'direct'; } catch (e) { return 'direct'; } }
    function renderPanel() {
        panel.textContent = '';
        var now = plainMode ? 'plain HTTP' : (pip.className === 'direct' ? 'direct (WebRTC)' : 'reconnecting');
        var info = el('p', ''); info.appendChild(el('b', '', 'Now: ')); info.appendChild(document.createTextNode(now + ' · '));
        info.appendChild(el('b', '', 'Preferred: ')); info.appendChild(document.createTextNode(preferred() === 'plain' ? 'plain HTTP' : 'direct'));
        panel.appendChild(info);
        var row = el('div', 'row');
        if (!plainMode) {
            panel.appendChild(el('p', '', pip.className === 'direct'
                ? 'Direct, encrypted connection from this browser to the clinic node. Pages do not pass through the tunnel.'
                : 'Reconnecting to the clinic node…'));
            if (route && pip.className === 'direct') {
                var r = el('p', ''); r.appendChild(el('b', '', 'Route: ')); r.appendChild(document.createTextNode(route));
                panel.appendChild(r);
            }
            if (canPlain) {
                panel.appendChild(el('p', 'warn', cfg.fallbackUrl
                    ? 'Plain HTTP opens the clinic node\'s own address on this network. You may need to sign in again.'
                    : (LIMIT ? limitText() + ' ' : '') + 'Use it only if pages don\'t load.'));
                row.appendChild(button('Use plain HTTP', false, function () { hidePanel(); choosePlain(); }));
            }
        } else {
            panel.appendChild(el('p', '', 'Plain HTTP' + (plainReason ? ' (' + plainReason + ')' : '') + '. Pages travel through the tunnel.'));
            if (LIMIT) {
                var q = quota && quota.limited ? (quota.throttled ? 'Free traffic used up: slowed down to ' + quota.throttledKBps + ' KB/s until it refills.'
                    : 'Free traffic left: ' + quota.leftMb + ' of ' + quota.freeMb + ' MB.') : '';
                panel.appendChild(el('p', 'warn', limitText() + (q ? ' ' + q : '')));
            }
            row.appendChild(button('Try direct connection', true, chooseDirect));
        }
        row.appendChild(button('Close', false, hidePanel));
        panel.appendChild(row);
    }
    function hidePanel() { panel.style.display = 'none'; }

    pip.addEventListener('click', function () {
        if (panel.style.display === 'block') return hidePanel();
        renderPanel(); panel.style.display = 'block';
        if (plainMode) refreshQuota(); else refreshRoute();
    });

    // Which path the channel took, from the browser's own statistics (no internals page needed)
    var route = '';
    var KIND = { host: 'same network', srflx: 'through NAT (STUN)', prflx: 'through NAT', relay: 'relayed (TURN)' };
    async function refreshRoute() {
        if (!pc || !pc.getStats) return;
        try {
            var stats = await pc.getStats(), pairId = null, byId = {};
            stats.forEach(function (s) {
                byId[s.id] = s;
                if (s.type === 'transport' && s.selectedCandidatePairId) pairId = s.selectedCandidatePairId;
            });
            if (!pairId) stats.forEach(function (s) { if (s.type === 'candidate-pair' && s.state === 'succeeded' && (s.nominated || s.selected)) pairId = s.id; });
            var pair = byId[pairId];
            if (!pair) return;
            var l = byId[pair.localCandidateId] || {}, rm = byId[pair.remoteCandidateId] || {};
            route = 'this browser ' + (l.candidateType || '?') + ' ↔ node ' + (rm.candidateType || '?') +
                ' (' + (KIND[l.candidateType] || '?') + ' / ' + (KIND[rm.candidateType] || '?') + ', ' + (l.protocol || '?') + ')' +
                (pair.currentRoundTripTime ? ', ' + Math.round(pair.currentRoundTripTime * 1000) + ' ms' : '');
            if (panel.style.display === 'block') renderPanel();
        } catch (e) { }
    }

    async function refreshQuota() {
        if (!LIMIT || !plainMode) return;
        try {
            var r = await fetch('/__pa/quota', { cache: 'no-store' });
            quota = await r.json();
            pip.classList.toggle('slowed', !!(quota.limited && quota.throttled));
            pip.querySelector('span').textContent = quota.limited && quota.throttled ? 'plain HTTP · slowed' : 'plain HTTP';
            if (panel.style.display === 'block') renderPanel();
        } catch (e) { }
    }

    function choosePlain() {
        try { localStorage.setItem(MODE_KEY, 'plain'); } catch (e) { }
        if (reconnectTimer) { clearTimeout(reconnectTimer); reconnectTimer = null; }
        closeConnection();
        // The session cookies move with the user: the frame now talks to the node with the browser's own cookies
        if (!cfg.fallbackUrl) {
            var secure = location.protocol === 'https:' ? '; Secure' : '';
            Object.keys(jar).forEach(function (key) {
                var c = jar[key];
                document.cookie = key.split('|')[0] + '=' + c.v + '; path=' + c.p + '; SameSite=Lax' + secure;
            });
        }
        plain('you chose it');
    }
    function chooseDirect() {
        try { localStorage.removeItem(MODE_KEY); } catch (e) { }
        document.cookie = 'pa_frame=; path=/; max-age=0';
        location.reload();
    }
    function showFrame() { waitBox.style.display = 'none'; frame.style.display = 'block'; }
    function showWait(text, withButtons) {
        waitText.textContent = text;
        waitBox.style.display = 'flex';
        frame.style.display = 'none';
        var old = waitBox.querySelector('.pa-buttons'); if (old) old.remove();
        if (withButtons) {
            var b = document.createElement('div'); b.className = 'pa-buttons';
            var retry = document.createElement('button'); retry.textContent = 'Try again'; retry.onclick = function () { location.reload(); };
            b.appendChild(retry); waitBox.appendChild(b);
        }
    }

    // Keep the address bar and title in step with the app inside the frame, so reload / bookmarks land on the same page
    frame.addEventListener('load', function () {
        try {
            var loc = frame.contentWindow.location;
            if (loc.origin === location.origin) history.replaceState(null, '', loc.pathname + loc.search + loc.hash);
            document.title = frame.contentDocument.title || document.title;
        } catch (e) { }
    });

    // ---------- cookie jar ----------
    // The service worker can't set real cookies, so the session cookies live here: in sessionStorage (gone when the
    // tab closes) and shared with other tabs of this site through a BroadcastChannel while any of them is open.
    var JAR_KEY = 'pa.jar';
    var jar = {};
    try { jar = JSON.parse(sessionStorage.getItem(JAR_KEY) || '{}'); } catch (e) { jar = {}; }
    var bc = ('BroadcastChannel' in window) ? new BroadcastChannel('pa-jar') : null;
    function saveJar(broadcast) {
        try { sessionStorage.setItem(JAR_KEY, JSON.stringify(jar)); } catch (e) { }
        if (broadcast && bc) bc.postMessage({ t: 'jar', jar: jar });
    }
    if (bc) {
        bc.onmessage = function (e) {
            var m = e.data || {};
            if (m.t === 'jar') { jar = m.jar || {}; saveJar(false); }
            else if (m.t === 'jar?' && Object.keys(jar).length) bc.postMessage({ t: 'jar', jar: jar });
        };
        if (!Object.keys(jar).length) bc.postMessage({ t: 'jar?' });
    }
    function setCookie(header) {
        var parts = header.split(';');
        var nv = parts.shift(); var eq = nv.indexOf('=');
        if (eq < 1) return;
        var name = nv.slice(0, eq).trim(), value = nv.slice(eq + 1).trim();
        var c = { v: value, p: '/', e: 0 };
        parts.forEach(function (a) {
            var i = a.indexOf('='); var k = (i < 0 ? a : a.slice(0, i)).trim().toLowerCase(); var v = i < 0 ? '' : a.slice(i + 1).trim();
            if (k === 'path' && v) c.p = v;
            else if (k === 'max-age') { var s = parseInt(v, 10); c.e = s <= 0 ? -1 : Date.now() + s * 1000; }
            else if (k === 'expires' && !c.e) { var t = Date.parse(v); if (!isNaN(t)) c.e = t <= Date.now() ? -1 : t; }
        });
        var key = name + '|' + c.p;
        if (c.e === -1 || value === '') delete jar[key]; else jar[key] = c;
        saveJar(true);
    }
    function cookieHeader(path) {
        var now = Date.now(), out = [], changed = false;
        Object.keys(jar).forEach(function (key) {
            var c = jar[key];
            if (c.e && c.e < now) { delete jar[key]; changed = true; return; }
            var p = c.p;
            if (path === p || path.indexOf(p.charAt(p.length - 1) === '/' ? p : p + '/') === 0) out.push(key.split('|')[0] + '=' + c.v);
        });
        if (changed) saveJar(true);
        return out.join('; ');
    }

    // ---------- frames ----------
    var enc = new TextEncoder(), dec = new TextDecoder();
    function frameOf(type, id, payload) {
        var len = payload ? payload.byteLength : 0;
        var buf = new Uint8Array(5 + len);
        buf[0] = type; new DataView(buf.buffer).setUint32(1, id);
        if (len) buf.set(payload instanceof Uint8Array ? payload : new Uint8Array(payload), 5);
        return buf.buffer;
    }
    function u32(n) { var b = new Uint8Array(4); new DataView(b.buffer).setUint32(0, n); return b; }

    var sendWaiters = [];
    function send(buf) { if (dc && dc.readyState === 'open') dc.send(buf); else throw new Error('channel closed'); }
    /** Waits while the channel's own send buffer is full (bufferedamountlow). */
    function roomInChannel() {
        if (!dc || dc.bufferedAmount < 1024 * 1024) return Promise.resolve();
        return new Promise(function (r) { sendWaiters.push(r); });
    }

    // ---------- requests from the service worker ----------
    navigator.serviceWorker && navigator.serviceWorker.addEventListener('message', function (e) {
        var m = e.data || {};
        if (m.t === 'who') { if (connected && e.ports[0]) e.ports[0].postMessage({ t: 'me' }); return; }
        if (m.t !== 'req' || !e.ports[0]) return;
        var r = { m: m.m, u: m.u, h: m.h || [], body: m.body || null, port: e.ports[0] };
        if (connected) startRequest(r); else { r.queuedAt = Date.now(); queue.push(r); }
    });
    if (navigator.serviceWorker && navigator.serviceWorker.startMessages) navigator.serviceWorker.startMessages();

    function startRequest(r) {
        var id = nextId; nextId = (nextId + 1) >>> 0 || 1;
        var s = { id: id, port: r.port, reqCredit: WINDOW, creditWaiters: [], done: false };
        streams[id] = s;
        r.port.onmessage = function (e) {
            var m = e.data || {};
            if (m.t === 'consumed' && m.n > 0) { try { send(frameOf(T.WIN, id, u32(m.n))); } catch (x) { } }
            else if (m.t === 'cancel') { s.done = true; delete streams[id]; try { send(frameOf(T.CANCEL, id)); } catch (x) { } }
        };

        var headers = r.h.filter(function (p) { var k = p[0].toLowerCase(); return k !== 'cookie' && k !== 'host'; });
        var path = r.u.split('?')[0];
        var ck = cookieHeader(path);
        if (ck) headers.push(['cookie', ck]);
        var hasBody = !!(r.body && r.body.byteLength);
        if (hasBody) headers.push(['content-length', String(r.body.byteLength)]);
        try {
            send(frameOf(T.REQ, id, enc.encode(JSON.stringify({ m: r.m, u: r.u, h: headers, b: hasBody }))));
        } catch (x) { fail(s, 'not connected'); return; }
        if (hasBody) sendBody(s, new Uint8Array(r.body));
    }

    function waitReqCredit(s, n) {
        if (s.reqCredit >= n) { s.reqCredit -= n; return Promise.resolve(); }
        return new Promise(function (res) { s.creditWaiters.push({ n: n, res: res }); });
    }
    function addReqCredit(s, n) {
        s.reqCredit += n;
        while (s.creditWaiters.length && s.reqCredit >= s.creditWaiters[0].n) {
            var w = s.creditWaiters.shift(); s.reqCredit -= w.n; w.res();
        }
    }
    async function sendBody(s, bytes) {
        try {
            for (var off = 0; off < bytes.byteLength; off += CHUNK) {
                var part = bytes.subarray(off, Math.min(off + CHUNK, bytes.byteLength));
                await waitReqCredit(s, part.byteLength);
                await roomInChannel();
                if (s.done) return;
                send(frameOf(T.REQ_DATA, s.id, part));
            }
            send(frameOf(T.REQ_END, s.id));
        } catch (x) { fail(s, 'upload interrupted'); }
    }

    function fail(s, msg) {
        if (s.done) return;
        s.done = true; delete streams[s.id];
        try { s.port.postMessage({ t: 'error', e: msg }); } catch (x) { }
    }

    function onFrame(buf) {
        var view = new DataView(buf);
        if (buf.byteLength < 5) return;
        var type = view.getUint8(0), id = view.getUint32(1);
        var payload = new Uint8Array(buf, 5);
        if (type === T.PONG) { lastPong = Date.now(); return; }
        var s = streams[id];
        if (!s) return;
        if (type === T.RES) {
            var head = JSON.parse(dec.decode(payload));
            var keep = [];
            (head.h || []).forEach(function (p) {
                if (p[0].toLowerCase() === 'set-cookie') setCookie(p[1]); else keep.push(p);
            });
            s.port.postMessage({ t: 'head', s: head.s, r: head.r, h: keep });
        } else if (type === T.RES_DATA) {
            var copy = payload.slice().buffer;
            s.port.postMessage({ t: 'data', b: copy }, [copy]);
        } else if (type === T.RES_END) {
            s.done = true; delete streams[id];
            s.port.postMessage({ t: 'end' });
        } else if (type === T.ERR) {
            var err = 'error'; try { err = JSON.parse(dec.decode(payload)).e || err; } catch (x) { }
            fail(s, err);
        } else if (type === T.WIN) {
            if (payload.byteLength >= 4) addReqCredit(s, new DataView(buf, 5, 4).getUint32(0));
        } else if (type === T.CANCEL) {
            fail(s, 'cancelled by the node');
        }
    }

    // ---------- connection ----------
    function waitIceGathering(p, ms) {
        if (p.iceGatheringState === 'complete') return Promise.resolve();
        return new Promise(function (res) {
            var t = setTimeout(res, ms);
            p.addEventListener('icegatheringstatechange', function () { if (p.iceGatheringState === 'complete') { clearTimeout(t); res(); } });
        });
    }

    function closeConnection() {
        connected = false;
        if (pingTimer) { clearInterval(pingTimer); pingTimer = null; }
        try { if (dc) dc.close(); } catch (e) { }
        try { if (pc) pc.close(); } catch (e) { }
        dc = null; pc = null;
        Object.keys(streams).forEach(function (id) { fail(streams[id], 'connection lost'); });
        sendWaiters.splice(0).forEach(function (r) { r(); });
    }

    async function connect() {
        closeConnection();
        var p = new RTCPeerConnection({ iceServers: STUN });
        var ch = p.createDataChannel('http', { ordered: true });
        ch.binaryType = 'arraybuffer';
        ch.bufferedAmountLowThreshold = 256 * 1024;
        ch.onbufferedamountlow = function () { sendWaiters.splice(0).forEach(function (r) { r(); }); };
        pc = p; dc = ch;

        var opened = new Promise(function (res, rej) {
            var t = setTimeout(function () { rej(new Error('timeout')); }, CONNECT_TIMEOUT);
            ch.onopen = function () { clearTimeout(t); res(); };
            p.addEventListener('connectionstatechange', function () {
                if (p.connectionState === 'failed') { clearTimeout(t); rej(new Error('failed')); }
            });
        });

        await p.setLocalDescription(await p.createOffer());
        await waitIceGathering(p, 2500);
        var res = await fetch('/__pa/offer', {
            method: 'POST', headers: { 'Content-Type': 'application/json' }, cache: 'no-store',
            body: JSON.stringify({ sdp: p.localDescription.sdp })
        });
        var data = await res.json().catch(function () { return {}; });
        if (!res.ok || !data.sdp) throw new Error(data.error || ('offer refused (' + res.status + ')'));
        await p.setRemoteDescription({ type: 'answer', sdp: data.sdp });
        await opened;

        ch.onmessage = function (e) { if (e.data instanceof ArrayBuffer) onFrame(e.data); };
        ch.onclose = function () { if (dc === ch) lost(); };
        p.addEventListener('connectionstatechange', function () {
            if (pc === p && (p.connectionState === 'failed' || p.connectionState === 'closed')) lost();
        });

        connected = true; everConnected = true; reconnectDelay = 1000; lastPong = Date.now();
        pingTimer = setInterval(function () {
            if (Date.now() - lastPong > 45000) { lost(); return; }
            try { send(frameOf(T.PING, 0, u32(Date.now() % 0xffffffff))); } catch (e) { }
        }, 15000);
        status('direct', 'direct');
        route = ''; setTimeout(refreshRoute, 500);
        if (swReg && swReg.active) swReg.active.postMessage({ t: 'stub-ready' });
        var waiting = queue.splice(0);
        waiting.forEach(startRequest);
    }

    var waitingVisible = false;
    function retryNow() {
        if (connected || plainMode) return;
        waitingVisible = false;
        if (reconnectTimer) { clearTimeout(reconnectTimer); reconnectTimer = null; }
        reconnectDelay = 1000;
        scheduleReconnect();
    }
    document.addEventListener('visibilitychange', function () { if (!document.hidden && (waitingVisible || reconnectTimer)) retryNow(); });
    window.addEventListener('online', retryNow);

    function lost() {
        if (!connected && reconnectTimer) return;
        closeConnection();
        status('reconnecting', 'reconnecting…');
        scheduleReconnect();
    }

    // Is the node there at all? Cheap, and no new peer connection while it is away
    async function nodeReachable() {
        try {
            var r = await fetch('/__pa/ping', { cache: 'no-store' });
            return r.status === 204;
        } catch (e) { return false; }
    }

    function scheduleReconnect() {
        if (reconnectTimer) return;
        reconnectTimer = setTimeout(async function () {
            reconnectTimer = null;
            // A hidden tab waits until it is looked at again (see the visibility handler)
            if (document.hidden) { waitingVisible = true; return; }
            if (!await nodeReachable()) {
                status('reconnecting', 'clinic node unreachable…');
                reconnectDelay = Math.min(reconnectDelay * 2, 60000);
                scheduleReconnect();
                return;
            }
            try { await connect(); }
            catch (e) {
                reconnectDelay = Math.min(reconnectDelay * 2, 30000);
                scheduleReconnect();
            }
        }, reconnectDelay);
        // Requests that waited too long fail visibly instead of hanging
        var now = Date.now();
        queue = queue.filter(function (r) {
            if (now - r.queuedAt > 20000) { try { r.port.postMessage({ t: 'error', e: 'not connected' }); } catch (x) { } return false; }
            return true;
        });
    }

    // ---------- fallback: plain HTTP through the tunnel ----------
    async function plain(reason) {
        plainMode = true; plainReason = reason;
        // A worker left from an earlier direct session would still route the frame's requests
        if (!swReg && navigator.serviceWorker) { try { swReg = await navigator.serviceWorker.getRegistration('/'); } catch (e) { } }
        // Page from a LAN relay: the relay never carries pages, it only gives directions to the node's own address
        if (cfg.fallbackUrl) {
            try { if (swReg) await swReg.unregister(); } catch (e) { }
            showWait('No direct connection (' + reason + '). Opening the clinic node\'s own address…', false);
            location.replace(cfg.fallbackUrl.replace(/\/$/, '') + location.pathname + location.search + location.hash);
            return;
        }
        if (!cfg.fallback) {
            showWait('A direct connection to the clinic node could not be made (' + reason + ').', true);
            return;
        }
        // The frame must get the app, not the stub again (browsers without fetch metadata are told by this cookie)
        document.cookie = 'pa_frame=1; path=/; SameSite=Lax' + (location.protocol === 'https:' ? '; Secure' : '');
        try {
            if (swReg) {
                if (swReg.active) swReg.active.postMessage({ t: 'bypass', on: true });
                await swReg.unregister();
            }
        } catch (e) { }
        status('plain', 'plain HTTP');
        frame.src = location.pathname + location.search + location.hash;
        showFrame();
        if (LIMIT && !quotaTimer) { refreshQuota(); quotaTimer = setInterval(refreshQuota, 30000); }
    }

    // ---------- start ----------
    async function start() {
        var chosen = null; try { chosen = localStorage.getItem(MODE_KEY); } catch (e) { }
        if (chosen === 'plain' && canPlain) return plain('you chose it');
        if (!window.isSecureContext || !('serviceWorker' in navigator) || !window.RTCPeerConnection) {
            return plain('this browser or address can\'t do it');
        }
        try {
            swReg = await navigator.serviceWorker.register('/__pa/sw.js?v=' + encodeURIComponent(cfg.v || ''), { scope: '/' });
            await navigator.serviceWorker.ready;
            swReg = await navigator.serviceWorker.getRegistration('/') || swReg;
            if (swReg.active) swReg.active.postMessage({ t: 'bypass', on: false });
        } catch (e) {
            return plain('service worker: ' + e.message);
        }
        try { await connect(); }
        catch (e) { closeConnection(); return plain(e.message); }

        document.cookie = 'pa_frame=; path=/; max-age=0';
        frame.src = location.pathname + location.search + location.hash;
        showFrame();
    }

    window.addEventListener('pagehide', function () {
        if (swReg && swReg.active) swReg.active.postMessage({ t: 'stub-gone' });
    });

    start();
})();
