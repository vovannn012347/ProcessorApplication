#!/usr/bin/env python3
"""
Clinic relay: blind tunnel + STUN server + registry companion, Python 3 standard library only.
Runs on a Raspberry Pi or any always-on machine with a fixed address; clinic nodes may sit behind NAT.

mode "tunnel" (default): each clinic has its own address on the relay. A browser's TLS connection to it is passed
  through untouched to the clinic's node, over a connection the node keeps open to the relay (keepalive pings, like
  the cloudflared/ngrok agents). TLS ends on the node with the node's own key, so the relay cannot read pages,
  cookies or passwords. The node serves its stub itself; the stub then sets up a direct WebRTC channel (with this
  relay as STUN server) and falls back to plain HTTPS through the same pass-through.
mode "signal": the relay serves the node's stub and only passes WebRTC offers/answers (no plain fallback here).

  python3 relay.py                      # first start writes relay.json and certs/ next to this file
  python3 relay.py --config /etc/clinic-relay/relay.json

Endpoints on the main port (default 8443), all node calls signed (PNODE-V1, the node's provisioning key):
  GET  /                                 start page: CA certificate download, connected clinics
  GET  /ca.crt                           the relay's CA certificate (install once per device)
  POST /v1/nodes/register                node registers its clinic id; enrolling a NEW id only from enroll_networks
  POST /v1/nodes/<clinic>/cert           node's CSR -> certificate for its clinic address (its key stays on the node)
  POST /v1/nodes/<clinic>/attach         node's idle connection for pass-through (tunnel mode)
  GET  /v1/nodes/<clinic>/poll?wait=25   node waits for browser offers (signal mode)
  POST /v1/nodes/<clinic>/answer         node's answer to one offer (signal mode)
Each clinic has its own browser origin, so service workers and sessions of clinics never mix:
  - with "domain" set (e.g. "pa.lan", needs wildcard DNS *.pa.lan -> this machine): https://<clinic>.pa.lan:<port>/
    on the main port, told apart by the TLS server name (tunnel) or Host header (signal);
  - without it (bare IP, no DNS): https://<relay ip>:<clinic port>/, one port per clinic from clinic_ports.
UDP <stun_port> (default 3478): STUN binding (RFC 5389), so browsers and nodes learn their addresses.
Nothing here can be changed remotely: configuration only on this machine, new clinics only from the local network.
"""
import argparse
import html
import ipaddress
import json
import os
import re
import socket
import struct
import sys
import threading
import time
import uuid
from datetime import datetime, timezone
from urllib.parse import parse_qs, urlparse

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import lancert  # noqa: E402
import passthrough  # noqa: E402
import pnode  # noqa: E402
from common import BaseHandler, Server, load_config, log, now_iso, tls_context  # noqa: E402

DEFAULTS = {
    "bind": "0.0.0.0",
    "port": 8443,
    "clinic_ports": [9100, 9199],
    "stun_port": 3478,
    "names": [],
    "tls": True,
    "cert_dir": "certs",
    "state_file": "relay-state.json",
    "join_key": "",
    "claim_ttl_days": 30,
    "list_clinics": True,
    "offer_timeout_seconds": 30,
    "domain": "",
    # "tunnel": clinic addresses are passed through to the node, which terminates TLS itself (the relay can't read
    #           anything); nodes behind NAT keep outbound connections open, like the cloudflared/ngrok agents.
    # "signal": the relay serves the node's stub and only passes WebRTC offers and answers.
    "mode": "tunnel",
    # A new clinic id (or taking over an expired one) only from these networks: the clinic's own site.
    # Renewals and attachments are accepted from anywhere, signed by the key that enrolled the clinic.
    "enroll_networks": ["127.0.0.0/8", "::1/128", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "fc00::/7", "fe80::/10"],
    "pool_wait_seconds": 10,
}

CLINIC_ID = re.compile(r"^[a-z0-9](?:[a-z0-9-]{1,30})[a-z0-9]$")


# ---------------------------------------------------------------- STUN

def stun_server(bind, port):
    """Answers STUN binding requests with the sender's address (XOR-MAPPED-ADDRESS)."""
    socks = []
    for family, addr in ((socket.AF_INET, bind if ":" not in bind else "0.0.0.0"), (socket.AF_INET6, "::")):
        try:
            s = socket.socket(family, socket.SOCK_DGRAM)
            if family == socket.AF_INET6:
                s.setsockopt(socket.IPPROTO_IPV6, socket.IPV6_V6ONLY, 1)
            s.bind((addr, port))
            socks.append(s)
        except OSError as e:
            if family == socket.AF_INET:
                log(f"STUN: can't listen on UDP {port}: {e}")
    for s in socks:
        threading.Thread(target=_stun_loop, args=(s,), daemon=True).start()
    if socks:
        log(f"STUN on UDP {port}")


