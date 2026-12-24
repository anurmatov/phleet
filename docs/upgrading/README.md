# Upgrade notes

Read the note that applies before upgrading an existing installation. Day-to-day upgrading is `phleet upgrade`, described in the [setup guide](../setup.md#6-upgrade-phleet).

## GitHub access through projects

**Breaking change.** The old app credentials in `.env`, agent GitHub Env Refs, overrides and GitHub App bindings no longer grant access. The upgrade leaves your stored values in place. It cannot remove keys or tokens already delivered to a running container.

1. Update the CLI and stack together with `phleet upgrade`. Confirm that `fleet-secrets` is healthy. It now runs on every installation. If the internal network overlaps another subnet, adjust [the network settings](../secret-placeholders.md#files-and-settings) before upgrading.
2. Review project members. Give tools that can change assignments, import repositories or link them to projects only to trusted administrators.
3. In **Settings → Integrations**, [create or reuse a GitHub App](../projects.md#connect-github). For an existing app, use a new private key so that you can revoke the previous one. Install the app on the intended repositories, sync, import each repository and link it to the appropriate projects.
4. Reprovision all existing agents with the updated image. A restart keeps the previous container environment. Revoke retired keys and tokens on GitHub and remove unused deployment credentials after checking the replacement. For an immediate cutoff, revoke the old credentials before the transition.
5. Confirm an assigned agent can access a private test repository and an unassigned agent cannot. Later changes to GitHub access take effect without reprovisioning.

## Antigravity API-key launch removed

Start and restart now verify that the inspected container has the expected read-only
`/app/appsettings.json` bind, backed by the same `Provisioning:BaseDir` path on the Docker host
and visible to the orchestrator. If an older container lacks this layout, reprovision it with the
current layout before starting it. Antigravity (`gemini`) agents now run on Google AI subscription
OAuth via ACP (`phleet auth gemini`); legacy API-key setups are no longer supported. See the
[Antigravity provider guide](../providers/gemini.md).

## Mandatory signed MCP identity

Before strict binaries, migrate on `2a338668893527017fbaf77781906e9a9bb141ab` (PR610) or a later
pre-hardening descendant, preserve the shared key and collect signed native read receipts for
all eligible active/external callers. Remap config-token Authorization to `X-Fleet-Config-Token`
before reprovisioning. Migrate or stop running unsupported-provider callers, preserve stopped
callers and capture compatible images/config/key together. Upgrade refuses a missing/invalid key
before changes and does not reprovision agents. There is no unsigned mode; rolling back to old
binaries restores unsigned exposure. Follow the full [migration and undo procedure](../agent-identity.md#existing-install-migration).

## Temporal and Qdrant leave the agents' network

Temporal (server, UI, database) and Qdrant move off `fleet-net` to networks no agent joins.
`phleet upgrade` recreates them on a generated stack. A deployment with its own compose file makes the
change by hand, and anything that reached Temporal, its UI, its database or Qdrant by Docker name
from `fleet-net` stops working. Steps, checks and rollback:
[docs/agent-identity.md](../agent-identity.md#moving-an-existing-install).

## Loopback ports and the Qdrant pin

Before upgrading past the loopback-ports change, read **[docs/upgrading/internal-ports-loopback.md](internal-ports-loopback.md)**: Temporal, its UI, fleet-memory and fleet-bridge stop being reachable from other machines, and Qdrant is pinned, so `phleet upgrade` refuses to move Qdrant by more than one minor release, or backwards.

## Memory search re-index

The first start of fleet-memory after the memory-search change embeds every memory again, once: one embedding call per section (a memory over 1,200 characters is several sections), one after the other. The service answers during it, and later starts embed only what changed. How to estimate the cost for your store, what search does meanwhile, and how to go back to an earlier image are in **[docs/memory-search.md](../memory-search.md#what-a-start-costs)**.

## Pi provider removed

Before upgrading from a release with Pi, [move every Pi agent to Claude or Codex and reprovision](remove-pi.md).

## Project context cards removed

Project cards, per-assignment `full` / `card` modes and project routes were removed in
#346. An install that ran the card build must follow
**[docs/upgrading/remove-project-context-cards.md](remove-project-context-cards.md)**
before deploying.

## Managed sandbox runtime removed

An install that ran the stock OpenShell (managed sandbox runtime) build must follow
**[docs/upgrading/remove-managed-runtime.md](remove-managed-runtime.md)** before
deploying: that integration was removed.

### Fleet consultation

Stop and remove the old `fleet-bridge` consumer before starting `fleet-consultation`. Do not run
both against the shared RabbitMQ reply queue. The image is still `phleet-bridge`; the Compose
service and .NET project changed names, not the image or port. Remove old bridge target and chat
overrides from custom Compose files. Upgrade the Orchestrator and target agents, then create
consultation tokens in Credentials. Update clients to use `/mcp` with the new bearer and the tools
`consult_agent` / `report_to_agent`; the former tool names have no aliases. Ensure registered relay
short names match deployed agents and are unique before granting access. Stop the old agent
before reusing its relay short name.
