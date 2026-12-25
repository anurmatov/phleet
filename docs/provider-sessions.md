# Provider Sessions and Reprovision

## Provider sessions

Claude, Codex, and Gemini agents keep their provider session across process and container restarts. `ProviderSessionFile` (`src/Fleet.Agent/Services/`) owns `<WorkDir>/.fleet/session.json` (`Fleet.Shared.AgentSessionFile.RelativePath`): provider, session/thread ID, `runsOn` (`cloud`, Claude `local`, or the Codex model provider ID), and the SHA-256 hash of the exact instructions the session began with. It is written atomically by rename once the session ID is known.

### Start rule

A provider process resumes the saved session only when `provider`, `runsOn`, and the instructions hash all match what this start uses. Anything else (missing/unreadable file, changed provider, changed instructions, different model host) starts a new session and replaces the file once the new ID is known.

- This hash check is required: resumed Claude sessions ignore new system prompts, and resumed Codex threads keep old instructions alongside new ones.
- A failed resume removes the file and falls back to a new session inside the same start.
- `/reset` and `/stop` (`IAgentExecutor.StopProcessAsync`) remove the file. A credential refresh (`TryStopProcessAsync`) restarts the process and keeps the session.
- Gemini saves a new session's file only with its first prompt. Startup warmup (`IAgentExecutor.WarmupAsync`, #851) opens a session without one. A session that was only warmed is never resumed, after a failed configuration, a credential refresh or a container restart alike. The next start opens a new session, and its first turn still includes `PromptAssembler.NewSessionLine`.
- Codex threads use `ephemeral: false`; `thread/resume` sends the full `CodexExecutor.BuildThreadParams` (model, model provider, hosted/local config overrides, harness config, cwd, approval policy, sandbox, base instructions) because the hosted forwarder address/token change on each start. Replaced threads are deleted best-effort (`thread/delete`).
- Because the provider session holds conversation state (`IAgentExecutor.KeepsConversation == true`), `PromptAssembler` does not inject `[Recent conversation]` / `[Recent group conversation]` blocks for Claude, Codex, or Gemini. The first turn of a new session includes `PromptAssembler.NewSessionLine`; resumed sessions get nothing.
- In-memory chat buffers (`GroupChatBuffer`, 50 messages/chat) handle unread tracking and check-ins only — never persisted to `.fleet/chat-history.json` (any legacy file is deleted at startup), and tool calls are never stored in chat buffers.

**MUST NOT:** resume on any condition weaker than the start rule; retry a failed resume or keep its file; log or store raw instructions (hash only); inject history blocks into Claude/Codex/Gemini prompts; write chat buffers to disk; store tool calls in chat buffers.

> A restart preserves a broken or over-context session as-is. Use `/reset` or reprovision with `session=fresh` to clear it.

## Reprovision and session choice

Reprovision keeps the agent's workspace and `.fleet/session.json` by default (`session=auto`). Callers may pass `session=fresh` on `POST /api/agents/{name}/reprovision`, `POST /api/agents/reprovision-running` (JSON body `{"session":"fresh"}` or `?session=fresh`), or the `reprovision_agent` MCP tool. Any other value returns 400 and changes nothing.

- `fresh` makes `ContainerProvisioningService.ReprovisionAsync` remove the session file (`SessionFileRemoval` across host paths for `/workspace`, `/root/.claude`, `/root/.codex`, `/root/.gemini`) **after** removing the old container and **before** creating the new one.
- Missing file = success. If removal fails, reprovision fails with `session_file_not_removed` and starts no new container.
- Creating a new agent (`POST /api/agents` / `create_agent`) also clears any inherited session file (`AgentCreator.DescribeInheritedSessionFaultAsync`, failing with 500 if removal fails) so a recreated container name never resumes a deleted agent's conversation.

**MUST NOT:** persist the `session` choice (per-request only); remove the session file while a container for that agent still exists; remove it on restart, deprovision, provision, or delete.