def _stun_loop(sock):
    magic = 0x2112A442
    while True:
        try:
            data, addr = sock.recvfrom(2048)
        except OSError:
            continue
        if len(data) < 20:
            continue
        mtype, length, cookie = struct.unpack("!HHI", data[:8])
        if mtype != 0x0001 or cookie != magic:
            continue
        txid = data[8:20]
        ip, port = addr[0], addr[1]
        if ip.startswith("::ffff:"):
            ip = ip[7:]
        xport = port ^ (magic >> 16)
        if ":" in ip:
            raw = socket.inet_pton(socket.AF_INET6, ip)
            key = struct.pack("!I", magic) + txid
            xaddr = bytes(a ^ b for a, b in zip(raw, key))
            attr_val = struct.pack("!BBH", 0, 0x02, xport) + xaddr
        else:
            raw = socket.inet_aton(ip)
            xaddr = bytes(a ^ b for a, b in zip(raw, struct.pack("!I", magic)))
            attr_val = struct.pack("!BBH", 0, 0x01, xport) + xaddr
        attr = struct.pack("!HH", 0x0020, len(attr_val)) + attr_val
        resp = struct.pack("!HHI", 0x0101, len(attr), magic) + txid + attr
        try:
            sock.sendto(resp, addr)
        except OSError:
            pass


# ---------------------------------------------------------------- clinics

class Offer:
    def __init__(self, sdp, ip):
        self.id = uuid.uuid4().hex
        self.sdp = sdp
        self.ip = ip
        self.created = time.time()
        self.taken = False
        self.answer = None
        self.error = None
        self.done = threading.Event()


class Clinic:
    def __init__(self, clinic_id, port):
        self.id = clinic_id
        self.port = port
        self.assets = {}          # stub.html / stub.js / sw.js, uploaded by the node at registration
        self.lan_url = ""
        self.cond = threading.Condition()
        self.pending = []
        self.offers = {}
        self.last_poll = 0.0
        self.server = None
        self.pool = passthrough.Pool()

    @property
    def online(self):
        return time.time() - self.last_poll < 60 or self.pool.online


