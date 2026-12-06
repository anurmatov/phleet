# Antigravity provider

Fleet no longer launches Antigravity using a Gemini API key. The `gemini` provider name is
recognized for existing configurations, but provisioning, reprovisioning and agent startup refuse
it with `antigravity_subscription_unqualified` while [subscription qualification](https://github.com/anurmatov/phleet/issues/635) is pending.

## Existing API-key configurations

There is no automatic migration. Do not add a new key or try to start the blocked configuration.
Fleet does not delete saved keys, bindings, profiles or conversations. A refused reprovision
leaves the old container and its files untouched; it does not stop an already-running old
image. Changing the saved provider does not make the legacy container safe to start. Plan any
migration or service stop separately.

## Subscription ACP

The local `gemini-interactive` command is separate from the agent host. It accepts no prompt
argument or redirected input. In this release, even at a terminal it refuses before reading
a prompt, launching the CLI or touching credentials. There is no automated, Telegram or
configuration-driven route to the interactive runner.

The offline runner exercises a fresh, single Neon High turn over the official ACP wire format.
Synthetic tests drive the same console entry and cover streaming, cancellation and refusal without
replay, including changed accounts and expired proof. The pinned binary
also completes an offline, signed-out ACP handshake with no model prompt; this does not qualify
owner sign-in, credential isolation or billing. No settings can enable a real
launch in this version. The intended native runtime owns its sign-in and credentials outside Fleet;
Fleet does not import auth state, pass API keys or ADC, or fall back to metered access.

### One native sign-in owner

The intended local runtime owns its profile and renewal. Fleet would bind to a session, not
mount or copy raw Google credentials. It does not extend `AuthTokenRefreshWorkflow`, call OAuth
endpoints, or force refresh. The signed MCP identity is separate from Google sign-in.

### What the offline integration proves

The pinned Linux binary advertises Antigravity instruction append and, with
`--process-per-session`, HTTP MCP in its signed-out ACP handshake. The handshake sends no model
prompt. The synthetic console test selects advertised model and thinking options and verifies
their effective values on the same session. It sends assembled instructions separately from user
text and refuses missing, stale or truncated fixture readback. The pinned runtime does not have
a demonstrated supported readback of the complete effective instructions before prompting.

The MCP fixture sends only configured, trusted HTTPS endpoints and a synthetic per-agent
Authorization bearer to a simulated ACP peer. An isolated MCP server with the real Fleet identity
and grant filters accepts one granted tool and refuses an ungranted one. This does not prove native
ACP header delivery, redirect handling or tool isolation. Real launch remains unavailable.

### Native session prerequisite

On the exact Linux x64 `agy` 1.5.14 pin, a disposable empty profile with socket creation
denied negotiated ACP on stdio, but `session/new` returned `-32603`: the native language
server tried to listen on `127.0.0.1:0`. This was observed with and without
`--process-per-session`. The test sent no authentication or prompt. This is a native
startup failure under the socketless boundary, not an authentication or renewal result.

The standard network-none harness still checks only `initialize`. To repeat the negative
probe, run `tests/antigravity-cli/acp_handshake.py` on the pinned binary with
`AGY_ASSERT_SOCKETLESS_REFUSAL=1` and an external sandbox that denies the `socket` syscall.
A network namespace without outside routes does not deny loopback listening. Do not
work around the failure by silently allowing the listener. A supported listener-free
session contract is needed before provisioning can proceed. Keep real launch off pending #635.
