# Live Mac Display (optional)

The dashboard owner can view one display shared by [Phleet Mac](https://github.com/anurmatov/phleet-mac). This is off by default. Use a private HTTPS dashboard with authentication configured. Only the signed-in browser owner can view frames, not members, enrolled apps, service tokens or open-mode users.

## Connect one Mac

1. Keep **Allow LAN access** off. Leave the Mac listener on loopback. Set up SSH key authentication to the Mac and independently verify its SSH host key before connecting.
2. On the Linux orchestrator host, run a supervised SSH local forward to the Mac. Give the SSH process and orchestrator exclusive access to a private directory outside the deployment tree. For example, with a trusted SSH alias and the default Mac port:

   ```sh
   install -d -m 700 /run/phleet-mac
   ssh -NT -o StrictHostKeyChecking=yes -o ExitOnForwardFailure=yes \
     -o StreamLocalBindUnlink=yes \
     -L /run/phleet-mac/display.sock:127.0.0.1:4190 mac-alias
   ```

3. Use **Copy Token** in Phleet Mac. Store just the raw token in `/run/phleet-mac/token` with mode 0600. Match the directory, socket and file permissions to the orchestrator UID. Do not put the token in Compose, the deployment `.env`, browser settings or shell history. Update the file after a Mac app restart or token rotation. Recreate the runtime directory and files after a host reboot.
4. Mount the directory only into the orchestrator. Example local Compose override:

   ```yaml
   services:
     fleet-orchestrator:
       volumes:
         - /run/phleet-mac:/run/phleet-mac:ro
       environment:
         MacDisplay__SocketPath: /run/phleet-mac/display.sock
         MacDisplay__TokenFile: /run/phleet-mac/token
   ```

Recreate the orchestrator and reload the dashboard. The header monitor button opens **Live Mac Display**. **Waiting for Mac sharing** means there is no current frame. Start sharing on the Mac itself. **Mac unavailable** means to check the tunnel, token, permissions or frame limits.

The browser only reads same-origin, non-cacheable responses. While open and visible the viewer polls at most twice per second. The proxy requests only `GET /desktop/frame`, rejects redirects and limits frames to 4 MiB and requests to three seconds. Closing the panel clears the image; it does not stop sharing on the Mac. Remove both settings and the mount, recreate the orchestrator and stop the tunnel to disable the viewer.
