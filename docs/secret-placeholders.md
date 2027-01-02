# Secret placeholders

`fleet-secrets` runs as a core service. A `.env` key that has a **secret binding**
is never written into an agent container. The agent gets a placeholder (`fleet_placeholder_`
followed by 43 random characters), and the `fleet-secrets` service swaps it for the real value only
on an HTTPS request to one of the binding's hosts, in the binding's header.

An SSH private key is bound the same way but used differently, because it is never sent to anyone:
the agent gets a signing socket instead of the key, and `fleet-secrets` signs only for a session with
one of the binding's hosts. See [SSH keys](#ssh-keys).

The prefix says what the value is and matches no vendor's key format, so a placeholder that ends up
in a commit, a log or a chat does not trip secret scanning, and a real key is never taken for one.

All agents join the internal secrets network and receive a GitHub placeholder. Other Env Refs
without a binding still deliver their values directly, except reserved credentials.

All examples below use synthetic names and values.

## How it works

```
agent container                            fleet-secrets                     api.example.test
EXAMPLE_API_KEY=fleet_placeholder_…  HTTPS  checks the grant, the source      receives
/etc/hosts: api.example.test ──────────▶  address, the host and the header, ──────▶  Authorization:
            → 10.213.96.2                 swaps the placeholder                       Bearer <real value>
```

1. **Binding.** The operator names a `.env` key, the exact hosts it may be sent to and the request
   header that carries it (default `Authorization`). Stored in `secret_bindings`.
2. **Grant.** An agent that has the key as an Env Ref holds a grant. Nothing else is needed.
3. **Provision.** The orchestrator mints a new placeholder for every bound Env Ref on every
   provision. The container gets the placeholder in its environment, an `/etc/hosts` entry pointing
   each bound host at `fleet-secrets`, the forwarder's CA certificate (with `NODE_EXTRA_CA_CERTS`,
   `REQUESTS_CA_BUNDLE` and `SSL_CERT_FILE` set so common runtimes find it), and a fixed address on
   the internal network `fleet-secrets-net`. Only the placeholder's SHA-256 is stored.
4. **Request.** A tool in the agent calls the bound host as usual. The request reaches
   `fleet-secrets`, which answers TLS with a certificate from its local CA, validates the
   placeholder and relays the request to the real host with the real value.
5. **State.** The orchestrator writes one file, `secret-proxy/state/state.json` under the fleet
   base directory: the bindings with their current `.env` values, and the grant hashes. It rewrites
   the file every 10 seconds, changed or not. The forwarder reads it on every request and refuses
   it once it is older than 120 seconds. It has no database access and does not read `.env`.

The forwarder honours a placeholder only when all of these hold:

