"""Small HTTP(S) server pieces shared by relay.py and registry.py (Python standard library only)."""
import json
import os
import socket
import ssl
import sys
import time
from datetime import datetime, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

import pnode

MAX_BODY = 256 * 1024


def log(msg):
    print(time.strftime("%Y-%m-%d %H:%M:%S"), msg, flush=True)


def now_iso():
    return datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


class Server(ThreadingHTTPServer):
    """TLS is set up per connection in the handler's thread, so one slow client can't hold up accept()."""
    daemon_threads = True
    ssl_ctx = None

    # Optional router(raw_socket, addr) -> socket to serve here, or None when it took the connection over
    # (the relay passes clinics' TLS connections through to their nodes without decrypting them)
    router = None

    def get_request(self):
        sock, addr = self.socket.accept()
        sock.settimeout(90)   # long polls wait up to 50 s, offers up to offer_timeout_seconds
        if self.ssl_ctx and not self.router:
            sock = self.ssl_ctx.wrap_socket(sock, server_side=True, do_handshake_on_connect=False)
        return sock, addr

    def process_request_thread(self, request, client_address):
        try:
            if self.router:
                request = self.router(request, client_address)
                if request is None:
                    return
            self.finish_request(request, client_address)
        except Exception:
            self.handle_error(request, client_address)
        finally:
            if request is not None:
                self.shutdown_request(request)

    def handle_error(self, request, client_address):
        err = sys.exc_info()[1]
        if isinstance(err, (ssl.SSLError, ConnectionError, socket.timeout, OSError)):
            return  # a device that doesn't trust the CA yet, or a dropped connection
        log(f"error serving {client_address[0]}: {err!r}")


class BaseHandler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    server_version = "ClinicRelay/1"

    def log_message(self, fmt, *args):
        pass

    def send_body(self, status, body, ctype="application/json", extra=None):
        if isinstance(body, (dict, list)):
            body = json.dumps(body).encode()
        elif isinstance(body, str):
            body = body.encode()
        self.send_response(status)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.send_header("X-Content-Type-Options", "nosniff")
        for k, v in (extra or {}).items():
            self.send_header(k, v)
        self.end_headers()
        if self.command != "HEAD":
            self.wfile.write(body)

    def read_body(self):
        n = int(self.headers.get("Content-Length") or 0)
        if n > MAX_BODY:
            raise pnode.SignatureError(413, "request too large")
        return self.rfile.read(n) if n else b""

    def client_ip(self):
        return self.client_address[0]

    def host_only(self):
        host = self.headers.get("Host") or ""
        if host.startswith("["):
            return host[:host.index("]") + 1]
        return host.rsplit(":", 1)[0] if host.count(":") == 1 else host



def load_config(path, defaults):
    cfg = dict(defaults)
    if os.path.exists(path):
        cfg.update(json.load(open(path)))
    else:
        with open(path, "w") as f:
            json.dump(defaults, f, indent=2)
        log(f"wrote default config {path}")
    return cfg


def tls_context(cert_dir, extra_names, lan, server="server"):
    """HTTPS context with a certificate from the shared local CA (see lancert.py)."""
    import lancert
    names = list(lan) + [socket.gethostname(), socket.gethostname() + ".local", "localhost", "127.0.0.1"] + list(extra_names)
    crt, key, ca = lancert.ensure_certs(cert_dir, names, server)
    ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    ctx.minimum_version = ssl.TLSVersion.TLSv1_2
    ctx.load_cert_chain(crt, key)
    return ctx, ca
