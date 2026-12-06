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

### Credential attachment and renewal are unqualified

The pinned `agy acp` runtime has no demonstrated supported contract for attaching the operator's
sign-in read-only while keeping raw tokens inaccessible to the agent and its tools. Nor has it
demonstrated a supported expiry check and app-owned renewal after expiry that
`AuthTokenRefreshWorkflow` could coordinate. A signed-out handshake, a cached session opening,
or a reply before expiry is not proof of either contract.

Fleet has not added or extended a refresh workflow for Antigravity. Keep launch blocked until
[#635](https://github.com/anurmatov/phleet/issues/635) independently qualifies both contracts.
Do not copy tokens, mount the retired Gemini CLI credentials, or call private OAuth endpoints.
