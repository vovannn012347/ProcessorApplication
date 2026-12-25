# Clinic relay and LAN registry

Two small Python programs (standard library only, plus the `openssl` command) that let browsers reach
ProcessorApplication nodes through a machine the clinic controls, with or without internet. A Raspberry Pi is
enough. Nodes may sit behind NAT: they connect out to the relay, like the cloudflared/ngrok agents.

| Program       | Port(s)                         | What it does |
|---------------|---------------------------------|--------------|
| `relay.py`    | 8443 (HTTPS), 3478/udp (STUN); 9100–9199 only without a domain | Blind tunnel: each clinic has its own address (`<clinic>.<domain>`, or its own port); browsers' TLS connections are passed through to the clinic's node without being decrypted. Also the STUN server for the direct WebRTC channel, and the CA. |
| `registry.py` | 8444 (HTTPS)                    | Clinic id → node address, encrypted with the clinic secret. Its start page opens the QR links and decrypts them in the browser. |

## How a browser gets to a clinic

1. The QR code opens `https://<pi>:8444/#<alias>:<secret>`. The part after `#` never leaves the browser; the page
   fetches the encrypted entry, decrypts it with the secret and goes to the clinic's address.
2. The relay reads only the server name of the browser's TLS connection and hands the still-encrypted connection to
   the clinic node, over one of the connections the node keeps open (keepalive every 25 s).
3. TLS ends on the node, with the node's own key. The node serves the stub page itself, exactly as through
   Cloudflare/ngrok: the stub opens a direct WebRTC channel (the Pi is its STUN server) and switches to it.
4. If WebRTC can't connect, or the user switches to plain HTTPS with the button bottom right, pages keep going
   through the same pass-through, still encrypted end to end.

## What the relay can and cannot see

- It sees: which clinic a browser connects to, when, from which address, and how many bytes; WebRTC addresses.
- It cannot see: pages, requests, cookies, passwords or patient data. The node's private TLS key is made on the
  node; the relay only signs its certificate request.
- Limit: whoever controls the Pi controls the CA, so a tampered Pi could issue a false certificate and intercept.
  Keep it patched, physically secure and without remote administration. Nothing can be changed remotely: settings
  only on the machine itself, and a **new clinic can only be enrolled from the clinic's own network**
  (`enroll_networks`). After that the node can renew and connect from anywhere, signed with its key.

`"mode": "signal"` keeps the older behaviour: the relay serves the node's stub and passes only WebRTC offers and
answers; when WebRTC fails, the browser is sent to the node's own LAN address ("This node on the LAN").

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

This writes `relay.json`, `registry.json` and `certs/` (the local CA and each program's server certificate).
The server certificates cover every LAN address of the Pi plus anything in `"names"`; they are reissued on their
own when the addresses change or near expiry. Node certificates (397 days) are renewed by the nodes themselves.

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

Firewall: open TCP 8443, 8444 (and 9100–9199 without a domain) and UDP 3478. For access from outside the clinic,
forward those ports on the router to the Pi; nodes elsewhere then connect out to it.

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

- **Tunnel: LAN relay.** Relay URL `https://<pi>:8443`, Relay CA fingerprint (from the start page), Join Key if set.
  The first start must be on the clinic's own network (enrollment). The node keeps "Open connections" (default 8)
  to the relay; its TLS key is in `Module_Data/Portal/keys/lanrelay_tls.key` (never share it).
- **Registry: LAN registry.** Registry URL `https://<pi>:8444`, the same CA fingerprint.

The node gets its own clinic address, e.g. `https://192.168.1.5:9100/`. The QR code opens
`https://<pi>:8444/#<alias>:<secret>`, which decrypts the entry in the browser and goes to the clinic address.

## Clinic addresses: subdomains or ports

Every clinic needs its own browser origin, so service workers and sessions of clinics never mix.

- **With a domain** (recommended): set `"domain": "pa.lan"` in `relay.json` and add a wildcard DNS entry on the
  router, `*.pa.lan → <pi address>` (dnsmasq/OpenWrt/Pi-hole: `address=/pa.lan/192.168.1.5`; MikroTik: static DNS
  regex). Clinics are then `https://<clinic-id>.pa.lan:8443/` on the one main port, told apart by the TLS server
  name; each node's certificate covers only its own name. Any other name under the domain (e.g. `relay.pa.lan`) shows the start page.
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
| `mode` | `tunnel` | `tunnel`: blind pass-through to the node. `signal`: the relay serves stubs and passes WebRTC offers only. |
| `enroll_networks` | private ranges | Where a new clinic id may be enrolled from (the clinic's own network). |
| `pool_wait_seconds` | 10 | How long a browser connection waits for a free node connection. |
| `offer_timeout_seconds` | 30 | Signal mode: how long a browser waits for the node to answer. |

`registry.json`: `bind`, `port` (8444), `names`, `tls`, `cert_dir`, `data_file`, `join_key`, `claim_ttl_days`.

Node requests are signed with the node's provisioning key (PNODE-V1, P-256), the same scheme as the Cloudflare
provisioner; the relay and registry verify them in pure Python.

## Back up

`certs/` (`ca.*` and the CA key: if it's lost, every computer needs the new CA), `relay-state.json`, `registry-data.json`.
