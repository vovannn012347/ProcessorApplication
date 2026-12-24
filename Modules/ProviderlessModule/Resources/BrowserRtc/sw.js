/*
 * Service worker of the WebRTC stub (ProviderlessModule). It sends every request of the app (the page shown in the
 * stub's frame) to a stub window, which sends it over its WebRTC data channel straight to the node.
 *
 * - Top-level page loads and requests of the top-level stub page itself go to the network: the node serves the stub.
 * - Requests from frames (the app) are answered over the data channel.
 * - /__pa/* (stub assets, offer) always go to the network.
 * - In "bypass" mode (the stub fell back to plain HTTP) everything goes to the network.
 */
'use strict';

const STUB_WAIT_MS = 15000;
let bypass = false;
// ids of stub windows that told us they are connected
const stubs = new Map(); // clientId -> lastSeen

self.addEventListener('install', () => self.skipWaiting());
self.addEventListener('activate', (event) => event.waitUntil(self.clients.claim()));

self.addEventListener('message', (event) => {
    const m = event.data || {};
    const id = event.source && event.source.id;
    if (m.t === 'stub-ready' && id) { stubs.set(id, Date.now()); bypass = false; }
    else if (m.t === 'stub-gone' && id) stubs.delete(id);
    else if (m.t === 'bypass') bypass = !!m.on;
    if (m.t === 'ping' && event.ports && event.ports[0]) event.ports[0].postMessage({ t: 'pong' });
});

self.addEventListener('fetch', (event) => {
    if (bypass) return;
    const req = event.request;
    const url = new URL(req.url);
    if (url.origin !== self.location.origin) return;          // other sites: untouched
    if (url.pathname.startsWith('/__pa/')) return;             // stub assets and offer
    if (req.mode === 'navigate' && req.destination === 'document') return; // top level: the stub
    event.respondWith(route(event));
});

async function route(event) {
    const req = event.request;
    if (req.mode !== 'navigate') {
        // Requests of the top-level page (the stub itself) go to the network; requests of frames are the app's
        const client = event.clientId ? await self.clients.get(event.clientId) : null;
        if (!client || client.frameType === 'top-level') return fetch(req);
    }
    return bridge(req);
}

async function findStub() {
    for (const id of Array.from(stubs.keys())) {
        const c = await self.clients.get(id);
        if (c) return c;
        stubs.delete(id);
    }
    return null;
}

/** Asks every top-level window whether it is a connected stub; the first that answers is used. */
async function probeStubs(timeoutMs) {
    const all = await self.clients.matchAll({ type: 'window', includeUncontrolled: true });
    const tops = all.filter((c) => c.frameType === 'top-level');
    if (!tops.length) return null;
    return new Promise((resolve) => {
        let done = false;
        const timer = setTimeout(() => { if (!done) { done = true; resolve(null); } }, timeoutMs);
        for (const c of tops) {
            const ch = new MessageChannel();
            ch.port1.onmessage = (e) => {
                if (done || !e.data || e.data.t !== 'me') return;
                done = true; clearTimeout(timer);
                stubs.set(c.id, Date.now());
                resolve(c);
            };
            c.postMessage({ t: 'who' }, [ch.port2]);
        }
    });
}

async function getStub() {
    const deadline = Date.now() + STUB_WAIT_MS;
    while (Date.now() < deadline) {
        const s = (await findStub()) || (await probeStubs(1500));
        if (s) return s;
        await new Promise((r) => setTimeout(r, 500));
    }
    return null;
}

function errorPage(status, text) {
    const html = '<!DOCTYPE html><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">' +
        '<body style="font-family:system-ui,sans-serif;padding:24px;color:#374151"><h3>Not connected</h3><p>' +
        text.replace(/[<&]/g, (c) => (c === '<' ? '&lt;' : '&amp;')) + '</p><p><a href="javascript:location.reload()">Try again</a></p></body>';
    return new Response(html, { status, headers: { 'Content-Type': 'text/html; charset=utf-8' } });
}

async function bridge(req) {
    const stub = await getStub();
    if (!stub) return errorPage(503, 'The direct connection to the clinic node is not available.');

    const url = new URL(req.url);
    const headers = [];
    req.headers.forEach((v, k) => headers.push([k, v]));
    if (req.referrer && req.referrer !== 'about:client' && !req.headers.has('referer')) headers.push(['referer', req.referrer]);

    let body = null;
    if (req.method !== 'GET' && req.method !== 'HEAD') {
        try { body = await req.arrayBuffer(); } catch (e) { body = null; }
    }

    const ch = new MessageChannel();
    const port = ch.port1;
    let owed = 0;          // bytes handed to the page but not yet reported to the node
    let headResolve, headReject;
    const headPromise = new Promise((res, rej) => { headResolve = res; headReject = rej; });
    let controller = null;
    let finished = false;

    const stream = new ReadableStream({
        start(c) { controller = c; },
        pull() { if (owed > 0) { port.postMessage({ t: 'consumed', n: owed }); owed = 0; } },
        cancel() { finished = true; port.postMessage({ t: 'cancel' }); }
    }, new ByteLengthQueuingStrategy({ highWaterMark: 256 * 1024 }));

    port.onmessage = (e) => {
        const m = e.data || {};
        if (m.t === 'head') headResolve(m);
        else if (m.t === 'data') {
            if (finished) return;
            const chunk = new Uint8Array(m.b);
            controller.enqueue(chunk);
            owed += chunk.byteLength;
            if (controller.desiredSize > 0) { port.postMessage({ t: 'consumed', n: owed }); owed = 0; }
        }
        else if (m.t === 'end') { if (!finished) { finished = true; try { controller.close(); } catch (x) { } } port.close(); }
        else if (m.t === 'error') {
            headReject(new Error(m.e || 'error'));
            if (!finished) { finished = true; try { controller.error(new Error(m.e || 'error')); } catch (x) { } }
            port.close();
        }
    };

    const transfer = [ch.port2];
    if (body) transfer.push(body);
    stub.postMessage({ t: 'req', m: req.method, u: url.pathname + url.search, h: headers, body: body }, transfer);

    let head;
    try { head = await headPromise; }
    catch (e) { return errorPage(502, 'The request did not reach the node: ' + e.message); }

    const status = head.s >= 200 && head.s <= 599 ? head.s : 502;
    const resHeaders = new Headers();
    let location = null;
    for (const [k, v] of head.h || []) {
        if (k.toLowerCase() === 'location') location = v;
        try { resHeaders.append(k, v); } catch (x) { /* header the browser refuses to set */ }
    }

    if (location && [301, 302, 303, 307, 308].includes(status)) {
        finished = true; port.postMessage({ t: 'cancel' });
        return Response.redirect(new URL(location, req.url).href, status);
    }
    const nullBody = [101, 103, 204, 205, 304].includes(status) || req.method === 'HEAD';
    if (nullBody) { finished = true; port.postMessage({ t: 'cancel' }); }
    return new Response(nullBody ? null : stream, { status, statusText: head.r || '', headers: resHeaders });
}
