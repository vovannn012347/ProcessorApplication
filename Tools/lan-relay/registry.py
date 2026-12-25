#!/usr/bin/env python3
"""
LAN registry for clinic nodes (Python 3 standard library only): clinic id -> the node's current address, encrypted
with the clinic's shared secret, exactly like the GitHub registry file. With it the QR-code / address lookup works
inside a LAN that has no internet. Can run next to relay.py (same machine, same certificate authority).

  python3 registry.py                    # writes registry.json and uses certs/ next to this file
  python3 registry.py --config /etc/clinic-relay/registry.json

  GET  /                        resolver page: /#<clinic>:<secret> decrypts the entry in the browser and opens it
  GET  /ca.crt                  the CA certificate (shared with the relay)
  GET  /v1/entries/<clinic>     {"url": <encrypted>, "updated": <ISO time>}
  PUT  /v1/entries/<clinic>     node writes its entry (signed, PNODE-V1); the first node key owns the clinic id
  DELETE /v1/entries/<clinic>   node removes its entry (signed)

The registry never sees the clinic's secret: the address is encrypted by the node and decrypted by the browser.
"""
import argparse
import json
import os
import re
import sys
import threading
from datetime import datetime, timezone
from urllib.parse import urlparse

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import lancert  # noqa: E402
import pnode  # noqa: E402
from common import BaseHandler, Server, load_config, log, now_iso, tls_context  # noqa: E402

DEFAULTS = {
    "bind": "0.0.0.0",
    "port": 8444,
    "names": [],
    "tls": True,
    "cert_dir": "certs",
    "data_file": "registry-data.json",
    "join_key": "",
    "claim_ttl_days": 30,
}

CLINIC_ID = re.compile(r"^[a-z0-9](?:[a-z0-9-]{1,30})[a-z0-9]$")

RESOLVER = r"""<!DOCTYPE html><html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<title>Clinic address</title><style>body{font-family:system-ui,sans-serif;max-width:640px;margin:32px auto;padding:0 16px;color:#1f2937}</style>
</head><body><h2>Clinic address</h2><p id="msg">Looking up the clinic…</p>
<script>
(async function () {
  const msg = document.getElementById('msg');
  const h = decodeURIComponent(location.hash.slice(1));
  const i = h.indexOf(':');
  if (i < 1) { msg.textContent = 'Open this page with the link from the clinic (it ends in #clinic:secret).'; return; }
  const clinic = h.slice(0, i).toLowerCase(), secret = h.slice(i + 1);
  try {
    const r = await fetch('/v1/entries/' + encodeURIComponent(clinic), { cache: 'no-store' });
    if (!r.ok) { msg.textContent = r.status === 404 ? 'This clinic has not registered here.' : 'Lookup failed (' + r.status + ').'; return; }
    const entry = await r.json();
    const raw = Uint8Array.from(atob(entry.url), c => c.charCodeAt(0));
    const key = await crypto.subtle.importKey('raw', await crypto.subtle.digest('SHA-256', new TextEncoder().encode(secret)), 'AES-GCM', false, ['decrypt']);
    const data = new Uint8Array(raw.length - 12);              // WebCrypto wants ciphertext || tag
    data.set(raw.slice(28)); data.set(raw.slice(12, 28), raw.length - 28);
    const plain = await crypto.subtle.decrypt({ name: 'AES-GCM', iv: raw.slice(0, 12) }, key, data);
    const url = new TextDecoder().decode(plain);
    if (!/^https?:\/\//i.test(url)) throw new Error('not an address');
    msg.textContent = 'Opening ' + url + ' …';
    location.replace(url);
  } catch (e) {
    msg.textContent = 'The address could not be decrypted (wrong or old link?).';
  }
})();
</script></body></html>"""


class Registry:
    def __init__(self, cfg, cfg_dir):
        self.cfg = cfg
        self.dir = cfg_dir
        self.path = os.path.join(cfg_dir, cfg["data_file"])
        self.lock = threading.Lock()
        self.nonces = pnode.NonceCache()
        self.data = {"entries": {}}
        if os.path.exists(self.path):
            try:
                self.data = json.load(open(self.path))
            except ValueError:
                log("data file unreadable; starting empty")

    def save(self):
        tmp = self.path + ".tmp"
        with open(tmp, "w") as f:
            json.dump(self.data, f, indent=2)
        os.replace(tmp, self.path)