class Relay:
    def __init__(self, cfg, cfg_dir):
        self.cfg = cfg
        self.dir = cfg_dir
        self.nonces = pnode.NonceCache()
        self.lock = threading.Lock()
        self.state_path = os.path.join(cfg_dir, cfg["state_file"])
        self.state = {"clinics": {}}
        if os.path.exists(self.state_path):
            try:
                self.state = json.load(open(self.state_path))
            except ValueError:
                log("state file unreadable; starting with no clinics")
        self.clinics = {}
        self.domain = (cfg.get("domain") or "").strip().strip(".").lower()
        self.ssl_ctx = None
        self.stun_hosts = []

    def save_state(self):
        tmp = self.state_path + ".tmp"
        with open(tmp, "w") as f:
            json.dump(self.state, f, indent=2)
        os.replace(tmp, self.state_path)

    def allocate_port(self, clinic_id):
        lo, hi = self.cfg["clinic_ports"]
        rec = self.state["clinics"].get(clinic_id)
        if rec and lo <= rec.get("port", 0) <= hi:
            return rec["port"]
        used = {r.get("port") for r in self.state["clinics"].values()}
        for p in range(lo, hi + 1):
            if p not in used:
                return p
        raise RuntimeError("no free clinic port left in clinic_ports")

    def may_enroll(self, ip):
        try:
            addr = ipaddress.ip_address(ip.split("%")[0])
            if addr.version == 6 and addr.ipv4_mapped:
                addr = addr.ipv4_mapped
            return any(addr in ipaddress.ip_network(n, strict=False) for n in self.cfg["enroll_networks"])
        except ValueError:
            return False

    @property
    def tunnel(self):
        return self.cfg["mode"] == "tunnel"

    def claim(self, clinic_id, fp, client_ip):
        """First key to register a clinic id owns it; a claim not renewed for claim_ttl_days can be taken over.
        Enrolling (a new id or a takeover) is only allowed from enroll_networks: at the clinic's own site."""
        with self.lock:
            rec = self.state["clinics"].get(clinic_id)
            if (not rec or rec["owner"] != fp) and not self.may_enroll(client_ip):
                raise pnode.SignatureError(403, "a clinic can only be enrolled from the clinic's own network")
            if rec and rec["owner"] != fp:
                last = datetime.strptime(rec.get("last_seen", "1970-01-01T00:00:00Z"), "%Y-%m-%dT%H:%M:%SZ").replace(tzinfo=timezone.utc)
                age_days = (datetime.now(timezone.utc) - last).total_seconds() / 86400
                if age_days < self.cfg["claim_ttl_days"]:
                    raise pnode.SignatureError(409, f"clinic id '{clinic_id}' belongs to another node key")
                log(f"claim on {clinic_id} by {rec['owner']} expired ({age_days:.0f} days), taken over by {fp}")
            port = 0 if self.domain else self.allocate_port(clinic_id)
            self.state["clinics"][clinic_id] = {"owner": fp, "port": port, "last_seen": now_iso()}
            self.save_state()
            return port

    def owned(self, clinic_id, fp):
        rec = self.state["clinics"].get(clinic_id)
        if not rec or rec["owner"] != fp:
            raise pnode.SignatureError(403, "this key does not own that clinic id")
        clinic = self.clinics.get(clinic_id)
        if clinic is None:
            raise pnode.SignatureError(404, "clinic not registered since the relay started: register again")
        return clinic

    def get_clinic(self, clinic_id, port):
        with self.lock:
            c = self.clinics.get(clinic_id)
            if c is None or c.port != port:
                if c and c.server:
                    c.server.shutdown()
                c = Clinic(clinic_id, port)
                self.clinics[clinic_id] = c
                if port:
                    c.server = self.start_server(port, lambda *a, clinic=c: ClinicHandler(*a, relay=self, clinic=clinic),
                                                 router=(lambda s, a, clinic=c: self.pass_through(clinic, s, a)) if self.tunnel else None)
                    log(f"clinic {clinic_id} on port {port}")
                else:
                    log(f"clinic {clinic_id} at {self.clinic_url(c, '')}")
            return c

    def clinic_url(self, clinic, host):
        scheme = "https" if self.cfg["tls"] else "http"
        if self.domain:
            port = self.cfg["port"]
            default = (scheme == "https" and port == 443) or (scheme == "http" and port == 80)
            return f"{scheme}://{clinic.id}.{self.domain}{'' if default else ':' + str(port)}/"
        return f"{scheme}://{host}:{clinic.port}/"

    def host_clinic(self, host):
        """(is a clinic host, clinic or None) for a Host header in domain mode."""
        host = (host or "").lower().rstrip(".")
        if not self.domain or not host.endswith("." + self.domain):
            return False, None
        return True, self.clinics.get(host[:-len(self.domain) - 1])

    def pass_through(self, clinic, sock, addr):
        """Hands a browser's connection to the clinic's node untouched. Returns None: the connection is taken."""
        if not clinic.pool.hand_over(sock, addr[0], self.cfg["pool_wait_seconds"]):
            log(f"{clinic.id}: no connection from the node free; browser {addr[0]} dropped")
            passthrough._close(sock)
        return None

    def route_main(self, sock, addr):
        """Main port: a TLS connection whose server name is a clinic goes through to that node; the rest is served here."""
        if self.tunnel and self.domain and self.ssl_ctx:
            try:
                _, name = passthrough.peek_client_hello(sock)
            except OSError:
                passthrough._close(sock)
                return None
            is_clinic, clinic = self.host_clinic(name or "")
            if is_clinic and clinic is not None:
                return self.pass_through(clinic, sock, addr)
        sock.settimeout(90)
        if self.ssl_ctx:
            return self.ssl_ctx.wrap_socket(sock, server_side=True, do_handshake_on_connect=False)
        return sock

    def node_names(self, clinic, host):
        """Names on a node's certificate: its clinic address (port mode: the relay's own names; the port tells clinics apart)."""
        if self.domain:
            return [f"{clinic.id}.{self.domain}"]
        return sorted(set(list(self.cfg["names"]) + self.stun_hosts + ["localhost"] + ([host] if host else [])))

    def start_server(self, port, handler_factory, block=False, router=None):
        srv = Server((self.cfg["bind"], port), handler_factory)
        srv.ssl_ctx = self.ssl_ctx
        srv.router = router
        if block:
            srv.serve_forever()
        else:
            threading.Thread(target=srv.serve_forever, daemon=True).start()
        return srv


