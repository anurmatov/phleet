# Projects and GitHub integrations

A project groups people’s goals, instructions, agents, repositories and memories. A trip plan or a household budget can have no repository at all. One agent can work on several projects, and one repository can belong to several projects. Workflows stay in the shared `fleet` Temporal namespace.

## Start from chat

Ask your lead agent in Web Chat.

> Create a project called shop. Assign agent1 without changing its other projects. Link example/shop if GitHub already grants access. If you need my help, send me a direct link.

The lead can look up existing connections, find the right repository and register it. If the app needs access, open the link in a signed-in owner browser. Check the project, repository and app. Follow the link to GitHub, grant access and return to Phleet. Select **Verify and notify agent**. Phleet verifies the installation and repository with GitHub before importing. **Decline** cancels the request.

Opening a link never approves anything. Requests expire after 30 minutes and disappear if the orchestrator restarts. Phleet attempts to notify the requesting agent through RabbitMQ. If the agent was offline, ask it to check the request status when it returns. Never paste a registration code or private key into chat.

## Manage a project

Open **Fleet → Projects**. Choose **New project**, enter a stable name and optionally add a description. Existing project contexts already appear here with their history.

| Tab | What you can do |
| --- | --- |
| Overview | Describe the goal for the dashboard. Archive or restore the project. |
| Agents | Assign or unassign one agent at a time. Other memberships are preserved. |
| Repositories | Link registered repositories, unlink them or import from GitHub. |
| Context | Write instructions for the agents, compare versions and roll back. |
| Memory | Browse project memories and open individual entries. |

