# LAN relay and LAN registry

Two small Python programs (standard library only, plus the `openssl` command) that let clinics on one
network reach each other's ProcessorApplication nodes **without internet**. A Raspberry Pi is enough.

| Program       | Port(s)                         | What it does |
|---------------|---------------------------------|--------------|
| `relay.py`    | 8443 (HTTPS), 3478/udp (STUN); 9100–9199 only without a domain | Serves each clinic's browser stub on its own origin (`<clinic>.<domain>`, or its own port) and passes the WebRTC offer/answer between the browser and the node. Also a STUN server. |
| `registry.py` | 8444 (HTTPS)                    | LAN version of the public registry: clinic id → node address, encrypted with the clinic secret. Its start page opens the QR links. |

## What the relay can and cannot see

The relay is a "blind" signaling helper. It sees:

- the stub page, script and service worker (pushed by the node, the same for everyone);
- the WebRTC offer and answer (SDP: addresses, ports and DTLS fingerprints).

It never sees pages, requests, cookies or patient data. Those go over the direct, DTLS-encrypted data channel
between the browser and the node. A compromised relay could serve a modified stub, so keep the Pi patched and
locked down; the registry only stores ciphertext.

If a browser can't make a direct connection, the stub sends it to the node's own LAN address over plain HTTP(S)
(the "This node on the LAN" setting on the node).

## Install (Raspberry Pi OS / Debian / Ubuntu)

```bash
sudo apt install python3 openssl
sudo mkdir -p /opt/lan-relay && sudo cp *.py /opt/lan-relay/
sudo useradd --system --home /opt/lan-relay lanrelay
sudo chown -R lanrelay: /opt/lan-relay
```

Give the Pi a fixed address (DHCP reservation on the router is easiest).

First run, by hand, to create the configs and the certificate authority:

```bash
cd /opt/lan-relay
sudo -u lanrelay python3 relay.py      # Ctrl+C after it prints "relay on https://..."
sudo -u lanrelay python3 registry.py   # same
```

This writes `relay.json`, `registry.json` and `certs/` (local CA + server certificate). Both programs share the CA.
The server certificate covers every LAN address of the Pi plus anything in `"names"`; it is reissued on its own
when the addresses change or it nears expiry.

### systemd

`/etc/systemd/system/lan-relay.service`:

```ini
[Unit]
Description=ProcessorApplication LAN relay
After=network-online.target
Wants=network-online.target

[Service]
User=lanrelay
WorkingDirectory=/opt/lan-relay
ExecStart=/usr/bin/python3 /opt/lan-relay/relay.py
Restart=always
RestartSec=3

[Install]
WantedBy=multi-user.target
```

`/etc/systemd/system/lan-registry.service`: the same with `registry.py` and the description changed.

```bash
sudo systemctl daemon-reload
sudo systemctl enable --now lan-relay lan-registry
journalctl -u lan-relay -f
```

Firewall: open TCP 8443, 8444, 9100–9199 and UDP 3478.

## Trust the CA on each computer

Browsers need to trust the relay's certificate, or the service worker won't register.

1. Open `https://<pi-address>:8443/` (accept the warning once), download `ca.crt` from the start page.
2. Compare the fingerprint on the start page with the one the relay printed at startup.
3. Install it:
   - Windows: double-click → Install Certificate → Local Machine → "Trusted Root Certification Authorities".
   - macOS: Keychain Access → System → import → set to "Always Trust".
   - Linux (Chrome): Settings → Privacy and security → Security → Manage certificates → Authorities → Import.
   - Firefox uses its own store: Settings → Certificates → View Certificates → Authorities → Import.

Can be pushed by group policy in a domain.

## Configure the node

Settings → Portal access:

- **Tunnel: LAN relay.** Relay URL `https://<pi>:8443`, Relay CA fingerprint (from the start page), Join Key if set,
  "This node on the LAN" (e.g. `http://192.168.1.20:5000`; leave empty to detect it automatically).
- **Registry: LAN registry.** Registry URL `https://<pi>:8444`, the same CA fingerprint.

The node gets its own clinic address, e.g. `https://192.168.1.5:9100/`. The QR code opens
`https://<pi>:8444/#<alias>:<secret>`, which decrypts the entry in the browser and goes to the clinic address.

## Clinic addresses: subdomains or ports

Every clinic needs its own browser origin, so service workers and sessions of clinics never mix.

- **With a domain** (recommended): set `"domain": "pa.lan"` in `relay.json` and add a wildcard DNS entry on the
  router, `*.pa.lan → <pi address>` (dnsmasq/OpenWrt/Pi-hole: `address=/pa.lan/192.168.1.5`; MikroTik: static DNS
  regex). Clinics are then `https://<clinic-id>.pa.lan:8443/` on the one main port, told apart by the Host header,
  and the certificate covers `*.pa.lan`. Any other name under the domain (e.g. `relay.pa.lan`) shows the start page.
- **Without DNS** (bare IP): each clinic gets a port from `clinic_ports`; the relay only remembers which clinic is
  on which port.

## Configuration

`relay.json`:

| Key | Default | Meaning |
|-----|---------|---------|
| `bind` | `0.0.0.0` | Listen address. |
| `port` | 8443 | Main HTTPS port (start page, CA download, node API). |
| `clinic_ports` | `[9100, 9199]` | Range of per-clinic ports. Each clinic is its own origin, so service workers and cookies never mix. |
| `stun_port` | 3478 | UDP STUN port; 0 turns it off. |
| `domain` | `""` | Clinics at `<clinic>.<domain>` on the main port (needs wildcard DNS). Empty: one port per clinic. |
| `names` | `[]` | Extra host names for the certificate (e.g. `relay.clinic.lan`). |
| `tls` | true | false = plain HTTP (testing only: browsers allow service workers over HTTP only on localhost). |
| `join_key` | `""` | If set, nodes must send it to register. |
| `claim_ttl_days` | 30 | A clinic id belongs to the first node key that registers it; another key can take it over after this many days of silence. |
| `list_clinics` | true | Show the clinic list on the start page. |
| `offer_timeout_seconds` | 30 | How long a browser waits for the node to answer. |

`registry.json`: `bind`, `port` (8444), `names`, `tls`, `cert_dir`, `data_file`, `join_key`, `claim_ttl_days`.

Node requests are signed with the node's provisioning key (PNODE-V1, P-256), the same scheme as the Cloudflare
provisioner; the relay and registry verify them in pure Python.

## Back up

`certs/` (`ca.*` and the CA key: if it's lost, every computer needs the new CA), `relay-state.json`, `registry-data.json`.
