# Phleet

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset=".github/assets/phleet-logo-dark.svg">
    <img src=".github/assets/phleet-logo-light.svg" alt="phleet" width="360">
  </picture>
</p>

**Run your own team of AI agents.** Give each agent a role, a personality and the tools it needs. Talk to them in Web Chat or the native iOS app, invite one into a Telegram group or ask several to work together.

Phleet runs in Docker on your own machine. Use an existing **Claude, Codex or Gemini subscription**, connect **Ollama, LM Studio or a compatible MLX server**, or mix models across agents. Provider sign-in runs inside a container and Phleet schedules OAuth refresh every 30 minutes. Your provider’s plan limits apply.

[**Watch the 80s intro**](https://youtu.be/hH6Pya5ltv4) · [**Quickstart**](#quickstart) · [**Create an agent**](docs/agents.md#give-an-agent-a-role) · [**iOS app**](https://apps.apple.com/app/phleet-console/id6812988884) · [**Documentation**](https://phleet.org/docs/) · [**X**](https://x.com/phleetorg)

<p align="center">
  <a href="https://youtu.be/hH6Pya5ltv4">
    <img src=".github/assets/phleet-intro-poster.jpg" alt="Phleet: Self-hosted home for persistent AI agents" width="900">
    <br>
    <strong>Watch the 80-second Phleet intro on YouTube</strong>
  </a>
</p>

## What you do with it

| Agent | What you might ask |
| --- | --- |
| Budget helper | “Compare these two months of spending. Which categories changed the most? Show your math.” |
| Group chat host | “Give our family a riddle. Let us guess and offer a hint if we get stuck.” |
| Study partner | “Quiz me on these notes, one question at a time. Come back to anything I miss.” |
| Trip planner | “Our friends have two ideas for the weekend. Compare them and draft a poll for the group.” |
| Developer and reviewer | “Add CSV export. Have a second agent review the change and wait for my approval before merging.” |

You define these roles. Start with one conversation, then [add agents](docs/agents.md), [schedule recurring tasks](docs/agents.md#agent-managed-schedules) or [build a workflow](docs/workflows.md).

<p align="center">
  <img src=".github/assets/phleet-dashboard.png" alt="Phleet dashboard showing agent activity and workflows awaiting approval" width="900">
  <br>
  <em>See which agents are working and which workflows need your decision.</em>
</p>

## One request, start to finish

Suppose an orders table shows 25 rows at a time and you want a CSV export. This example uses the design-to-PR workflow included with a fresh install.

1. **You ask in chat.** In Web Chat, the iOS app or Telegram, ask your lead agent to start a design-to-PR run: *“Let users export all filtered orders to CSV.”*
2. **One agent plans it, then builds it.** It drafts the design as a GitHub issue. After a reviewer checks the design and you approve it, the agent writes the code on a branch and opens a pull request.
3. **A separate agent reviews the code.** It tries a filter that matches 83 orders and finds only 25 in the file. The developer fixes pagination and adds a test, then the new commit goes through review and CI again.
4. **You decide what merges.** Temporal holds the run, even across restarts, until you approve, reject or request changes in the dashboard. Your approval covers only the commit you reviewed. To skip the approval stops, opt into [autonomous delivery](docs/autonomous-delivery.md); independent review and CI still apply.

**Try it yourself:** [follow this example step by step](docs/first-workflow.md) with a test repository.

## Quickstart

For a fresh install, use [macOS or Linux](docs/platform-support.md) with Docker (24+ recommended), Compose v2, about 4–8 GB RAM and 20 GB free disk. You need one supported subscription or a local model server. You can try Web Chat without Telegram or GitHub.

**Hosting on a VPS?** [Deploy over HTTPS without SSH](docs/deploy-vps.md) with cloud-init, or try the Elestio preview.

**Already running Phleet?** Check the [required identity migration](docs/agent-identity.md#existing-install-migration) and [upgrade notes](docs/upgrading/README.md) first. Preserve the shared signing key and verify signed callers before upgrading.

```bash
curl -fsSL https://raw.githubusercontent.com/anurmatov/phleet/main/install.sh | bash
phleet init
```

[The installer](install.sh) verifies the CLI binary’s SHA-256 checksum. `phleet init` starts the stack and opens the dashboard signed in. State lives in `~/.phleet/` by default.

1. **Connect one provider.** In a terminal run `phleet auth claude`, `phleet auth codex` or `phleet auth gemini`. No provider CLI is required on your host. For a local model, select your server in the wizard.
2. **Launch your Co-CTO.** Choose **Skip for now** at the integrations step, then launch your first agent.
3. **Send a message in Web Chat.** Try *“Host a family quiz. Ask one riddle at a time and let us guess.”* If you like the result, [give a dedicated agent that role](docs/agents.md#give-an-agent-a-role).

Run `phleet open` to reopen the dashboard, `phleet doctor` to check the installation and `phleet down` to stop the stack. See [setup](docs/setup.md) for headless hosts, local builds and optional integrations, or the [CLI reference](docs/cli.md) for all commands.

### Remove Phleet

`phleet down` preserves containers and volumes. For permanent removal, follow the [uninstall steps](docs/setup.md#uninstall).

## How it works

<p align="center">
  <picture>
    <source media="(max-width: 600px) and (prefers-color-scheme: dark)" srcset=".github/assets/phleet-roles-mobile-dark.svg">
    <source media="(max-width: 600px)" srcset=".github/assets/phleet-roles-mobile-light.svg">
    <source media="(prefers-color-scheme: dark)" srcset=".github/assets/phleet-roles-dark.svg">
    <img src=".github/assets/phleet-roles-light.svg" alt="Talk to a budget helper, quiz host, researcher or developer through Web Chat, Telegram or iOS. Choose tools, memory and schedules for each agent." width="960">
  </picture>
</p>

Chat with one agent directly or have several work together. [Explore the services behind Phleet](docs/architecture.md).

Each agent runs in its own container with a persistent provider session and [tools you grant](docs/agent-identity.md). RabbitMQ delivers tasks. Temporal keeps the workflow state across restarts, including decisions waiting for you. Agents can share [searchable memory](docs/memory-search.md) across sessions.

Use the dashboard or ask your Co-CTO to [create agents and assign roles](docs/agents.md). Edit [workflow definitions](docs/workflows.md#visual-workflow-editor) without redeploying services. Keep human approvals or opt into [autonomous delivery](docs/autonomous-delivery.md).

**What stays on your host?** Phleet stores configuration, workflow history and memory locally. With a local model server, prompts, tool output and context stay on your machine or network during inference. Cloud agents send prompts and relevant context to the provider. Connected tools can also send data to external services. Read about [host access and network boundaries](docs/architecture.md#network--identity-boundaries).

## Providers and platforms

| Agent | Sign in or connect |
| --- | --- |
| Claude | `phleet auth claude` |
| Codex | `phleet auth codex` |
| [Gemini via Antigravity](docs/providers/gemini.md) | `phleet auth gemini` |
| [Local models](docs/providers/local-models.md) | Claude: Ollama or MLX servers that support the Anthropic Messages API. Codex: Ollama, LM Studio or another OpenAI-compatible server using either preset. |
| [Z.ai GLM Coding Plan](docs/providers/codex-hosted-models.md) | Subscriber API key through Codex |

See [provider quotas and billing](docs/providers/README.md#quotas-usage--billing-safeguards) and [platform support](docs/platform-support.md). Windows binaries are available on [GitHub Releases](https://github.com/anurmatov/phleet/releases). Docker Desktop with WSL2 is experimental.

## Optional features

**[Phleet Console for iOS](https://apps.apple.com/app/phleet-console/id6812988884)** pairs by QR code from [Connect a phone](docs/phone-setup-code.md). Your phone talks straight to your own Phleet server — no Phleet account and no cloud server in between. Reach it from outside your home network with Tailscale (stays 100% private on your tailnet) or a Cloudflare Tunnel (works on any phone with no VPN), with zero open router ports; try the built-in demo before connecting.

- [Web Chat and the iOS app](docs/comms-deployment.md) · [Connect a phone](docs/phone-setup-code.md) · [Push notifications](docs/push-notifications.md)
- <a id="send-a-photo-or-file-to-telegram"></a><a id="telegram-tool-display"></a>[Telegram files and tool display](docs/telegram.md) · [Message priority](docs/primary-human-priority.md) · [Human input requests](docs/human-input-requests.md)
- [Secret placeholders and MCP headers](docs/secret-placeholders.md) · [Qdrant and Temporal credentials](docs/datastore-client-auth.md)
- <a id="usage-feed"></a>[Usage feed and dashboard](docs/configuration.md#usage-feed-optional) for per-agent token counts and cost estimates

## Documentation

| Topic | Where |
|---|---|
| Setup in detail, start and stop, upgrading | [docs/setup.md](docs/setup.md) |
| `phleet` CLI command & flag reference | [docs/cli.md](docs/cli.md) |
| Services, task flow, consensus review, workflow editor | [docs/architecture.md](docs/architecture.md) |
| Agents, roles, project contexts, MCP grants, schedules | [docs/agents.md](docs/agents.md) |
| Workflows, consensus review, visual editor & autonomy | [docs/workflows.md](docs/workflows.md) |
| AI providers (Claude, Codex, Gemini, Local, GLM) | [docs/providers/](docs/providers/README.md), [docs/platform-support.md](docs/platform-support.md) |
| Configuration files, size warnings, agent config fields | [docs/configuration.md](docs/configuration.md) |
| Memory search: what it finds, filters, settings | [docs/memory-search.md](docs/memory-search.md) |
| Sign-in, agent identity, secret placeholders | [docs/sign-in.md](docs/sign-in.md), [docs/agent-identity.md](docs/agent-identity.md), [docs/secret-placeholders.md](docs/secret-placeholders.md) |
| Projects, GitHub Apps, repository sync and agent requests | [docs/projects.md](docs/projects.md) |
| What agents and workflows are doing and did | [docs/activity.md](docs/activity.md) |
| Container health, CPU, memory, logs and restarts | [docs/containers.md](docs/containers.md) |
| Troubleshooting | [docs/troubleshooting.md](docs/troubleshooting.md) |
| Upgrade notes for existing installations | [docs/upgrading/](docs/upgrading/README.md) |
| Building and testing from source | [docs/development.md](docs/development.md) |
| Client & wire contracts | [docs/conversation-protocol.md](docs/conversation-protocol.md), [docs/first-party-api.md](docs/first-party-api.md), [docs/workflow-event-values.md](docs/workflow-event-values.md) |

## Community

Follow [@phleetorg on X](https://x.com/phleetorg), join the [public Telegram group](https://t.me/phleet) or [open a GitHub issue](https://github.com/anurmatov/phleet/issues).

## Contributing and license

See [CONTRIBUTING.md](CONTRIBUTING.md). MIT — see [LICENSE](LICENSE).
