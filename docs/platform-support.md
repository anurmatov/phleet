# Platform support

## Host platforms

The standalone `phleet` CLI binary is built for `linux/amd64`, `linux/arm64`, `darwin/arm64`, `darwin/amd64`, and `windows/amd64` on every release. Container images publish multi-arch (`linux/amd64` and `linux/arm64`) manifests.

| Platform | Status | Notes |
|----------|--------|-------|
| macOS (Apple silicon) | ✅ Supported | Tested end-to-end with Docker Desktop / OrbStack / Colima |
| Linux (x86-64 & arm64) | ✅ Supported | Production deployments run on Linux; supports both rootful and rootless Docker |
| Windows | ⚠️ Experimental | Docker Desktop + WSL2 is the intended path; Windows `phleet.exe` ships on GitHub Releases, end-to-end unverified |

## AI providers

See the [Providers overview](providers/README.md) for authentication, session handling, and billing safeguards.

| Provider | Status | Details |
|----------|--------|---------|
| Claude (`claude`) | ✅ Supported | Persistent `claude -p`, subscription OAuth via `phleet auth claude` + 30-minute auto-refresh |
| Codex (`codex`) | ✅ Supported | Persistent `codex app-server` (JSON-RPC 2.0), OAuth via `phleet auth codex` + 30-minute auto-refresh |
| Antigravity (`gemini`) | ✅ Supported | Persistent `agy acp` (Google AI subscription via ACP), OAuth via `phleet auth gemini` + 30-minute auto-refresh ([details](providers/gemini.md)) |
| Local models (Ollama / LM Studio) | ✅ Supported | Run through Claude or Codex by setting **Runs on → Local server** per agent ([details](providers/local-models.md)) |
| Z.ai GLM Coding Plan (`zai/`) | ✅ Supported | Subscriber-only plan routed through Codex via a loopback forwarder inside the agent ([details](providers/codex-hosted-models.md)) |

If you run Phleet on Windows, arm64 Linux, or with a specific local model server and hit something broken — PRs and issue reports are very welcome. Small fixes and *"it works on my box"* confirmations are just as valuable as new features here.