Phleet saves project assignments and their [memory grants](agent-identity.md) in the same database transaction. Manual memory grants survive unassignment. [Reprovision agents](agents.md#creating-and-reprovisioning-agents) to apply context changes. Archiving retains the history and relationships, and removes that project from GitHub routing until restored.

## Connect GitHub

The first-run wizard and **Settings → Integrations** use the same GitHub.com setup. GitHub is optional. You can finish the wizard with only Web Chat and a provider.

1. Choose **Create an app**. Leave the organization blank for a personal app. Review the requested permissions and select **Prepare GitHub App**, then **Continue on GitHub**. GitHub lets you confirm the name. The [manifest registration flow](https://docs.github.com/en/apps/sharing-github-apps/registering-a-github-app-from-a-manifest) delivers the generated key to the orchestrator. Keep the original tab open.
2. If you already have an app, choose **Use existing app** instead. Enter its numeric App ID and select its RSA private key file in the owner dashboard. Phleet checks the credentials with GitHub before saving.
3. **Install on GitHub** and choose the repositories the app should see. Some organizations require administrator approval. Return to Phleet and select **Sync**. Registration alone does not give the app repository access.
4. Choose **Import from GitHub**. Select a project and check its members. The lead belongs to `fleet` by default. Choose **No project** to register a repository without granting access.

Phleet requests write access to repository contents, issues, pull requests and workflow files, plus read access to checks, commit statuses and Actions. When you reuse an app, Phleet limits agent tokens to those permissions, with workflow files only for opted-in agents, and read access to repository metadata. It respects narrower installation permissions. For example, an app with read-only access to contents cannot give an agent permission to push. Organization and repository administration permissions are excluded.

Workflow write access lets an agent push a branch that changes `.github/workflows/`. A pushed workflow change can run before anyone reviews it and can reach unprotected Actions secrets, so it is off for every agent by default. To allow it for one agent, the operator turns on **Allow GitHub workflow changes** in the agent's configuration (`allowWorkflowWrite` over REST). An agent can turn it off but never on. It applies on save, without a reprovision, and only for repositories the agent can already reach. The app must grant it too: an app created before Phleet requested this permission does not have it. To add it, set **Workflows** to **Read and write** in the app's settings on GitHub and accept the new permission on each installation. Update `fleet-secrets` along with the orchestrator before turning it on: an older `fleet-secrets` refuses the state that names an opted-in agent.

To create a repository, the lead can send an owner request with a link to GitHub’s new repository form. Check visibility and ownership before creating it.

### Local and remote dashboards

On the default local installation links point to `http://localhost:3700`. On a remote installation set `GitHub__DashboardOrigin=https://dashboard.example.test` in the deployment’s `.env` and recreate the orchestrator. Use the HTTPS origin the owner actually opens, without a path. An existing `SecretIntake__PublicOrigin` is the fallback for remote links. For a local dashboard on a custom port, set the loopback origin with that port.

The browser must be able to return to `/github-return.html` on that origin. No inbound GitHub webhook is required. Keep the return URL query out of reverse-proxy access logs. The bundled nginx disables access logging for this path. Registration state is single-use, bound to the initiating browser session and origin, and expires after 30 minutes. If registration fails after GitHub creates the app, generate a new key in GitHub’s app settings and use the existing-app option.

### Choose a repository connection

Open **Settings → Repositories → Import from GitHub**. Filter by installation, search by owner or repository name, and optionally select a project. Phleet [lists the repositories accessible to each installation](https://docs.github.com/en/rest/apps/installations#list-repositories-accessible-to-the-app-installation) and verifies the selection again before saving. The local alias and archive state survive reimport. **Change connection** selects another app that can see the same repository. You can still register repositories manually.

A lost installation or removed grant leaves the local record intact. An unsuccessful API check shows **Unverified**. For a renamed repository, import it again to update its name. If a different repository reuses a saved name, the picker shows **Name conflict** and blocks the import. Check the original repository’s identity and update its saved name before importing the replacement.

### Agent credentials and disconnecting

**An agent can use a connected repository when they share at least one active project.** If both belong to Shop and Support, removing the agent from Shop leaves access through Support. Removing the last shared project stops the next authenticated request, even with a cached token.

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="../.github/assets/phleet-github-access-dark.svg">
    <source media="(prefers-color-scheme: light)" srcset="../.github/assets/phleet-github-access-light.svg">
    <img src="../.github/assets/phleet-github-access-light.svg" alt="An agent can reach example/store through Shop or Support. Removing both assignments ends access." width="720">
  </picture>
</p>

1. Import a verified repository from GitHub. A manually registered name alone cannot grant access.
2. Open **Projects**, choose an active project, then link the repository under **Repositories** and assign the agent under **Agents**. Check the other members first. Every enabled member gets access to the active repositories in this project.
3. Try `gh issue list -R example/shop`. Phleet selects the repository’s app and installation. The installation’s grants and the [limits above](#connect-github) determine which operations are available.

Every provisioned agent receives a [GitHub placeholder](secret-placeholders.md#github-project-routing). A placeholder alone grants no access. Assignments, links and connection changes take effect without restarting agents. Reprovision separately for updated instructions. Manual memory grants and wildcard memory access never count as membership.

**Reconnect** verifies a replacement key for the same App ID. **Disconnect** stops access through that connection and removes its stored key. It leaves local projects, repository links and the GitHub App intact. Connecting that App ID again restores access through existing links. Review them before reconnecting.

Keys live in the owner-only `github-apps.env` beside the deployment’s `.env`. Protect both files and their backups. Phleet controls the credentials it issues. Independently supplied credentials, including mounted SSH keys, have their own access rules.

### Upgrading an existing fleet

[Reconnect GitHub and reprovision existing agents](upgrading/README.md#github-access-through-projects) once. Phleet ignores old GitHub Env Refs and single-app bindings. It never imports the previous keys automatically.

## Lead agent tools

New lead agents receive the following orchestrator tools. For an existing lead, add the needed grants in the agent editor and reprovision. Existing versioned role text is preserved on upgrade.

| Tool | Use |
| --- | --- |
| `list_projects` | Inspect memberships, descriptions and repository associations. |
| `manage_project` | Create, describe, archive, restore, assign, unassign, link or unlink. |
| `list_integrations` | Check configured GitHub Apps and installations. |
| `list_github_repositories` | Discover repositories for a particular App ID. |
| `import_github_repository` | Verify and register a repository by app, installation and repository IDs, optionally linking a project. |
| `request_integration` | Request an owner action for connect, access, create, reconnect or disconnect. |
| `get_integration_request_status` | Check a request issued by the same signed agent. |

Use `get_agent_config` to see whether an older agent needs reprovisioning. The lead can do the assignment and repository import itself. Use `request_integration` when GitHub needs the owner’s approval.

Treat tools that can change project assignments, links or verified repository connections as access administration. This includes `manage_project`, `update_agent_config` and `import_github_repository`. Give them only to agents you trust to grant repository access. An agent with repository discovery tools can see private repository metadata for the connected apps. Grant these tools only to trusted agents.