| Check | Refusal |
|---|---|
| It is a grant in the current state | 403 `secret_grant_unknown` |
| The request comes from that agent: its fixed address, or its [token](#agents-that-share-an-address) | 403 `secret_grant_unknown` (same answer, on purpose) |
| The host is one of the binding's hosts | 403 `secret_destination_mismatch` |
| It sits in the binding's header, and nowhere else in the request head | 403 `secret_slot_mismatch` |
| `.env` has a usable value (for a GitHub App: a token could be minted) | 503 `secret_unavailable` |

Every refusal happens before any upstream call and carries the header `X-Fleet-Secrets-Error`, so an
agent can tell it from the bound host's own answer. A request with no placeholder is relayed
unchanged.

### Agents that share an address

An agent in its own container is known by its address. Agents that run as plain processes on one host
all call from `127.0.0.1`, so each has a token instead. This needs an agent runtime that hands out
tokens; the Docker runtime does not.

- The agent sends its token in `X-Fleet-Agent-Token`. Its grants carry the SHA-256 of that token
  (`authTokenSha256`) in place of `sourceIp`. A grant that names both needs both.
- A missing or wrong token gets the same 403 `secret_grant_unknown` as an unknown placeholder.
- The header is never relayed or logged, and no secret can be bound to it.
- The runtime makes a new token for every start. A token ends when its run does and is stored nowhere.

An older `fleet-secrets` refuses a state that holds such a grant, so update `fleet-secrets` first.

`SecretProxy__Port` on `fleet-secrets` (default `443`) may then be an unprivileged port, with
`SecretProxy__ListenAddress` set to `127.0.0.1`. Requests may name that port or 443. The bound host is
always called on 443.

## Enable it

The CLI creates the private state directories and starts `fleet-secrets` with the core services.
The forwarder creates its CA on first start. For GitHub, [connect an app and link a project](projects.md#connect-github).
For other secrets, create bindings, attach their keys to agents as Env Refs and reprovision them.

The network uses `10.213.96.0/22` with the forwarder at `10.213.96.2`. If that overlaps a network on
the host, set `FLEET_SECRETS_SUBNET` and `FLEET_SECRETS_ADDRESS` before the first start. An agent's
address is the subnet base plus 16 plus its database id, so a /22 serves agent ids up to 1006.

## Bind a secret

In the dashboard: **Credentials → Secret bindings → Bind a key**. Over REST, with the operator
token:

```sh
curl -X PUT http://localhost:3600/api/secret-bindings/EXAMPLE_API_KEY \
  -H "Authorization: Bearer $ORCHESTRATOR_AUTH_TOKEN" -H "Content-Type: application/json" \
  -d '{"hosts": ["api.example.test"]}'
```

| Field | Default | Meaning |
|---|---|---|
| `hosts` | required | Up to 8 exact lowercase DNS names. No scheme, port, path, wildcard or IP address. |
| `headerName` | `Authorization` | The one request header the value may be injected into. |
| `exposeAs` | the key itself | Up to 4 environment variable names that carry the placeholder in the container. |
| `kind` | `static` | `static` or `ssh_key`. |
| `agentAttachable` | `false` | Whether the `manage_agent_env_refs` MCP tool may attach the key. |

`GET /api/secret-bindings` lists the bindings, which agents reference each key, and
`pendingReprovision`: agents whose container predates the binding and so still holds the value
itself. It never returns a value or a placeholder.

In `Authorization` the placeholder may be a Bearer or `token` credential or a Basic password; the
scheme and user name are kept. In any other header the placeholder is replaced where it stands.

A binding is the trust decision, so only the operator can write one: REST behind
`ORCHESTRATOR_AUTH_TOKEN`, or the dashboard. No MCP tool creates, changes or deletes a binding (an
agent can only *propose* a new one, which the owner approves in the browser: see
[Secret intake](#secret-intake)), and `manage_agent_env_refs` refuses to attach a bound key unless its
binding says `agentAttachable`. Removing an Env Ref is always allowed, by anyone who could remove it
before.

GitHub credentials are reserved for Integrations. Other exclusions include a `TELEGRAM_*_BOT_TOKEN` (the agent process uses it in a URL path), a hosted-model
key (already kept out of the agent by its own forwarder), and any name the agent process reads as
its own configuration (`Section__Key`).

## GitHub project routing

[Project membership](projects.md#agent-credentials-and-disconnecting) controls GitHub access.
Every provisioned agent receives one placeholder as both `GH_TOKEN` and `GITHUB_TOKEN`.
The agent never receives the App key or installation token. During upgrades, update
`fleet-secrets` before reprovisioning. Older proxies reject the new private routing data.

The orchestrator reads enabled agent grants, project memberships and active repository links in
one database query. This keeps concurrent changes from combining an old membership with a new link.
The orchestrator publishes the resulting access list and relevant App keys on changes. It also refreshes the file every 10 seconds. On each request
the proxy checks the source address, placeholder and current repository membership locally. It reuses
the parsed state while the bytes match. No request to the orchestrator is needed. Missing, invalid or
stale state stops access (120 seconds by default).

- HTTPS Git, REST and release uploads identify the repository in the path. For GraphQL, the `gh`
  wrapper supplies the full repository from `-R owner/repo`, `GH_REPO` or the origin remote.
- Missing, conflicting and unauthorized targets return 403 `github_repository_denied`. Account-wide
  commands without a repository are unavailable in this mode. There is no fallback installation.
- On a cache miss or renewal, the proxy checks the installation’s current permissions with GitHub.
  It requests only [supported repository permissions](projects.md#connect-github) within those grants.
  It never requests organization permissions or retries with unrestricted permissions.
- The proxy requests a [single-repository installation token](https://docs.github.com/en/apps/creating-github-apps/authenticating-with-a-github-app/generating-an-installation-access-token-for-a-github-app)
  and verifies the returned repository ID, full name and permissions before forwarding or caching.
  Missing, empty or broader permissions cause a refusal. Cached tokens stay inside the proxy. Changing
  the app, key, installation or repository identity prevents reuse of the previous token.
  GitHub enforces the token scope, including for GraphQL, whose request body the proxy does not parse.

## SSH keys

Bind an SSH private key and no agent holds it. The agent runs `ssh`, `scp`, `rsync` or git over SSH
as usual; the signature each login needs is made in `fleet-secrets`.

```sh
ssh-keyscan build.example.test          # check the result against the host itself before using it
curl -X PUT http://localhost:3600/api/secret-bindings/SSH_KEY_EXAMPLE \
  -H "Authorization: Bearer $ORCHESTRATOR_AUTH_TOKEN" -H "Content-Type: application/json" \
  -d '{"kind": "ssh_key",
       "hosts": ["deploy@build.example.test"],
       "knownHosts": ["build.example.test ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAI…"]}'
```

Then attach `SSH_KEY_EXAMPLE` as an Env Ref to each agent that should use it, and reprovision.

| Field | Rule |
|---|---|
| `.env` value | The private key, unencrypted, as text or as base64 of the text (`base64 -w0 key`). A key with a passphrase is not loaded. |
| `hosts` | Up to eight `user@host` destinations, lowercase. `host` is a DNS name or an IPv4 address, with no port. |
| `knownHosts` | The host key of every destination, one `host keytype key` line each, or `[host]:port keytype key` for a server on another port. Up to 32 lines. No hashed names, markers, patterns or comments. |

How it works:

- The container gets one read-only directory, `/run/fleet-secrets/ssh`, holding a socket and a
  `known_hosts` file, and `SSH_AUTH_SOCK` pointing at the socket. It gets no variable for the key.
  `entrypoint.sh` makes that `known_hosts` the system-wide one, so a bound host is verified from the
  first connection.
- Behind the socket, `fleet-secrets` runs a stock `ssh-agent` per granted agent, with the key loaded
  under destination constraints (`ssh-add -h user@host`) against the binding's host keys. OpenSSH
  itself then refuses to sign unless the session's server proved one of those host keys and the
  login is for that user.
- `fleet-secrets` checks the state file on every connection to the socket and relays only three
  requests: list keys, sign, and bind a session to a host key. Adding, removing or locking keys from
  inside the container is refused.
- The SSH connection itself goes from the agent straight to the server. Nothing is steered, so the
  agent needs the same network path to the host that it had before.

What it needs:

- **A Linux Docker host.** The socket is a file in `secret-proxy/ssh/<agent>/` shared between the
  forwarder and the agent container. Docker Desktop file shares on macOS and Windows do not
  carry a socket between containers; this was not tested there.
- **OpenSSH 8.9 or newer in the agent** (the image has 9.6). Older clients, and libraries that speak
  the agent protocol without session binding, are refused.
- **An agent name of at most 48 plain characters**, because it names the socket directory.

## MCP endpoint headers

An HTTP MCP endpoint of a Claude or Codex agent can be sent headers whose values come from the
agent's own Env Refs. A mapping names a header and an Env Ref, never a value, so no credential is
typed into the configuration. A synthetic example with two headers:

```json
{
  "mcpName": "example",
  "url": "https://mcp.example.test/mcp",
  "transportType": "http",
  "headerEnvRefs": [
    { "headerName": "X-Example-Key", "envRefName": "EXAMPLE_KEY" },
    { "headerName": "X-Example-Secret", "envRefName": "EXAMPLE_SECRET" }
  ]
}
```

Set it in the dashboard (Config → Tools & MCP → the endpoint's headers), on `PUT
/api/agents/{name}/config` or `POST /api/agents` (`mcpEndpoints[].headerEnvRefs`), or with
`manage_agent_mcp_endpoints` (`header_env_refs`). Omitted keeps an endpoint's mappings, `[]` clears
them. `get_agent_config` and `GET /api/agents/{name}/config` show names only. A save changes the
configuration only; the headers are written at the next reprovision.

- **Who may map what.** Only an Env Ref the agent already holds. A mapping adds no Env Ref and no
  binding; MCP may map only existing references, REST create only the Env Refs that request
  supplies. A Telegram bot token or a hosted-model key is never a header.
- **Where.** Transport `http` only, on Claude, Codex and Gemini (the providers whose pinned CLI
  sends MCP headers), at an absolute `http://` or `https://` URL with no user name or password in
  it, bound references or not. Other transports and the built-in `fleet-comms-journal`,
  `fleet-journal-files` and `fleet-comms` endpoints are refused.
- **Bound or not.** A bound Env Ref becomes its placeholder from that provision's plan, whatever
  name the binding exposes it under; the real value is never read for a header. The endpoint must be
  `https://` on port 443 at one of the binding's hosts, and the header must be the binding's header,
  or provisioning refuses (`mcp_header_binding_mismatch`) rather than start an agent the forwarder
  would turn away. An unbound Env Ref is its `.env` value, exactly as the container's variable would
  be: that value is written into the agent's `.mcp.json` and Codex `config.toml`.
- **The value is the whole header.** Nothing is added: an `Authorization` header that needs `Bearer `
  needs it in the value itself.
- **Files.** `.mcp.json` and the Codex `config.toml` are made owner-only (0600) before a value is
  written. Both the orchestrator and the agent run as root, so the agent still reads them.

Removing a mapped Env Ref stays allowed. The mapping is then dangling: it stays visible by name, and
**every later reprovision of that agent is refused (`mcp_header_ref_missing`) until the mapping is
corrected or removed**, even a reprovision for an unrelated change.

| Fault | Meaning |
|---|---|
| `mcp_header_mapping_invalid` | A mapping is not two valid names, names a header twice, names a reserved endpoint, sits on a URL with user info or not `http(s)`, or the stored value cannot be read. |
| `mcp_header_ref_missing` | The Env Ref is not one the agent holds. |
| `mcp_header_value_missing` | An unbound Env Ref has no usable `.env` value: missing, empty, or with a line break or NUL. |
| `mcp_headers_unsupported` | The transport is not `http`, or the provider does not send MCP headers. |
| `mcp_header_binding_mismatch` | A bound Env Ref's binding would refuse this endpoint or header, or it is an SSH key. |

Each is found while the old container still runs, and none names a value.

### Listing a server's tools

The agent config dialog's **Tools & MCP** section shows, under each saved MCP endpoint, the tools
that server offers, with the server's own descriptions, to tick rather than type. The dashboard
gets them from `POST /api/agents/{name}/mcp-tools`: the orchestrator connects to each saved
endpoint as an MCP client, at the address the agent is given, and asks `tools/list`. It is a POST
because it makes the orchestrator send requests, so it needs a credential on every path.

| Endpoint | What is sent | Result |
|---|---|---|
| No headers | Nothing but the request | Its tools |
| A header mapped to an unbound Env Ref | That `.env` value, the one provisioning writes into the agent's MCP configuration | Its tools |
| A header mapped to a bound secret | The secret's real value, and only to an `https` address on port 443 of a host the binding names, in the binding's own header | Its tools |
| The same, where the binding would not send it (another host, port, scheme or header) | Nothing: the endpoint is not asked | `misconfigured`, with the reason |
| A header mapped to a GitHub App secret | Nothing: its key is not a header value | `needs_agent_secret`; its tools are granted by name |
| `fleet-comms-journal` | A read token for that agent, as provisioning mints | Its tools |
| `fleet-comms` | A send token for that agent, as provisioning mints, and only to the origin of `Chat:SouthUrl` | Its tools; `misconfigured` at any other address |

Only saved endpoints are asked: an address typed into the dialog is asked after it is saved, never
before. A redirect is not followed, each server has 10 seconds, and the answer holds tool names,
descriptions and fixed sentences.

This is the one place besides the forwarder that sends a bound secret. The orchestrator already
holds the value, since it writes it into the forwarder's state, so no new party learns it. The
rule it sends under is the forwarder's and provisioning's own (host, port, scheme, header), read
from the same binding. It is sent when someone signed in opens the section or presses Refresh, and
not otherwise. An agent's own requests are unchanged: they carry the placeholder, and only the
forwarder swaps it.

## Secret intake

For an operator who works from chat: an agent proposes a new bound secret and sends a one-time link.
The owner opens it in the dashboard, checks the destinations and pastes the value there. The value
never passes through chat, MCP, Temporal or a log, and the agent never decides where it may go.

1. **Propose.** `create_secret_intake(env_key_name, kind, hosts, header_name?, known_hosts?,
   agent_attachable=false)` returns `{requestId, url, expiresAt}`. It needs a verified agent identity
   and the tool grant; there is no value or free-text argument. The proposal is normalized and
   checked by the binding rules above, then frozen. `get_secret_intake_status(request_id)` returns
   `pending`, `completed`, `failed` or `expired` to the agent that created it; any other id, unknown or
   another agent's, is the same `secret_intake_not_found`.
2. **Approve.** The link is `https://<dashboard>/secret-intake#intake=<token>`. The page removes the
   fragment from the address bar before it requests anything and keeps the token in memory only. A
   signed-out browser signs in first, on the dashboard, with the operator credential. The page shows
   the key, every destination, the header or host keys, whether agents may attach the key, and which
   agent asked. **Check each destination yourself**: an agent that was misled can propose any host,
   but only you can approve it. Nothing is saved until you press Save, and nothing is attached to
   an agent or reprovisioned.

| | |
|---|---|
| Keys | New uppercase `FLEET_SECRET_INTAKE_*` names only. The config API never lists, resolves or writes them, and refuses a key name that is not one plain name (no surrounding space or line break) before it checks anything else. |
| Kinds | `static` (one header on HTTPS hosts) and `ssh_key`. No GitHub App, `exposeAs`, rotation or credential files. |
| Values | At most 16 KiB. `static`: one line of printable ASCII with no spaces, quotes, `$`, `#`, backslash or backtick. `ssh_key`: one unencrypted private key that OpenSSH loads (OpenSSH format with Ed25519, RSA or ECDSA, or PEM RSA or EC P-256/384/521), pasted or read from a file in the browser, written as base64. A key that does not parse is refused (400) before the link is used. |
| Link | 32 random bytes; the orchestrator keeps only its SHA-256, compared in fixed time. It redeems once, within 10 minutes on the monotonic clock. At most 32 are open; a restart clears them. |
| Who | `POST /api/secret-intake/preview {token}` and `POST /api/secret-intake/redeem {token, value}` need the owner's browser session (checked afresh), configured sign-in, `X-Fleet-Request` and an `Origin` equal to `SecretIntake:PublicOrigin`. A link holder without that session, an app token and the service bearer are refused (403). |
| Answers | Redeem: `201 {envKeyName}`; `404` for an unknown, used or expired link; `400` for a value the kind does not take; `409` for a key that exists in any letter case; `503` when it could not be checked or a write failed. A preview never uses the link up, and no GET reads or uses one. |

`SecretIntake:PublicOrigin` (set `SecretIntake__PublicOrigin=https://dashboard.example.test` in
`.env`) is the HTTPS origin links point at and the only `Origin` accepted. It is never inferred from a
request. Without it, `create_secret_intake` refuses. Responses carry `Cache-Control: no-store` and
`Referrer-Policy: no-referrer`; the page loads nothing from another origin.

**Create only, in order.** Under the `.env` write lock (which binding PUT and DELETE also take) the
key is checked against `.env` (even a blank line), bindings and Env Refs, in any letter case; a file or
database that cannot be read is not empty. Then the link is claimed, once, and the binding is
inserted (never upserted). After it commits, the value is appended to `.env` by an atomic rewrite that
also takes group and other access away, and the forwarder state is published by the usual fail-closed
writer. Every orchestrator rewrite of `.env` keeps the file's owner and mode (its temporary file is
owner-only while written), so a host user's owner-only file stays theirs and owner-only through later
edits; when the owner cannot be kept, nothing is replaced. Everything that delivers secrets reads `.env` before the bindings, so it never sees the new
value without its binding. There is no transaction across the database and the file: a failure after
the claim is final, answers `503` with `bindingSaved`, `valueSaved` and `enforced: false`, and leaves
what was written for the operator to repair. The orchestrator is the only writer; do not edit `.env`
on the host while an intake is open.

**Attaching.** Nothing is attached by an intake. `manage_agent_env_refs` refuses every
`FLEET_SECRET_INTAKE_*` key, in any letter case, unless a binding with exactly that name already
exists and says `agentAttachable`; a missing binding is not permission, so an agent cannot attach the
key while a redemption is between its checks and its writes. The operator attaches as for any other
binding. An intake binding cannot be deleted while its value is in `.env` (409), even with
`allowPlainDelivery`: remove the value first.

### Confirming with a Telegram code

An owner who is not signed in to the dashboard (#758) can approve an intake with a six-digit code
sent to their own Telegram. Off by default. The link alone never redeems: the agent that proposed
the intake has the link, but not the code.

The settings live in one file only the orchestrator reads, `secret-intake/telegram.env` under the
fleet base directory, owner-only (0600):

```
ENABLED=true
BOT_TOKEN=<a bot used for nothing else>
USER_ID=<the owner's numeric Telegram id>
```

| Line | Meaning |
|---|---|
| `ENABLED` | `true` to offer codes. Also needs dashboard sign-in and `SecretIntake:PublicOrigin`. |
| `BOT_TOKEN` | A bot used for nothing else. Not an agent's bot, such as the CTO bot. |
| `USER_ID` | The owner's numeric Telegram id, the one Telegram setup uses. Start a chat with the bot first. |

No configuration key or environment variable is read for these. Compose hands the shared `.env`,
which agents can reach through the config tools, to the orchestrator as its environment, so
nothing there can switch codes on, change the bot or change the recipient. A file that is a link, that
anyone but its owner can read, or that cannot be read makes codes unavailable (503). A missing file,
or `ENABLED` other than `true`, means off. The file is read on each request, so a change applies at
once.

Signed out, the intake page shows a second form beside the sign-in form:

1. **Send code to Telegram** (an explicit click) calls `POST /api/secret-intake/request-code {token}`.
   The orchestrator sends Telegram `sendMessage` itself, as plain text: the code, the exact key, every
   destination, the header, whether agents may attach it and who asked, and a reminder to check them
   and to enter the code only on this dashboard, never in chat.
2. The code reveals the proposal: `preview {token, code}`. Save sends `redeem {token, value, code}`.
   The code is checked again in the same step that claims the link; the create-only write order,
   checks and answers are those above.

| Limit | |
|---|---|
| Code | 6 digits from a CSPRNG. Only a keyed digest bound to the link is kept, compared in fixed time. Valid for 3 minutes or until the link expires, whichever is first. Active only after Telegram confirms the send. |
| Sends | One per link, never a resend, and at most 5 across all links in any 10 minutes. Each is counted before the call, failed ones too. |
| Guesses | 5 wrong codes per link, across preview and redeem, lock the code. The owner's signed-in session still works. |
| Who | The three routes are the only ones a signed-out browser may call: exact JSON POSTs with the configured `Origin` and `X-Fleet-Request: 1`. An app token or the service bearer is refused. No session, cookie or other access is issued. |
| Answers | `request-code`: `204`; `403` when off; `404` for an unknown, used or expired link; `429` past a send limit; `503` for unusable settings or a failed send. Preview and redeem by code: `403` for a missing, wrong, expired or locked code; `503` for unusable settings; the rest as above. |

The code never passes through an agent, MCP, a journal or Temporal, and is never logged; neither is
the bot token or the value. A restart forgets every code with the links.

## Revocation and rotation

| Action | Takes effect |
|---|---|
| Remove the Env Ref from an agent (dashboard, REST or MCP) | When the call returns |
| Change or delete a binding | When the call returns |
| Reprovision or deprovision an agent | The old placeholder dies when the old container is removed |
| Delete an agent | When the call returns |
| Change the value in `.env` | Within 10 seconds, with no agent restart |
| Remove the value from `.env` | Within 10 seconds; requests then get 503 `secret_unavailable` |
| Any of the above while the state cannot be written | The call fails; in force at once if the old state could be withdrawn, else within 120 seconds |

The save itself rewrites the state file, and the forwarder reads the file on every request, including
on a connection that was already open. A background pass every 10 seconds keeps the file fresh and
is what picks up `.env` edits. A request already in flight completes.

An SSH grant is revoked on the same events and takes effect on the next login: the socket checks the
state on every connection. **An SSH session that is already open stays open**: it was authenticated
before the revocation and runs between the agent and the server. Close it on the server if that
matters. A rotated key replaces the old one within the same 10 seconds.

### When the state cannot be written

The file is the only way a revocation reaches the forwarder, so a failed write is never reported as
success, and a state that stops being refreshed stops being honoured:

1. **The call fails.** The change is in the database, but REST answers 503 with
   `fault: secret_proxy_state_write_failed`, `saved: true`, `enforced: false`; the MCP tool says the
   change was "NOT published"; a deprovision reports that the grants were not revoked.
2. **The old state is withdrawn.** The orchestrator deletes the state file, and with no state the
   forwarder refuses every request to every bound host. The grant that was just removed stops
   working at once, and so does everything else until the next write succeeds (the background pass
   retries every 10 seconds).
3. **If it cannot even delete the file,** the forwarder's age bound ends it: a state older than
   120 seconds is refused whole. The same bound applies when the orchestrator is down, and when it
   is up but cannot read its database: the background pass then reports a fault and retries every
   10 seconds, the orchestrator keeps running, and the state it could not rebuild simply ages out.

So a revocation is in force when the call returns success, and otherwise within 120 seconds at the
latest. The bound is `SecretProxy__MaxStateAgeSeconds` on the `fleet-secrets` service (30 to 86400).
Lowering it tightens that worst case and shortens how long the orchestrator may be down before
agents lose their bound hosts.

Deleting a binding is refused (409, with the agent names) while any agent references its key,
because the next provision of that agent would otherwise write the value itself into its container.
When that is what you want, the way back to plain delivery, say so:
`DELETE /api/secret-bindings/{key}?allowPlainDelivery=true`. The grants die at once, and each
listed agent receives the value itself on its next provision.

A new host on a binding reaches an agent's `/etc/hosts` only on its next provision. A removed host
stops being served at once.

## Security limits

- **Use, not disclosure, is what a grant allows.** An agent with a grant can send any request the
  bound host accepts with that credential. Bind narrow credentials to few hosts.
- **HTTPS on port 443, to exact host names.** No plain HTTP, database or message-broker
  protocols, no WebSocket or other protocol upgrade on a bound host, and no host without a dot.
  SSH is the one other protocol, through its own binding kind.
- **An SSH grant is a login, not a command.** Whatever the bound user may do on the bound host, the
  agent may do while it holds the grant. Bind a dedicated low-privilege account, not an
  administrator's. The key cannot be read out, used for another host or user, or carried to a
  second host through agent forwarding.
- **An SSH key is bound to host keys, not names.** A server that presents a listed host key is
  the bound host, on any name or port. Check `ssh-keyscan` output against the host before saving it.
- **Headers only.** A value is never written into a URL or a body, so it cannot be posted somewhere
  and read back. A placeholder in a body is relayed as the inert string it is.
- **A bound host that echoes the credential leaks it.** The forwarder withholds a response whose
  headers contain the value (502 `secret_reflected`); it does not inspect response bodies. Do not
  bind a host that reflects request headers in a body.
- **A placeholder is a capability inside `fleet-secrets-net`.** It works only from its agent's
  fixed address, so one copied into a chat or a memory cannot be replayed by another agent. A root
  process on that network that can spoof another container's address is not defended against.
- **The forwarder holds the bound values and the CA key.** Compromising it exposes both. It holds
  nothing else: not `.env`, not the database, not the Docker socket.
- **The CA is trusted only inside granted agent containers.** Whoever holds
  `secret-proxy/ca/ca.key` can impersonate any host to those agents. The directory is created
  owner-only; keep it that way and out of backups that others can read.
- **An agent with the Docker socket, or with `ORCHESTRATOR_AUTH_TOKEN` or
  `ORCHESTRATOR_CONFIG_TOKEN`, is outside the boundary.** It can read `.env` by other means.
- **Bindings are only as protected as the orchestrator's write API.** With an empty
  `ORCHESTRATOR_AUTH_TOKEN` that API is unauthenticated, for bindings as for every other write.
- **Not covered.** Provider OAuth credentials (Claude, Codex); tokens the agent process
  itself uses (its Telegram bot, the journal, MinIO); anything else that is neither sent in an HTTP
  header nor an SSH key.
- **Steering can be bypassed, harmlessly.** A request that does not reach the forwarder (a proxy,
  a hard-coded address, a tool with its own resolver) carries only the placeholder, which is worth
  nothing outside the secrets network. The request fails; nothing leaks.
- **Availability.** While `fleet-secrets` is down, granted agents cannot reach their bound hosts,
  and the same holds once the orchestrator has been down, unable to reach its database or unable to
  write the state for longer than the age bound (120 seconds by default). Every other destination is unaffected, because only
  bound hosts are steered.

## Faults at provision time

All are raised before Docker is called. None falls back to delivering the value. A reprovision
checks every one of them, and that the forwarder state can be written, before it stops the old
container, so a refusal leaves a working agent working. The one exception is
`secret_proxy_network_unavailable`, which only Docker can report: by then the old container is gone.

| Fault | Meaning |
|---|---|
| `secret_proxy_disabled` | The core credential forwarder is unavailable. |
| `secret_proxy_subnet_invalid`, `secret_proxy_address_invalid` | Check the subnet and proxy address. |
| `secret_proxy_ca_missing` | `fleet-secrets` has not created its CA yet. |
| `secret_proxy_address_exhausted` | The subnet has no address for this agent id. |
| `secret_expose_conflict` | Two bound keys, or a bound and a plain key, use one variable name. |
| `secret_proxy_network_unavailable` | The container could not join `fleet-secrets-net` at its address. It is removed, not started. |
| `secret_ssh_agent_name_unsupported` | The agent holds a bound SSH key and its name cannot name a socket directory (plain characters, at most 48). |
| `secret_ssh_directory_unavailable` | `secret-proxy/ssh/<agent>` could not be created under the fleet base directory. |

## Files and settings

| Path under the fleet base directory | Written by | Holds |
|---|---|---|
| `secret-proxy/state/state.json` (0600, directory 0700) | orchestrator | Bindings, current values, grant hashes |
| `secret-proxy/ca/ca.crt` | `fleet-secrets`, first start | The CA certificate mounted into granted agents |
| `secret-proxy/ca/ca.key` (0600) | `fleet-secrets`, first start | The CA key; never mounted anywhere else |
| `secret-proxy/ssh/<agent>/` | `fleet-secrets` | That agent's signing socket and bound host keys; mounted read-only into that agent only. Never a key |

| `.env` key | Default | Used by |
|---|---|---|
| `FLEET_SECRETS_SUBNET` | `10.213.96.0/22` | `fleet-secrets-net`; orchestrator `SecretProxy__Subnet` |
| `FLEET_SECRETS_ADDRESS` | `10.213.96.2` | The forwarder's address; orchestrator `SecretProxy__Address` |

Both settings are read at startup. Run `phleet up` after changing them. Reprovision every agent after changing the subnet.

Replacing the CA: stop `fleet-secrets`, remove both files in `secret-proxy/ca/`, start it, then
reprovision every agent that holds a placeholder. With only one of the two files present the
forwarder refuses to start rather than silently create a new CA.

The `fleet:secrets` image is built on the released .NET runtime, not the preview base the other
services use: on the preview base the forwarder failed to validate an upstream certificate in the
end-to-end harness. The cause was not established.

## Troubleshooting

- **An agent gets 403 with `X-Fleet-Secrets-Error`.** The code names the cause; see the table above.
  `secret_grant_unknown` after a reprovision usually means a tool cached the old placeholder.
- **TLS errors to a bound host from a tool.** The tool does not use the system trust store. The
  orchestrator sets `NODE_EXTRA_CA_CERTS` (Node), `REQUESTS_CA_BUNDLE` (Python `requests`, pip) and
  `SSL_CERT_FILE` (OpenSSL-style clients, rustls tools such as uv); a runtime with its own store,
  such as Java or Deno, needs its own setting pointed at
  `/usr/local/share/ca-certificates/fleet-secrets.crt`. Every request to a bound host goes through
  the forwarder, authenticated or not, so this matters most for a host many tools download from.
- **A bound host answers 401 and the forwarder log shows no request.** The tool did not go through
  the forwarder. Steering is an `/etc/hosts` entry, so a tool that sends its traffic through an HTTP
  proxy (`HTTPS_PROXY`) lets the proxy resolve the host and bypasses it; the real host then receives
  the placeholder, which it rejects. Add the bound hosts to `NO_PROXY` for that agent.
- **`docker logs fleet-secrets`** has one line per request: host, method class, agent, key, status
  and a fixed reason. It never contains a URL, a header value, a placeholder or a secret.
- **Every bound host refuses with `secret_state_unavailable`, or TLS to it fails.** The forwarder
  has no usable state. `docker exec fleet-secrets curl -s http://127.0.0.1:8080/health` names why:
  `state_missing` (never written, or withdrawn after a failed write), `state_stale` (not refreshed
  within the age bound: is the orchestrator running?), or `state_unreadable`. The orchestrator log
  has the matching `SecretProxy state …` line.
- **Health:** the same command reports `"state":"loaded"` when all is well, and `sshSockets`, the
  number of agents that currently have a signing socket.
- **`ssh` says `Permission denied (publickey)` for a bound host.** In the agent, `ssh-add -L` shows
  what the socket offers. Nothing listed: the key did not load (`docker logs fleet-secrets` has
  `ssh key … could not be loaded`: it is encrypted, or not a private key) or `.env` has no value.
  `Could not open a connection to your authentication agent`: there is no socket, so the grant is
  not in the state (reprovision the agent) or the state is missing or stale. Listed but refused with
  `agent refused operation`: the user or the server's host key is not one the binding lists.
- **`Host key verification failed` for a bound host.** The server's host key is not in the binding's
  `knownHosts`. If the host was rebuilt, update the binding; the socket picks it up in seconds.

## Tests

- `tests/Fleet.SecretProxy.Tests/`: injection, wrong destinations, revocation, leaks, the CA and
  GitHub App minting, against the real forwarder on loopback. `SshAgentGateTests` runs the signing
  socket against the real `ssh-agent` and `ssh-add`, and passes without running where those are not
  installed.
- `tests/Fleet.Orchestrator.Tests/Services/SecretPlaceholderProvisioningTests.cs` and
  `Endpoints/SecretBindingEndpointsTests.cs`: what a container is created with, what is written to
  disk, and that a save revokes at once.
- `tests/Fleet.Orchestrator.Tests/Endpoints/SecretIntakeCodeTests.cs`: the Telegram code path, its
  limits, refusals and where its settings may come from.
- `tests/Fleet.Orchestrator.Tests/Endpoints/SecretIntakeTests.cs`: secret intake, from the link to
  the bound delivery, who may redeem, collisions, concurrent redemption, MCP attachment during a
  redemption, and write faults.
- `tests/Fleet.Orchestrator.Tests/Services/McpHeaderEnvTests.cs` and
  `Endpoints/AgentConfigMcpHeadersTests.cs`: MCP endpoint header mappings, from the save to the
  rendered files and every refusal.
- `AGENT_IMAGE=<agent image> bash tests/secret-proxy/mcp-headers.sh`: the pinned Claude and Codex
  clients send MCP `initialize` with two mapped headers through the forwarder to a mock MCP server.
  Needs Docker and `dotnet`; a missing daemon, image or CLI is an infrastructure failure (exit 2),
  never a pass.
- `bash tests/secret-proxy/run.sh`: the end-to-end harness. It runs the real `fleet-secrets` image, a
  fake HTTPS upstream, two real `sshd` servers that both accept the bound key, and a client
  container using `curl`, `git`, `gh`, node, python, `ssh` and `scp`. Set
  `AGENT_IMAGE=fleet:agent` to use the real agent image as the client.