class ClinicMixin:
    """What a clinic's own origin serves: the node's stub and the offer endpoint. Nothing else."""

    def clinic_get(self, c, url):
        if url.path == "/__pa/ping":
            return self.send_body(204 if c.online else 503, b"", "text/plain")
        if url.path == "/__pa/stub.js":
            return self.send_body(200, c.assets.get("stub.js", ""), "application/javascript; charset=utf-8")
        if url.path == "/__pa/sw.js":
            return self.send_body(200, c.assets.get("sw.js", ""), "application/javascript; charset=utf-8",
                                  {"Service-Worker-Allowed": "/"})
        dest = self.headers.get("Sec-Fetch-Dest", "")
        wants_page = dest == "document" or (not dest and "text/html" in (self.headers.get("Accept") or ""))
        if wants_page and not url.path.startswith("/__pa/"):
            if not c.assets.get("stub.html"):
                return self.send_body(503, "The clinic node has not registered with this relay yet.", "text/plain; charset=utf-8")
            return self.send_body(200, c.assets["stub.html"], "text/html; charset=utf-8", {"Referrer-Policy": "same-origin"})
        self.send_body(404, {"error": "not found"})

    def clinic_post(self, c, url):
        if url.path != "/__pa/offer":
            return self.send_body(404, {"error": "not found"})
        try:
            body = json.loads(self.read_body() or b"{}")
        except (ValueError, pnode.SignatureError):
            return self.send_body(400, {"error": "No offer."})
        sdp = body.get("sdp")
        if not isinstance(sdp, str) or not sdp or len(sdp) > 64 * 1024:
            return self.send_body(400, {"error": "No offer."})
        if not c.online:
            return self.send_body(503, {"error": "The clinic node is not connected to the relay."})
        offer = Offer(sdp, self.client_ip())
        with c.cond:
            c.offers[offer.id] = offer
            c.pending.append(offer)
            c.cond.notify_all()
        ok = offer.done.wait(self.relay.cfg["offer_timeout_seconds"])
        c.offers.pop(offer.id, None)
        if not ok:
            with c.cond:
                if offer in c.pending:
                    c.pending.remove(offer)
            return self.send_body(504, {"error": "The clinic node did not answer in time."})
        if offer.error or not offer.answer:
            return self.send_body(502, {"error": offer.error or "The clinic node refused the connection."})
        self.send_body(200, {"sdp": offer.answer})


