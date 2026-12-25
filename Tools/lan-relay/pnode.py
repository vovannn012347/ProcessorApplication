"""
Node request signatures (scheme PNODE-V1, the same as the Cloudflare provisioning Worker), verified with nothing but
the Python standard library, so the relay and the registry run on a bare Raspberry Pi.

A node signs  "PNODE-V1\n<METHOD>\n<path>\n<unix seconds>\n<nonce>\n<hex sha256 of body>"  with its provisioning key
(ECDSA P-256, Module_Data/Portal/keys/provisioning_node.key) and sends
    X-Node-Key: base64 SPKI (DER)      X-Timestamp: unix seconds
    X-Nonce: random                    X-Signature: base64 IEEE P1363 (r || s)
The key's fingerprint (hex SHA-256 of the SPKI, first 16 chars) is who owns a clinic id: the first key to claim it.
"""
import base64
import hashlib
import threading
import time

# --- P-256 (secp256r1) ---
_P = 0xFFFFFFFF00000001000000000000000000000000FFFFFFFFFFFFFFFFFFFFFFFF
_A = _P - 3
_B = 0x5AC635D8AA3A93E7B3EBBD55769886BC651D06B0CC53B0F63BCE3C3E27D2604B
_N = 0xFFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551
_G = (0x6B17D1F2E12C4247F8BCE6E563A440F277037D812DEB33A0F4A13945D898C296,
      0x4FE342E2FE1A7F9B8EE7EB4A7C0F9E162BCE33576B315ECECBB6406837BF51F5)

# DER prefix of a P-256 SubjectPublicKeyInfo with an uncompressed point (91 bytes in all)
_SPKI_PREFIX = bytes.fromhex("3059301306072a8648ce3d020106082a8648ce3d030107034200")


def _jacobian_double(p):
    x, y, z = p
    if y == 0:
        return (0, 0, 0)
    ysq = y * y % _P
    s = 4 * x * ysq % _P
    m = (3 * x * x + _A * pow(z, 4, _P)) % _P
    nx = (m * m - 2 * s) % _P
    ny = (m * (s - nx) - 8 * ysq * ysq) % _P
    nz = 2 * y * z % _P
    return (nx, ny, nz)


def _jacobian_add(p, q):
    if p[2] == 0:
        return q
    if q[2] == 0:
        return p
    x1, y1, z1 = p
    x2, y2, z2 = q
    z1z1 = z1 * z1 % _P
    z2z2 = z2 * z2 % _P
    u1 = x1 * z2z2 % _P
    u2 = x2 * z1z1 % _P
    s1 = y1 * z2 * z2z2 % _P
    s2 = y2 * z1 * z1z1 % _P
    if u1 == u2:
        return _jacobian_double(p) if s1 == s2 else (0, 0, 0)
    h = (u2 - u1) % _P
    r = (s2 - s1) % _P
    h2 = h * h % _P
    h3 = h * h2 % _P
    u1h2 = u1 * h2 % _P
    nx = (r * r - h3 - 2 * u1h2) % _P
    ny = (r * (u1h2 - nx) - s1 * h3) % _P
    nz = h * z1 * z2 % _P
    return (nx, ny, nz)


def _mul(point, k):
    result = (0, 0, 0)
    addend = (point[0], point[1], 1)
    while k:
        if k & 1:
            result = _jacobian_add(result, addend)
        addend = _jacobian_double(addend)
        k >>= 1
    return result


def _to_affine(p):
    if p[2] == 0:
        return None
    zinv = pow(p[2], -1, _P)
    zinv2 = zinv * zinv % _P
    return (p[0] * zinv2 % _P, p[1] * zinv2 * zinv % _P)


def _on_curve(x, y):
    return (y * y - (x * x * x + _A * x + _B)) % _P == 0


def public_point(spki: bytes):
    """(x, y) of a P-256 SPKI, or None if it is anything else."""
    if len(spki) != 91 or not spki.startswith(_SPKI_PREFIX) or spki[26] != 0x04:
        return None
    x = int.from_bytes(spki[27:59], "big")
    y = int.from_bytes(spki[59:91], "big")
    if not (0 < x < _P and 0 < y < _P and _on_curve(x, y)):
        return None
    return (x, y)


def verify_p1363(spki: bytes, message: bytes, signature: bytes) -> bool:
    """ECDSA-SHA256 verification; the signature is r || s (64 bytes)."""
    q = public_point(spki)
    if q is None or len(signature) != 64:
        return False
    r = int.from_bytes(signature[:32], "big")
    s = int.from_bytes(signature[32:], "big")
    if not (0 < r < _N and 0 < s < _N):
        return False
    e = int.from_bytes(hashlib.sha256(message).digest(), "big")
    w = pow(s, -1, _N)
    point = _to_affine(_jacobian_add(_mul(_G, e * w % _N), _mul(q, r * w % _N)))
    return point is not None and point[0] % _N == r


def fingerprint(spki: bytes) -> str:
    return hashlib.sha256(spki).hexdigest()[:16]


class SignatureError(Exception):
    def __init__(self, status, message):
        super().__init__(message)
        self.status = status


class NonceCache:
    """Seen nonces for the allowed clock skew, so a captured request can't be replayed."""

    def __init__(self, skew_seconds=120):
        self.skew = skew_seconds
        self._seen = {}
        self._lock = threading.Lock()

    def check_and_add(self, nonce: str) -> bool:
        now = time.time()
        with self._lock:
            if len(self._seen) > 10000:
                self._seen = {n: t for n, t in self._seen.items() if now - t < 2 * self.skew}
            if nonce in self._seen:
                return False
            self._seen[nonce] = now
            return True


def verify_request(method: str, path: str, headers, body: bytes, nonces: NonceCache, skew_seconds=120, join_key=None):
    """Checks a signed node request; returns (fingerprint, spki). Raises SignatureError(status, message)."""
    def h(name):
        v = headers.get(name)
        return v.strip() if v else ""

    if join_key and h("X-Join-Key") != join_key:
        raise SignatureError(403, "wrong or missing join key")
    try:
        spki = base64.b64decode(h("X-Node-Key"), validate=True)
        sig = base64.b64decode(h("X-Signature"), validate=True)
    except Exception:
        raise SignatureError(401, "missing or malformed signature headers")
    ts, nonce = h("X-Timestamp"), h("X-Nonce")
    if not ts.isdigit() or not nonce or len(nonce) > 64:
        raise SignatureError(401, "missing timestamp or nonce")
    if abs(time.time() - int(ts)) > skew_seconds:
        raise SignatureError(401, "timestamp outside the allowed clock skew (check the node's clock)")
    canonical = "\n".join(["PNODE-V1", method.upper(), path, ts, nonce, hashlib.sha256(body or b"").hexdigest()])
    if not verify_p1363(spki, canonical.encode("utf-8"), sig):
        raise SignatureError(401, "bad signature")
    if not nonces.check_and_add(nonce):
        raise SignatureError(401, "replayed request")
    return fingerprint(spki), spki