class Handler(BaseHandler):
    def __init__(self, *a, registry=None, **kw):
        self.reg = registry
        super().__init__(*a, **kw)

    def entry_id(self, path):
        m = re.match(r"^/v1/entries/([^/]+)$", path)
        if not m:
            return None
        cid = m.group(1).lower()
        if not CLINIC_ID.match(cid):
            raise pnode.SignatureError(400, "bad clinic id")
        return cid

    def do_GET(self):
        url = urlparse(self.path)
        try:
            if url.path == "/":
                return self.send_body(200, RESOLVER, "text/html; charset=utf-8", {"Referrer-Policy": "no-referrer"})
            if url.path == "/ca.crt" and self.reg.cfg["tls"]:
                data = open(os.path.join(self.reg.dir, self.reg.cfg["cert_dir"], "ca.crt"), "rb").read()
                return self.send_body(200, data, "application/x-x509-ca-cert",
                                      {"Content-Disposition": 'attachment; filename="clinic-relay-ca.crt"'})
            cid = self.entry_id(url.path)
            if cid:
                e = self.reg.data["entries"].get(cid)
                if not e:
                    return self.send_body(404, {"error": "no entry"})
                return self.send_body(200, {"url": e["url"], "updated": e["updated"]},
                                      extra={"Access-Control-Allow-Origin": "*"})
            self.send_body(404, {"error": "not found"})
        except pnode.SignatureError as e:
            self.send_body(e.status, {"error": str(e)})

    def do_PUT(self):
        url = urlparse(self.path)
        try:
            cid = self.entry_id(url.path)
            if not cid:
                return self.send_body(404, {"error": "not found"})
            body = self.read_body()
            fp, _ = pnode.verify_request("PUT", url.path, self.headers, body, self.reg.nonces,
                                         join_key=self.reg.cfg["join_key"] or None)
            data = json.loads(body)
            enc = data.get("url")
            if not isinstance(enc, str) or not enc or len(enc) > 4096:
                return self.send_body(400, {"error": "url (encrypted) missing"})
            with self.reg.lock:
                old = self.reg.data["entries"].get(cid)
                if old and old["owner"] != fp:
                    last = datetime.strptime(old.get("seen", old["updated"])[:19] + "Z", "%Y-%m-%dT%H:%M:%SZ").replace(tzinfo=timezone.utc)
                    if (datetime.now(timezone.utc) - last).total_seconds() < self.reg.cfg["claim_ttl_days"] * 86400:
                        return self.send_body(409, {"error": f"clinic id '{cid}' belongs to another node key"})
                    log(f"entry {cid}: claim of {old['owner']} expired, taken over by {fp}")
                self.reg.data["entries"][cid] = {"url": enc, "updated": now_iso(), "seen": now_iso(), "owner": fp}
                self.reg.save()
            log(f"entry {cid} written by {fp} from {self.client_ip()}")
            self.send_body(200, {"ok": True})
        except pnode.SignatureError as e:
            self.send_body(e.status, {"error": str(e)})
        except ValueError as e:
            self.send_body(400, {"error": f"bad request: {e}"})

    def do_DELETE(self):
        url = urlparse(self.path)
        try:
            cid = self.entry_id(url.path)
            if not cid:
                return self.send_body(404, {"error": "not found"})
            fp, _ = pnode.verify_request("DELETE", url.path, self.headers, self.read_body(), self.reg.nonces,
                                         join_key=self.reg.cfg["join_key"] or None)
            with self.reg.lock:
                old = self.reg.data["entries"].get(cid)
                if old and old["owner"] != fp:
                    return self.send_body(403, {"error": "this key does not own that entry"})
                self.reg.data["entries"].pop(cid, None)
                self.reg.save()
            self.send_body(200, {"ok": True})
        except pnode.SignatureError as e:
            self.send_body(e.status, {"error": str(e)})


def main():
    ap = argparse.ArgumentParser(description="Clinic LAN registry: clinic id -> encrypted node address.")
    ap.add_argument("--config", default=os.path.join(HERE, "registry.json"))
    args = ap.parse_args()
    cfg_path = os.path.abspath(args.config)
    cfg = load_config(cfg_path, DEFAULTS)
    reg = Registry(cfg, os.path.dirname(cfg_path))
    srv = Server((cfg["bind"], cfg["port"]), lambda *a: Handler(*a, registry=reg))
    scheme = "http"
    if cfg["tls"]:
        srv.ssl_ctx, ca = tls_context(os.path.join(reg.dir, cfg["cert_dir"]), cfg["names"], lancert.lan_addresses(), "registry")
        scheme = "https"
        log(f"HTTPS with the local CA ({ca}); CA fingerprint {lancert.ca_fingerprint(ca)}")
    log(f"registry on {scheme}://{(lancert.lan_addresses() or ['localhost'])[0]}:{cfg['port']}/ ({len(reg.data['entries'])} entries)")
    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        pass


if __name__ == "__main__":
    main()