class MainHandler(ClinicMixin, BaseHandler):
    def __init__(self, *a, relay=None, **kw):
        self.relay = relay
        super().__init__(*a, **kw)

    def routed_to_clinic(self, url, post):
        """Domain mode: <clinic>.<domain> on the main port is that clinic's origin."""
        is_clinic, c = self.relay.host_clinic(self.host_only())
        # Not a registered clinic name (e.g. relay.<domain>): the relay's own start page and node API
        if not is_clinic or c is None:
            return False
        if post:
            self.clinic_post(c, url)
        else:
            self.clinic_get(c, url)
        return True

    def do_GET(self):
        url = urlparse(self.path)
        if self.routed_to_clinic(url, False):
            return
        try:
            if url.path == "/":
                return self.start_page()
            if url.path == "/ca.crt" and self.relay.cfg["tls"]:
                data = open(os.path.join(self.relay.dir, self.relay.cfg["cert_dir"], "ca.crt"), "rb").read()
                return self.send_body(200, data, "application/x-x509-ca-cert",
                                      {"Content-Disposition": 'attachment; filename="clinic-relay-ca.crt"'})
            m = re.match(r"^/v1/nodes/([^/]+)/poll$", url.path)
            if m:
                return self.poll(m.group(1), url)
            self.send_body(404, {"error": "not found"})
        except pnode.SignatureError as e:
            self.send_body(e.status, {"error": str(e)})

    def do_POST(self):
        url = urlparse(self.path)
        if self.routed_to_clinic(url, True):
            return
        try:
            body = self.read_body()
            if url.path == "/v1/nodes/register":
                return self.register(url.path, body)
            m = re.match(r"^/v1/nodes/([^/]+)/(answer|attach|cert)$", url.path)
            if m:
                return getattr(self, m.group(2))(m.group(1), url.path, body)
            self.send_body(404, {"error": "not found"})
        except pnode.SignatureError as e:
            self.send_body(e.status, {"error": str(e)})
        except (ValueError, KeyError) as e:
            self.send_body(400, {"error": f"bad request: {e}"})

    def signed(self, path, body):
        return pnode.verify_request(self.command, path, self.headers, body, self.relay.nonces,
                                    join_key=self.relay.cfg["join_key"] or None)

    def register(self, path, body):
        fp, _ = self.signed(path, body)
        data = json.loads(body)
        clinic_id = str(data.get("clinic", "")).strip().lower()
        if not CLINIC_ID.match(clinic_id):
            raise pnode.SignatureError(400, "clinic id must be 3-32 characters a-z, 0-9, '-'")
        port = self.relay.claim(clinic_id, fp, self.client_ip())
        clinic = self.relay.get_clinic(clinic_id, port)
        assets = data.get("assets") or {}
        clinic.assets = {k: str(assets.get(k, "")) for k in ("stub.html", "stub.js", "sw.js")}
        clinic.lan_url = str(data.get("lanUrl") or "")
        clinic.last_poll = time.time()
        host = self.host_only()
        stun = [f"stun:{h}:{self.relay.cfg['stun_port']}" for h in ([host] if host else []) + self.relay.stun_hosts]
        url = self.relay.clinic_url(clinic, host)
        log(f"register {clinic_id} by {fp} from {self.client_ip()} -> {url}")
        self.send_body(200, {"url": url, "port": port, "stun": sorted(set(stun)), "tunnel": self.relay.tunnel})

    def attach(self, clinic_id, path, body):
        """A node's idle connection for pass-through: kept open here until a browser connects to the clinic."""
        fp, _ = self.signed(path, body)
        clinic = self.relay.owned(clinic_id, fp)
        if not self.relay.tunnel:
            raise pnode.SignatureError(409, "this relay is in signal mode")
        self.wfile.write(b"HTTP/1.1 200 OK\r\nContent-Length: 0\r\nX-PA-Tunnel: 1\r\n\r\n")
        self.wfile.flush()
        self.close_connection = True
        with self.relay.lock:
            rec = self.relay.state["clinics"].get(clinic_id)
            if rec and rec.get("last_seen", "")[:13] != now_iso()[:13]:   # keeps the claim alive, at most hourly
                rec["last_seen"] = now_iso()
                self.relay.save_state()
        passthrough.serve_attached(clinic.pool, passthrough.PoolConn(self.connection, self.rfile), clinic_id)

    def cert(self, clinic_id, path, body):
        """Signs the node's own TLS key (CSR) for its clinic address. The key never leaves the node."""
        fp, _ = self.signed(path, body)
        clinic = self.relay.owned(clinic_id, fp)
        if not self.relay.cfg["tls"]:
            raise pnode.SignatureError(409, "this relay runs without TLS")
        csr = str(json.loads(body).get("csr", ""))
        names = self.relay.node_names(clinic, self.host_only())
        try:
            chain = lancert.sign_csr(os.path.join(self.relay.dir, self.relay.cfg["cert_dir"]), csr, names)
        except ValueError as e:
            raise pnode.SignatureError(400, str(e))
        log(f"certificate for {clinic_id} ({', '.join(names)}) issued to {fp}")
        self.send_body(200, {"chain": chain})

    def poll(self, clinic_id, url):
        fp, _ = self.signed(url.path, b"")
        clinic = self.relay.owned(clinic_id, fp)
        wait = min(max(int((parse_qs(url.query).get("wait") or ["25"])[0]), 0), 50)
        deadline = time.time() + wait
        with clinic.cond:
            clinic.last_poll = time.time()
            while not clinic.pending and time.time() < deadline:
                clinic.cond.wait(max(0.0, deadline - time.time()))
            out = []
            for o in clinic.pending:
                o.taken = True
                out.append({"id": o.id, "sdp": o.sdp, "ip": o.ip})
            clinic.pending = []
            clinic.last_poll = time.time()
        with self.relay.lock:
            rec = self.relay.state["clinics"].get(clinic_id)
            if rec and rec.get("last_seen", "")[:13] != now_iso()[:13]:   # at most hourly
                rec["last_seen"] = now_iso()
                self.relay.save_state()
        self.send_body(200, {"offers": out})

    def answer(self, clinic_id, path, body):
        fp, _ = self.signed(path, body)
        clinic = self.relay.owned(clinic_id, fp)
        data = json.loads(body)
        offer = clinic.offers.get(str(data.get("id", "")))
        if offer is None:
            return self.send_body(404, {"error": "no such offer (it may have timed out)"})
        offer.answer = data.get("sdp")
        offer.error = data.get("error")
        offer.done.set()
        self.send_body(200, {"ok": True})

    def start_page(self):
        r = self.relay
        rows = ""
        if r.cfg["list_clinics"]:
            host = self.host_only()
            for cid, c in sorted(r.clinics.items()):
                state = "online" if c.online else "offline"
                rows += (f'<tr><td><a href="{html.escape(r.clinic_url(c, host))}">{html.escape(cid)}</a></td>'
                         f'<td class="{state}">{state}</td></tr>')
            rows = rows or '<tr><td colspan="2">No clinic node has registered yet.</td></tr>'
            rows = f"<h3>Clinics</h3><table>{rows}</table>"
        ca = ""
        if r.cfg["tls"]:
            fp = lancert.ca_fingerprint(os.path.join(r.dir, r.cfg["cert_dir"], "ca.crt"))
            ca = (f'<h3>Trust this relay (once per device)</h3><p><a href="/ca.crt">Download the CA certificate</a> and '
                  f'install it as a trusted root certificate authority. Check that its SHA-256 fingerprint is:</p>'
                  f'<p class="fp">{fp}</p>')
        page = f"""<!DOCTYPE html><html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<title>Clinic LAN relay</title><style>body{{font-family:system-ui,sans-serif;max-width:720px;margin:24px auto;padding:0 16px;color:#1f2937}}
table{{border-collapse:collapse}}td{{padding:4px 12px 4px 0}}.online{{color:#16a34a}}.offline{{color:#9ca3af}}.fp{{font-family:monospace;font-size:12px;word-break:break-all}}</style>
</head><body><h2>Clinic LAN relay</h2><p>Connects browsers to clinic nodes. Connections are passed through encrypted end to end, or set up as direct WebRTC channels; this relay cannot read them.</p>
{ca}{rows}</body></html>"""
        self.send_body(200, page, "text/html; charset=utf-8")


