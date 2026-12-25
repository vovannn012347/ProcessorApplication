"""Blind TLS pass-through for clinic nodes behind NAT.

A clinic node keeps a few outbound connections to the relay open ("attached", like the cloudflared/ngrok agents).
When a browser opens a TLS connection to a clinic's address, the relay reads only the server name from the
unencrypted ClientHello, takes one of that node's idle connections and splices the two together byte for byte.
TLS is terminated on the node with the node's own key, so the relay never sees pages, cookies or passwords.

Attached connection, after the signed HTTP attach request and the relay's "200":
  relay -> node  "P\\n"           keepalive, every 25 s while idle; node answers "p\\n"
  relay -> node  "C <ip>\\n"      a browser connection follows (raw TLS bytes from here on, both ways)
"""

import socket
import threading
import time

from common import log


def peek_client_hello(sock, timeout=10.0):
    """(is_tls, server_name or None) from the first bytes of a connection, without consuming them."""
    sock.settimeout(timeout)
    deadline = time.time() + timeout
    data = b""
    while time.time() < deadline:
        data = sock.recv(16384, socket.MSG_PEEK)
        if not data:
            return False, None
        if data[0] != 0x16:            # not a TLS handshake record
            return False, None
        if len(data) >= 5:
            need = 5 + int.from_bytes(data[3:5], "big")
            if len(data) >= min(need, 16384):
                break
        time.sleep(0.02)
    return True, parse_sni(data)


def parse_sni(data):
    """Server name from a TLS ClientHello record (or None)."""
    try:
        p = 5
        if data[p] != 0x01:            # ClientHello
            return None
        p += 4 + 2 + 32                # handshake header, client version, random
        p += 1 + data[p]               # session id
        p += 2 + int.from_bytes(data[p:p + 2], "big")   # cipher suites
        p += 1 + data[p]               # compression methods
        end = p + 2 + int.from_bytes(data[p:p + 2], "big")
        p += 2
        while p + 4 <= end:
            ext_type = int.from_bytes(data[p:p + 2], "big")
            ext_len = int.from_bytes(data[p + 2:p + 4], "big")
            p += 4
            if ext_type == 0:          # server_name: list length, type 0 = host_name, length, name
                q = p + 2
                if data[q] == 0:
                    n = int.from_bytes(data[q + 1:q + 3], "big")
                    return data[q + 3:q + 3 + n].decode("ascii").lower().rstrip(".")
                return None
            p += ext_len
    except (IndexError, UnicodeDecodeError):
        pass
    return None


class PoolConn:
    """One idle connection a node holds open to the relay."""

    def __init__(self, sock, rfile):
        self.sock = sock
        self.rfile = rfile
        self.claimed = threading.Event()
        self.browser = None
        self.ip = ""


class Pool:
    """A clinic node's idle attached connections."""

    def __init__(self):
        self.cond = threading.Condition()
        self.idle = []
        self.last_attach = 0.0

    @property
    def online(self):
        return bool(self.idle) or time.time() - self.last_attach < 60

    def add(self, conn):
        with self.cond:
            self.idle.append(conn)
            self.last_attach = time.time()
            self.cond.notify_all()

    def remove(self, conn):
        with self.cond:
            if conn in self.idle:
                self.idle.remove(conn)
                return True
            return False

    def take(self, timeout):
        """Newest idle connection (the oldest are the likeliest to be dead), waiting up to timeout."""
        deadline = time.time() + timeout
        with self.cond:
            while not self.idle:
                left = deadline - time.time()
                if left <= 0:
                    return None
                self.cond.wait(left)
            return self.idle.pop()

    def hand_over(self, browser_sock, ip, timeout):
        """Gives a browser connection to one of the node's idle connections. False if none came in time."""
        conn = self.take(timeout)
        if conn is None:
            return False
        conn.browser = browser_sock
        conn.ip = ip
        conn.claimed.set()
        return True


def serve_attached(pool, conn, label):
    """Runs in the attach request's thread: keepalives while idle, then the spliced browser connection."""
    sock = conn.sock
    pool.add(conn)
    while not conn.claimed.wait(25):
        if not pool.remove(conn):
            # Taken between the timeout and now: the claim is on its way
            if not conn.claimed.wait(5):
                return
            break
        try:
            sock.settimeout(10)
            sock.sendall(b"P\n")
            if conn.rfile.readline(8).strip() != b"p":
                return
        except (OSError, ValueError):
            return
        pool.add(conn)
    try:
        sock.settimeout(None)
        sock.sendall(f"C {conn.ip}\n".encode())
        splice(conn.browser, sock, conn.rfile)
    except OSError as e:
        log(f"{label}: pass-through ended: {e}")


def splice(browser, node, node_rfile):
    """Copies bytes both ways until either side closes. Reads from the node go through its buffered reader."""
    browser.settimeout(600)
    node.settimeout(600)

    def up():
        try:
            while True:
                data = browser.recv(65536)
                if not data:
                    break
                node.sendall(data)
        except OSError:
            pass
        finally:
            _close(node)
            _close(browser)

    t = threading.Thread(target=up, daemon=True)
    t.start()
    try:
        while True:
            data = node_rfile.read1(65536)
            if not data:
                break
            browser.sendall(data)
    except (OSError, ValueError):
        pass
    finally:
        _close(browser)
        _close(node)
    t.join(5)


def _close(sock):
    try:
        sock.shutdown(socket.SHUT_RDWR)
    except OSError:
        pass
    try:
        sock.close()
    except OSError:
        pass
