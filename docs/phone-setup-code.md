# Phone setup code

Download [Phleet Console on the App Store](https://apps.apple.com/app/phleet-console/id6812988884)
([source](https://github.com/anurmatov/phleet-ios)) and scan the QR code from **Credentials → Devices → Connect a phone**.
One scan sets up everything — the Fleet, Runs and Chat tabs use the one device credential it produces ([sign-in](sign-in.md)).

Your phone talks straight to your own Phleet server — no Phleet account and no cloud server in between.
Reach it from outside your home network with Tailscale (stays 100% private on your tailnet) or a Cloudflare Tunnel (works on any phone with no VPN), with zero open router ports; try the built-in demo before connecting.

## Reaching your server over HTTPS

The app connects only to an `https://` address and refuses a plain `http://` one. The phone needs an
HTTPS address for the dashboard, which listens on port 3700 (or `FLEET_DASHBOARD_PORT`). Pick one:

**Private: Tailscale HTTPS (recommended).** The phone reaches the dashboard over your tailnet, with no
port forwarded to the internet.

1. Install [Tailscale](https://tailscale.com/download) on the Phleet host and on the phone, signed
   in to the same tailnet.
2. In the Tailscale admin console, turn on MagicDNS and HTTPS certificates (the DNS page).
3. On the host, run `tailscale serve --bg 3700`. It prints the address,
   `https://<host>.<tailnet>.ts.net`, with a certificate Tailscale issues and renews.
4. Enter that address as the phone's address in **Connect a phone**. The phone reaches it over Wi-Fi
   and cellular whenever Tailscale is on.
5. Close the plain HTTP port, over both IPv4 and IPv6. `tailscale serve` adds a route; it does not
   close port 3700, which Docker publishes on every network interface of the host. From another device,
   check that neither of these connects:

   ```bash
   curl -m 5 http://<host-ipv4>:3700/
   curl -m 5 -g "http://[<host-ipv6>]:3700/"
   ```

   If either does, set `FLEET_DASHBOARD_BIND_ADDRESS=127.0.0.1` in `.env` and run `phleet up`, which
   publishes the port on loopback only. Or block port 3700 for IPv4 and IPv6 at your router or cloud firewall, or on a Linux
   host in Docker's `DOCKER-USER` chain (host firewalls such as `ufw` do not filter ports Docker
   publishes). On a dual-stack host, add both rules:

   ```bash
   sudo iptables -I DOCKER-USER -p tcp -m conntrack --ctorigdstport 3700 --ctdir ORIGINAL -j DROP
   sudo ip6tables -I DOCKER-USER -p tcp -m conntrack --ctorigdstport 3700 --ctdir ORIGINAL -j DROP
   ```

   These drop only connections from other machines: `tailscale serve` reaches the dashboard through
   `127.0.0.1` and keeps working. Repeat both checks afterwards, and make the rules persistent with your
   distribution's iptables tooling.

**Public HTTPS.** Use this only if phones must connect without Tailscale.

- A reverse proxy with its own certificate, forwarding to `http://127.0.0.1:3700`. With Caddy, a
  `Caddyfile` of:

  ```text
  phleet.example.com {
      reverse_proxy 127.0.0.1:3700
  }
  ```

  The proxy must pass WebSocket upgrades: Caddy does by default; nginx needs the `Upgrade` and
  `Connection` headers.
- Cloudflare Tunnel to `http://localhost:3700`, preferably behind Cloudflare Access. Create an Access
  service token and paste its client ID and secret in **Connect a phone**. The code carries them as
  `accessClientId` and `accessClientSecret`.

A public address puts the sign-in page on the internet. Protected operations require a browser or
device credential (a new phone first exchanges its one-time enrollment code) ([sign-in](sign-in.md)).

## What the code is

One JSON object, as text:

```json
{"phleet":"setup","v":2,"origin":"https://fleet.example.test","accessClientId":"…","accessClientSecret":"…","enrollmentCode":"…"}
```

| Field | Meaning |
|---|---|
| `phleet` | Always `setup`. A reader refuses anything else by name |
| `v` | Format version, `2`. A reader refuses a version it does not know |
| `origin` | The HTTPS address the **phone** will use to reach the dashboard. Not always the address the page was opened at |
| `accessClientId`, `accessClientSecret` | An access-proxy service token, both or neither. Left out when the dashboard is reached without a proxy |
| `enrollmentCode` | A one-time code from the orchestrator. The phone exchanges it for its own device id and secret |

A part that is not given is **left out**, never sent as an empty string.

## What the dashboard does and does not do

- It asks the orchestrator for a fresh enrollment code (`POST /api/auth/enrollments`) each time you
  connect a phone, and builds the code in the page with your address and the service token you
  paste in.
- It sends the code nowhere and stores nothing. The service token you paste is gone when the
  section closes.
- It refuses an `http://` address rather than upgrading it, because the app refuses one too.
- It writes the code in plain ASCII: a character outside ASCII becomes a JSON `\u` escape, so a
  reader gets the exact value whichever character set its scanner assumes.
- It refuses a code too long for one QR code (2,331 bytes) as a problem with the form.

## Limits

- **The enrollment code is single-use and expires after 15 minutes.** Someone who photographs the
  screen in that window can enroll a phone of their own. It then appears in the Devices list, where
  you can revoke it.
- **The code carries no fleet-wide secret.** `ORCHESTRATOR_AUTH_TOKEN` is never in it, so a lost
  phone is revoked on its own from **Devices**, and nothing else needs rotating.
- **A code from an older dashboard** (`phleet: "control-setup"`, v1, which carried the operator
  token) is no longer produced. Make a new one from Devices.

Tests: `src/fleet-dashboard/src/phoneSetup.test.ts`.
