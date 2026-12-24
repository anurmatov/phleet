# Contributing to Phleet

Thank you for your interest in contributing to Phleet!

## Getting Started

1. Fork the repository and clone your fork.
2. Run `go run ./cli/cmd/phleet init --build --source . --dir ./fleet` to build and start a local stack from the checkout. Its generated Compose file, `.env`, credentials, and other state stay in the gitignored `./fleet/` directory. See the [CLI reference](docs/cli.md).
3. Build the solution: `dotnet build`
4. Run tests: `dotnet test`

## Development Workflow

1. Create a branch from `main` for your change:
   ```bash
   git checkout -b feat/your-feature-name
   ```
2. Make your changes.
3. Ensure all tests pass: `dotnet test`
4. Commit with a clear message following [Conventional Commits](https://www.conventionalcommits.org/):
   - `feat:` — new feature
   - `fix:` — bug fix
   - `refactor:` — code restructuring without behavior change
   - `docs:` — documentation only
   - `test:` — tests only
   - `chore:` — maintenance (deps, config, etc.)
5. Open a pull request against `main`.

## Code Style

- .NET 10 / C# latest features
- File-scoped namespaces
- `required` keyword for mandatory config properties
- `IAsyncEnumerable` for streaming responses
- Microsoft.Extensions.Hosting for service lifecycle
- Options pattern for configuration (no magic strings)
- React + TypeScript + Vite + Tailwind for the dashboard

## Project Structure

| Path | Description |
|------|-------------|
| `src/Fleet.Agent/` | Core agent process |
| `src/Fleet.Orchestrator/` | Agent registry + lifecycle manager |
| `src/Fleet.Temporal/` | Temporal workflow engine bridge |
| `src/Fleet.Consultation/` | RabbitMQ inter-agent relay |
| `src/Fleet.Memory/` | Semantic memory MCP server |
| `src/Fleet.Contracts/` | What services send each other: message records, broker names, token format. No dependencies |
| `src/Fleet.Shared/` | Rules several services apply the same way (models, harness, sign-in names). No dependencies |
| `src/Fleet.Shared.Telegram/` | Telegram formatters, for the agent and fleet-telegram |
| `src/Fleet.Shared.Messaging/` | RabbitMQ connection helper and the peer-config client |
| `src/fleet-dashboard/` | React SPA |
| `tests/` | Unit and integration tests |

## Reporting Issues

Please open a GitHub issue with:
- A clear description of the problem or feature request
- Steps to reproduce (for bugs)
- Expected vs actual behavior

## License

By contributing, you agree that your contributions will be licensed under the [MIT License](LICENSE).
