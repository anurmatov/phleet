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

The offline runner exercises a fresh, single Neon High turn over the official ACP wire format.
Synthetic tests cover streaming, cancellation and refusal without replay. The pinned binary
also completes an offline, signed-out ACP handshake with no model prompt; this does not qualify
owner sign-in, credential isolation or billing. No settings can enable a real
launch in this version. The intended native runtime owns its sign-in and credentials outside Fleet;
Fleet does not import auth state, pass API keys or ADC, or fall back to metered access.