class ClinicHandler(ClinicMixin, BaseHandler):
    """Port mode: one server per clinic port."""

    def __init__(self, *a, relay=None, clinic=None, **kw):
        self.relay = relay
        self.clinic = clinic
        super().__init__(*a, **kw)

    def do_GET(self):
        self.clinic_get(self.clinic, urlparse(self.path))

    do_HEAD = do_GET

    def do_POST(self):
        self.clinic_post(self.clinic, urlparse(self.path))


def main():
    ap = argparse.ArgumentParser(description="Clinic LAN relay: STUN + WebRTC signaling for clinic nodes.")
    ap.add_argument("--config", default=os.path.join(HERE, "relay.json"))
    args = ap.parse_args()
    cfg_path = os.path.abspath(args.config)
    cfg = load_config(cfg_path, DEFAULTS)
    relay = Relay(cfg, os.path.dirname(cfg_path))

    relay.stun_hosts = lancert.lan_addresses()
    names = list(cfg["names"]) + ([relay.domain, "*." + relay.domain] if relay.domain else [])
    if relay.domain:
        log(f"clinics at https://<clinic>.{relay.domain}:{cfg['port']}/ (needs DNS: *.{relay.domain} -> this machine)")
    if cfg["tls"]:
        relay.ssl_ctx, ca = tls_context(os.path.join(relay.dir, cfg["cert_dir"]), names, relay.stun_hosts, "relay")
        log(f"HTTPS with the relay's own CA ({ca}); CA fingerprint {lancert.ca_fingerprint(ca)}")
    else:
        log("plain HTTP (tls=false): browsers allow the WebRTC stub's service worker only on https or localhost")

    stun_server(cfg["bind"], cfg["stun_port"])
    # Clinics known from earlier runs keep their ports; they come back online when their node registers again
    for cid, rec in relay.state["clinics"].items():
        try:
            relay.get_clinic(cid, 0 if relay.domain else rec["port"])
        except OSError as e:
            log(f"clinic {cid}: port {rec['port']} unavailable: {e}")
    scheme = "https" if cfg["tls"] else "http"
    log(f"relay on {scheme}://{(relay.stun_hosts or ['localhost'])[0]}:{cfg['port']}/")
    try:
        relay.start_server(cfg["port"], lambda *a: MainHandler(*a, relay=relay), block=True, router=relay.route_main)
    except KeyboardInterrupt:
        pass


if __name__ == "__main__":
    main()
