# Deploy Phleet on a dedicated VPS

Use a **new Ubuntu 24.04 LTS VM**. For two or three agents, start with **4 vCPUs, 16 GB RAM and 80 GB disk**. Allow at least 8 GB RAM for one agent. Use a cloud firewall: allow inbound TCP 80 and 443 only. Never expose the orchestrator (3600), dashboard (3700) or Docker socket to the internet.

**Release prerequisite:** use a [release](https://github.com/anurmatov/phleet/releases) containing the [headless setup changes](https://github.com/anurmatov/phleet/pull/1013). Version 0.7.0 and earlier do not support them. The bootstrap selects the latest stable release by default and stops if the CLI lacks the pre-install check. Do not bypass that check.

## Hetzner Cloud or DigitalOcean

1. Generate a private setup key locally with `openssl rand -hex 32`. Save it in a password manager. This is the owner sign-in token, not a disposable invitation.
2. Copy [cloud-init.yaml](https://github.com/anurmatov/phleet/blob/main/deploy/cloud-init.yaml), including the first line. Replace the two values at the top. Use a bare DNS name for `PHLEET_DOMAIN` and paste the key after `PHLEET_SETUP_KEY=` without quotes. Keep user data private: the provider and host administrators can read it.
3. Paste the template into the server creation form's **Cloud config** (Hetzner) or **User data** (DigitalOcean) field. Create the VM and point the hostname's A record at it. Publish an AAAA record only if IPv6 reaches this VM too.
4. Allow time for image pulls, DNS and certificate issuance. Open your hostname over HTTPS, sign in with the key and select **Browser sign-in** in the wizard. No SSH session is needed. If setup fails, inspect cloud-init output through the provider console; correct the settings and rerun `/root/phleet-provision`.

Caddy terminates TLS and forwards the whole site, including WebSocket upgrades on `/ws` and `/v1`, to the loopback dashboard. Both Phleet ports stay on loopback. Before installing Docker, the template enables a required systemd dependency that drops forwarded IPv4 traffic to the instance metadata address on every boot. Host requests still work. Keep agents on bridge networks: this rule does not isolate host-network or privileged workloads. Do not flush the host firewall while containers are running.

[bootstrap-host.sh](https://github.com/anurmatov/phleet/blob/main/deploy/bootstrap-host.sh) uses the checksum-verifying installer, checks Docker and Compose v2, then runs `phleet init --dir /opt/phleet --no-open`. Set `PHLEET_VERSION` to a release tag before invoking it to pin the CLI. To override the initial binds, use `ORCHESTRATOR_BIND_ADDR` and `DASHBOARD_BIND_ADDR`. With an existing `/opt/phleet/.env`, reruns use `phleet up`, not a reset, token rotation or upgrade. See [setup](setup.md#servers-on-the-internet).

## Elestio preview — awaiting live VM validation

Use the repository's [elestio.yml](https://github.com/anurmatov/phleet/blob/main/elestio.yml) with a dedicated Docker Compose pipeline. The [Elestio template format](https://docs.elest.io/developer-tools/cicd-pipelines/create-your-own-template-elestioyml/) configures HTTPS on 443 to the host bridge at 172.17.0.1:3700. Phleet handles sign-in; proxy basic auth is off. The orchestrator stays on loopback.

**Before submitting to elestio-examples**, verify on a live Elestio VM:

- Confirm `random_password` generates a retrievable key of at least 32 characters accepted by the CLI, or enter your own generated key before install.
- Verify the lifecycle scripts run on the host with access to `/var/run/docker.sock`, persistent `/opt/phleet` and the installed CLI on PATH. Verify fresh install, restart and redeploy preserve sign-in and state.
- Verify the proxy reaches the bridge address, HTTPS and WebSockets work, and containers cannot reach instance metadata. The cloud-init firewall unit is not installed by the Elestio pipeline.

## Sign-in behind a proxy

Have the public proxy replace untrusted `X-Forwarded-For` values. Phleet's dashboard sets `X-Real-IP` from its immediate peer, not the original forwarded chain. Users behind one proxy can therefore share the same **30 sign-in requests per minute**. Apply per-client limits at the public edge if needed; do not trust client-supplied forwarding headers.
