# Harness defaults per mode, the effective-settings view and `harnessExtra` (#460)

Phleet passes opinionated settings to the Codex and Claude Code CLIs based only on the mode an agent
already runs in, and lets an operator adjust them through one per-agent field. `HarnessDefaults.Build`
(`src/Fleet.Shared/HarnessDefaults.cs`) is the only code that computes them; the orchestrator's view,
the generated `codex-root.toml`, both executors and the agent's started-plan report all call it.

> **Rollout status.** The orchestrator part (#462) stores and validates `harnessExtra`, serves
> `GET /api/agents/{name}/effective-harness`, writes `.generated/codex-root.toml` and mounts it. The
> agent image applies the plan (executors, `entrypoint.sh`) and reports its sha; the dashboard shows it.
> An agent still on an older image ignores the file and the field and reports no sha, so the view
> shows "not reported" until the agent is **recreated on the new image** (a restart is not enough).

**Mode** is derived, never configured: **local** when the agent has a local server URL (a Codex local
provider, or `ClaudeLocalModel.IsEnabled`), **cloud** otherwise. Hosted Codex providers (`zai/`) are cloud.

## Codex

| setting | where | cloud | local |
|---|---|---|---|
| `web_search` | thread `config` | unchanged (`cached`) | `"disabled"` |
| `features.view_image` | thread `config` | unchanged | `false` |
| `model_reasoning_summary` | thread `config` | unchanged | `"none"` |
| `tool_output_token_limit` | thread `config` | unchanged | `clamp(ContextWindow / 16, 4000, 25000)`, omitted when unset |
| `features.apps`, `features.remote_plugin`, `features.skill_mcp_dependency_install` | thread `config` | `false` | `false` |
| `check_for_update_on_startup` | `config.toml` root | `false` | `false` |
| `analytics.enabled` | `[analytics]` | `false` | `false` |
| `history.persistence` | `[history]` | `"none"` | `"none"` |

**Checked on the pinned codex 0.164.0 (AC-C1, `tests/codex-harness-keys/run.py` in CI).** Codex's
config parser ignores unknown keys, so each key is sent with a wrong-typed value: every key above makes
`thread/start` fail naming it, so the CLI reads it. The design's `tools.view_image` is **not** read by
this pin (any value is accepted and the tool stays); `features.view_image` is, and is what Fleet sets.
On a captured local request the defaults remove exactly the `web_search` and `view_image` tools; the
multi-agent tool stays.

Unchanged: `features.multi_agent` (the Codex runtime instruction relies on its tools),
`model_auto_compact_token_limit`, `project_doc_max_bytes` and AGENTS.md handling. Thread entries never
overwrite keys already in `thread/start` `config` (hosted-provider keys, `model_context_window`).

`codex-root.toml` holds the root key first, then the `[analytics]` and `[history]` tables: a key
written after a table header would belong to that table. Provisioning writes it to
`.generated/codex-root.toml` before the container is created and mounts it read-only at
**`/app/codex-root.toml`**, for Codex agents only. At container start `entrypoint.sh` calls the agent
binary's `prepare config`, which reads that path and writes it first into `~/.codex/config.toml`, then
the `[mcp_servers.*]` tables.

## Claude Code

| setting | cloud | local |
|---|---|---|
| `--tools` | not emitted: every built-in kept | not emitted: every built-in kept |
| `--disallowedTools WebSearch` | unchanged | applied |
| `--exclude-dynamic-system-prompt-sections` | applied | applied |
| `--strict-mcp-config` | applied | applied |
| env `CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=1` | applied | applied |
| env `MAX_MCP_OUTPUT_TOKENS` | unchanged | `clamp(ContextWindow / 16, 4000, 25000)`, omitted when unset |

In local mode the env list starts with today's local-model entries (`ClaudeLocalModel.BuildEnvironment`),
all kept.

`--tools` rules (CEO direction, #460): **an agent keeps every built-in by default.** The plan emits
`--tools` only when `harnessExtra` carries a `--tools <names>` line, the one explicit way to narrow.
The narrowed list is:

- **Always kept:** `Agent`, `Task` (the pinned CLI reports `Agent` as `Task`), `ToolSearch`, `Skill`,
  `TodoWrite`, `TaskStop`, `SendMessage`; in cloud mode also `WebFetch` and `WebSearch`. One fixed
  constant, `HarnessDefaults.KeptTools`.
- **The agent's `AllowedTools` built-ins**, by base name: the text before the first `(`
  (`Bash(git *)` → `Bash`). `mcp__*` entries are never passed. Duplicates are removed and the names
  sorted, so input order never changes the plan.
- **The names on the line.**

**The agent's own six are no restriction.** `AgentOptions.AllowedTools` defaults to `Read, Write, Edit,
Bash, Glob, Grep`, and the .NET configuration binder **appends** the generated list to that default
rather than replacing it. Every running agent's `AllowedTools` therefore starts with those six. They never
cause a `--tools` flag. In an explicit narrowing they stay in the list, because the agent pre-approves
them (`HarnessDefaults.AgentDefaultAllowedTools`; the orchestrator prepends them in `HarnessInputFor`, so
its computed plan is the one the agent runs).

**Checked on the pinned CLI 2.1.280 (AC-C2).** With no `--tools`, `-p` mode offers `Bash`, `Cron*`,
`DesignSync`, `Edit`, `EnterWorktree`, `ExitWorktree`, `ListAgents`, `Monitor`, `NotebookEdit`,
`PushNotification`, `Read`, `ReportFindings`, `ScheduleWakeup`, `SendMessage`, `Skill`, `Task`,
`TaskStop`, `WebFetch`, `WebSearch`, `Workflow` and `Write`. An explicit list keeps only the names it
gives and **silently ignores unknown ones**, so a misspelled kept name fails without an error. That is
why `SendMessage` (continue a sub-agent) and `TaskStop` (stop a background task) are kept; the
`TaskCreate`/`TaskList` todo tools are not in the default `-p` set and are not added. `TodoWrite` is not
offered on this pin and `ToolSearch` only against the first-party API: with a local base URL Claude Code
turns tool search off and loads MCP tools up front. A real cloud session with the full cloud argument
list and an explicit `--tools` narrowing loaded a deferred MCP tool through `ToolSearch`, called it,
and ran a background `Agent` task to `task_notification completed`. By default no built-in is removed;
only local mode's `--disallowedTools WebSearch` removes one.

## Model families (cloud)

The dashboard's cloud model picker offers families, not dated versions, which go stale. **Claude:**
`opus`, `sonnet`, `haiku`, passed to `--model` unchanged; Claude Code resolves them to its current model
(a Claude CLI bump can move them, see `CLAUDE.md` "Provider CLI Pins"). **Codex:** `sol`, `terra`,
`luna`. Codex 0.170.0 still does not resolve these (rechecked for #625). `thread/start` accepts `sol` and sends it to
`/v1/responses` unchanged, its bundled catalog has no bare family names, and a ChatGPT-account login
refuses a model outside that catalog. So `HarnessDefaults.CodexModelAliases` maps them, the only place
they are mapped:

| alias | model id sent |
|---|---|
| `sol` | `gpt-6.2-sol` |
| `terra` | `gpt-5.6-terra` |
| `luna` | `gpt-6-luna` |

The effective-settings view shows the resolved id (`codex.model`), and it is part of the plan sha. The
codex CI job checks that every target is in the pinned CLI's `model/list` catalog
(`tests/codex-harness-keys/run.py`). Move the map together with any Codex CLI bump. Local mode keeps
free-text tags. A stored dated id (`gpt-5.6-sol`, `claude-opus-4-7`), a hosted `zai/` model or any other
value keeps working and is never rewritten. The picker's **custom…** entry takes any such id, hosted `zai/`
models included (#465); a stored one opens in that custom input until someone picks a family.

## `harnessExtra`

### Native Codex tuning

Use the exact marker on the first line of `harnessExtra` to choose native mode:

```toml
# codex-native-v1
model_verbosity = "low"
```

Use one bare top-level key and one double-quoted string, Boolean, or integer per line.
The same field limits and existing write permissions apply. Do not mix native and legacy
syntax or enter secrets. Codex interprets the values; Fleet validates their shape and
protects routing, credentials, tools, sandbox, and other managed controls through
`CodexNativeKeyPolicy.json`. Native tuning applies to both new and resumed threads, after
mode defaults and before Fleet-owned thread controls. It does not enter `config.toml`.

The authenticated dashboard editor shows the original draft. The effective-settings
view shows the applied names, masked values and plan drift. A conflict means another
writer changed the provider, local URL or draft: reload before resubmitting. An invalid
saved native draft refuses provisioning. To roll back, restore the old text or clear it
and use the existing reprovision flow. Clear or restore every native draft before
downgrading to a version that does not understand the marker.

### Legacy override syntax

One nullable `text` column (`agents.harness_extra`), at most 4,096 characters and 50 lines. Claude and
codex only; gemini refuses a non-empty value with `unsupported_provider`.

| surface | name |
|---|---|
| REST | `harnessExtra` on `GET`/`PUT /api/agents/{name}/config` and `POST /api/agents` |
| MCP | `harness_extra` on `update_agent_config` and `create_agent`; shown by `get_agent_config` |
| agent | `Agent.HarnessExtra` in the generated `appsettings.json`, written only when set |

`""` clears it (stored `null`); any other text is stored verbatim and `GET` returns it byte for byte. A
change applies on **reprovision**. Blank lines and lines starting with `#` are ignored.

**Codex lines** are `key = value` (strings quoted, as in TOML). **Claude lines** are `--flag [value]`,
`!--flag` (turn a removable default off) or `NAME=value` (env).

**Allowlist** — anything else is refused with HTTP 400 (`{error, code, field, line}`) or an MCP tool
error naming the line, the reason and the allowed names; nothing is written:

| provider | setting | value |
|---|---|---|
| codex | `web_search` | `"disabled"`, `"cached"` or `"live"`; local: `"disabled"` only |
| codex | `features.view_image` | `true`/`false`; local: `false` only |
| codex | `model_reasoning_summary` | `"none"`, `"auto"`, `"concise"` or `"detailed"` |
| codex | `tool_output_token_limit` | integer 1000–100000 |
| codex | `features.apps`, `features.remote_plugin`, `features.skill_mcp_dependency_install` | `true`/`false` |
| codex | `check_for_update_on_startup`, `analytics.enabled` | `true`/`false` |
| codex | `history.persistence` | `"none"` or `"save-all"` |
| claude | `--tools <names>` | comma-separated names from `HarnessExtra.KnownBuiltInTools`; local: not `WebSearch`. Narrows the agent's built-ins to the kept set, its `AllowedTools` built-ins and these names |
| claude | `--disallowedTools WebSearch` | that value only, any mode |
| claude | `--disable-slash-commands` | no value, any mode; never a mode default (#467). Removes the skills list and every slash command (see below) |
| claude | `!--exclude-dynamic-system-prompt-sections` | the only removable default |
| claude | `MAX_MCP_OUTPUT_TOKENS=<n>` | integer 1000–100000 |
| claude | `CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=<n>` | `0` or `1` |

Not settable: `--allowedTools`, `--strict-mcp-config`, `features.multi_agent`,
`model_auto_compact_token_limit`, `project_doc_*`, and every row marked unchanged. A duplicate line is
refused. Validation runs against the agent's **resulting** provider and mode on every write, so a
switch that would leave a stored value outside the allowlist (to gemini, or to local with
`web_search = "live"`) is refused until the value is changed in the same request.

**Precedence.** An extra replaces the mode default for the same Codex key, Claude flag or env name;
otherwise it is added. The defaults emit no `--tools`. A `--tools` line is the explicit narrowing
described above, and it never drops a kept or `AllowedTools` built-in. The plan carries a note saying the
line narrows the agent, shown in the view and logged by provisioning and the agent. `--disable-slash-commands`
is added to the arguments after `--disallowedTools`, since no default emits it.

**`--disable-slash-commands`** (#467) is opt-in per agent. On the pinned CLI 2.1.280 it removes the
per-session skills list (about 5.7 KB in a local-model capture, more with plugin or managed skills), so
cold starts prefill less. It also disables every slash command: `system/init` reports no
`slash_commands` (58 without the flag), and a built-in such as `/context` answers "isn't available in
this environment", so `/run /compact` stops working on that agent. With skills disabled the CLI expands
the `Workflow` tool description from about 5.5 KB to about 22.9 KB, so pair the line with a `--tools`
line that leaves out `Workflow`. While the effective built-ins still include `Workflow` (no `--tools`
line, or `Workflow` named on it or in `AllowedTools`), the plan carries a note saying so. It is a note,
never a refusal.

**At start.** The agent re-runs the same validator. A stored value that no longer passes (for example a
newer image with a narrower allowlist) is skipped as a whole with one WARN, the agent starts on the mode
defaults, and the view shows `ignored` with the reason. Provisioning logs the same WARN once. If the
Claude CLI exits before its `system/init` while an extra is applied, the executor starts it once more on
the mode defaults alone and logs one ERROR naming `harnessExtra`; the reported sha changes with it, so
the view shows the agent as pending reprovision.

## `GET /api/agents/{name}/effective-harness`

Read-only, unauthenticated like `GET /api/agents/{name}/config`.

| field | meaning |
|---|---|
| `provider`, `mode` | `claude`/`codex`, `cloud`/`local` |
| `codex.configToml` | the exact bytes of the generated `codex-root.toml` |
| `codex.threadConfig` | the thread `config` entries, typed |
| `claude.args`, `claude.env` | the appended arguments and the child env; `ANTHROPIC_API_KEY` and `ANTHROPIC_AUTH_TOKEN` shown as `***` |
| `extra.state`, `extra.reason`, `extra.replaced` | `none`/`applied`/`ignored`, why ignored, defaults the extra replaced or removed |
| `extra.notes` | accepted lines to notice: a `--tools` line narrows the agent's built-ins |
| `planSha256` = `computedPlanSha256` | SHA-256 over the canonical JSON of the effective settings |
| `startedPlanSha256` | the sha the running agent reported on registration and every heartbeat; `null` = not reported |
| `pendingReprovision` | `true` when a started sha exists and differs from the computed one |

Unknown agent → 404; gemini → 404 `{"reason":"unsupported_provider"}`. The agent prints
`harness: mode=<mode> plan=<sha256> extra=<state>` once at startup (`HarnessPlan.StartupLine`).

## Agent side

`AgentHarness` (`src/Fleet.Agent/Services/`) builds the plan once at startup from the agent's own
generated config with the orchestrator's rules: mode from `Agent.AnthropicBaseUrl` (Claude) or
`Agent.CodexOssBaseUrl` (Codex), the context window from `CLAUDE_CODE_MAX_CONTEXT_TOKENS` in the
container env (Claude local) or `Agent.ContextWindow` (Codex local), and the bound `AllowedTools`.

| consumer | what it does with the plan |
|---|---|
| `ClaudeExecutor` | appends `ClaudeArgs` last in `BuildArgs`; sets `ClaudeEnv` on the claude child only (local mode first removes the OAuth token and thinking overrides, then today's local entries, then the defaults) |
| `CodexExecutor` | merges `CodexThreadConfig` into `thread/start` `config` after the hosted-provider keys and `model_context_window`, never overwriting a key already there |
| `entrypoint.sh` → `prepare config` (`CodexConfigToml`) | writes `/app/codex-root.toml` first into `~/.codex/config.toml`, then today's `[mcp_servers.*]` tables byte for byte; written even without `.mcp.json` |
| heartbeat and registration | `PlanSha256` on every message; absent for gemini |

Failure paths of that step: a missing, unreadable or directory `/app/codex-root.toml` prints
`WARN: codex-root.toml unavailable: <reason>` and the MCP tables are still written (the CLI uses its
built-in root defaults); a failure to build or write the file prints
`WARN: codex config.toml not written: <reason>`. Neither stops the container.
`tests/entrypoint-codex/run.sh` covers each case and parses every result with Python's `tomllib`;
`tests/entrypoint-prepare/run.sh` compares the file with what the script's former inline Node wrote.

## Dashboard

The agent config dialog is sectioned: General, Model & runtime, Instructions & projects, Tools & MCP,
Telegram and Advanced, each with today's "N customized" count; below 720 px the list becomes a tab row.
Every field keeps its component, hint and validation, and the save request is the one the unsectioned
dialog sent (`agentConfigSave.ts`, checked against a recorded fixture). Model & runtime shows the
read-only **Effective settings** from this endpoint (Codex root TOML and thread config, Claude arguments
and env with credentials masked, overrides marked, both shas and the pending-reprovision badge). Advanced
has the **Extra harness settings** textarea (Claude and Codex only); a refused save shows the line and
the reason. `harnessExtra` is sent only when the text was edited.

## Rollout and rollback

Order: (1) orchestrator — migration `AddAgentHarnessExtra`, API and validation, the endpoint,
`codex-root.toml`; (2) dashboard — sectioned dialog, effective-settings view and textarea; (3) agent
image — executors, `entrypoint.sh`, the started-plan report and the startup line. The agent-image
defaults apply only when containers are **recreated on the new image** (canary first, then the shared
tag); a restart on the old image changes nothing. Rollback is reverse order: recreate agents on the
previous image, revert the dashboard, revert the orchestrator; the nullable column stays unused.
