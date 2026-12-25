"""
Local certificate authority for the LAN relay and registry. Browsers allow a service worker (which the WebRTC stub
needs) only on HTTPS, so the relay serves HTTPS with a certificate from its own CA. Install ca.crt once on each
clinic device (it is offered for download on the relay's start page); after that the relay is trusted.

Uses the `openssl` command line tool (present on Raspberry Pi OS / Linux; on Windows it comes with Git for Windows).
The CA key never leaves the certs folder; the server certificate is re-issued when the relay's addresses change.
"""
import ipaddress
import os
import socket
import subprocess
import tempfile


def lan_addresses():
    """IPv4 addresses of this machine that other LAN devices can use (best effort, no external traffic)."""
    found = set()
    try:
        # Picks the interface of the default route; no packet is sent for a UDP "connect"
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
            s.connect(("10.255.255.255", 1))
            found.add(s.getsockname()[0])
    except OSError:
        pass
    try:
        for info in socket.getaddrinfo(socket.gethostname(), None, socket.AF_INET):
            found.add(info[4][0])
    except OSError:
        pass
    return sorted(a for a in found if not a.startswith("127."))


def _run(args, cwd):
    try:
        subprocess.run(args, cwd=cwd, check=True, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
    except FileNotFoundError:
        raise SystemExit("openssl was not found. Install it (apt install openssl), or on Windows run from Git Bash.")
    except subprocess.CalledProcessError as e:
        raise SystemExit("openssl failed: " + e.stderr.decode(errors="replace"))


def _valid_for(crt, seconds):
    """True if the certificate is still valid that many seconds from now."""
    try:
        return subprocess.run(["openssl", "x509", "-checkend", str(seconds), "-noout", "-in", crt],
                              stdout=subprocess.PIPE, stderr=subprocess.PIPE).returncode == 0
    except FileNotFoundError:
        return True


def ensure_certs(cert_dir, names, server="server"):
    """Returns (server_cert, server_key, ca_cert) paths, creating the CA and (re)issuing the server cert as needed.
    Each program has its own server certificate ("server" = file name prefix) under the shared CA."""
    os.makedirs(cert_dir, exist_ok=True)
    ca_key = os.path.join(cert_dir, "ca.key")
    ca_crt = os.path.join(cert_dir, "ca.crt")
    srv_key = os.path.join(cert_dir, server + ".key")
    srv_crt = os.path.join(cert_dir, server + ".crt")
    sans_file = os.path.join(cert_dir, server + ".sans")

    if not (os.path.exists(ca_key) and os.path.exists(ca_crt)):
        _run(["openssl", "req", "-x509", "-newkey", "ec", "-pkeyopt", "ec_paramgen_curve:P-256", "-nodes",
              "-keyout", "ca.key", "-out", "ca.crt", "-days", "3650", "-sha256",
              "-subj", "/CN=Clinic LAN relay CA (" + socket.gethostname() + ")",
              "-addext", "basicConstraints=critical,CA:TRUE,pathlen:0",
              "-addext", "keyUsage=critical,keyCertSign,cRLSign"], cert_dir)
        try:
            os.chmod(ca_key, 0o600)
        except OSError:
            pass

    wanted = sorted(set(n for n in names if n))
    sans = []
    for n in wanted:
        try:
            ipaddress.ip_address(n)
            sans.append("IP:" + n)
        except ValueError:
            sans.append("DNS:" + n)
    san_line = ",".join(sans)

    chain = os.path.join(cert_dir, server + "-chain.pem")
    current = open(sans_file).read().strip() if os.path.exists(sans_file) else None
    if os.path.exists(chain) and os.path.exists(srv_key) and current == san_line and _valid_for(srv_crt, 30 * 86400):
        return chain, srv_key, ca_crt

    with tempfile.NamedTemporaryFile("w", suffix=".ext", delete=False, dir=cert_dir) as ext:
        ext.write("basicConstraints=CA:FALSE\nkeyUsage=critical,digitalSignature\nextendedKeyUsage=serverAuth\n")
        ext.write("subjectAltName=" + san_line + "\n")
        ext_path = ext.name
    try:
        _run(["openssl", "req", "-new", "-newkey", "ec", "-pkeyopt", "ec_paramgen_curve:P-256", "-nodes",
              "-keyout", server + ".key", "-out", server + ".csr", "-subj", "/CN=" + (wanted[0] if wanted else "relay")], cert_dir)
        # Browsers refuse server certificates valid for more than 398 days
        _run(["openssl", "x509", "-req", "-in", server + ".csr", "-CA", "ca.crt", "-CAkey", "ca.key", "-CAcreateserial",
              "-out", server + ".crt", "-days", "397", "-sha256", "-extfile", os.path.basename(ext_path)], cert_dir)
    finally:
        os.remove(ext_path)
        try:
            os.remove(os.path.join(cert_dir, server + ".csr"))
        except OSError:
            pass
    with open(sans_file, "w") as f:
        f.write(san_line)
    # The full chain, so a client that pins the CA (the node, by its fingerprint) sees the CA certificate
    with open(chain, "w") as f:
        f.write(open(srv_crt).read().rstrip() + "\n" + open(ca_crt).read())
    return chain, srv_key, ca_crt


def san_line(names):
    sans = []
    for n in sorted(set(n for n in names if n)):
        try:
            ipaddress.ip_address(n)
            sans.append("IP:" + n)
        except ValueError:
            sans.append("DNS:" + n)
    return ",".join(sans)


def sign_csr(cert_dir, csr_pem, names, days=397):
    """Issues a server certificate for a node's own key (its CSR) under the local CA, for exactly these names
    (whatever names the CSR asks for are ignored). Returns the PEM chain: certificate + CA. Raises ValueError."""
    if "BEGIN CERTIFICATE REQUEST" not in csr_pem or len(csr_pem) > 16384:
        raise ValueError("not a certificate request")
    work = tempfile.mkdtemp(dir=cert_dir)
    try:
        with open(os.path.join(work, "node.csr"), "w") as f:
            f.write(csr_pem)
        with open(os.path.join(work, "node.ext"), "w") as f:
            f.write("basicConstraints=CA:FALSE\nkeyUsage=critical,digitalSignature,keyEncipherment\n"
                    "extendedKeyUsage=serverAuth\nsubjectAltName=" + san_line(names) + "\n")
        r = subprocess.run(["openssl", "req", "-in", "node.csr", "-noout", "-verify"], cwd=work,
                           stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        if r.returncode != 0:
            raise ValueError("certificate request signature is not valid")
        r = subprocess.run(["openssl", "x509", "-req", "-in", "node.csr", "-CA", os.path.abspath(os.path.join(cert_dir, "ca.crt")),
                            "-CAkey", os.path.abspath(os.path.join(cert_dir, "ca.key")), "-CAcreateserial",
                            "-CAserial", os.path.abspath(os.path.join(cert_dir, "ca.srl")),
                            "-out", "node.crt", "-days", str(days), "-sha256", "-extfile", "node.ext",
                            "-subj", "/CN=" + sorted(names)[0]], cwd=work, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        if r.returncode != 0:
            raise ValueError("openssl could not sign: " + r.stderr.decode(errors="replace")[:300])
        return open(os.path.join(work, "node.crt")).read().rstrip() + "\n" + open(os.path.join(cert_dir, "ca.crt")).read()
    finally:
        for name in os.listdir(work):
            os.remove(os.path.join(work, name))
        os.rmdir(work)


def ca_fingerprint(ca_crt):
    """SHA-256 fingerprint of the CA certificate (to compare on a device before trusting it)."""
    import hashlib
    import ssl
    der = ssl.PEM_cert_to_DER_cert(open(ca_crt).read())
    h = hashlib.sha256(der).hexdigest().upper()
    return ":".join(h[i:i + 2] for i in range(0, len(h), 2))
