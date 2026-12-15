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

Phleet saves project assignments and their [memory grants](agent-identity.md) in the same database transaction. Manual memory grants survive unassignment. [Reprovision agents](agents.md#creating-and-reprovisioning-agents) to apply context changes. Archiving retains the history and relationships. It does not revoke credentials.

## Connect GitHub

The first-run wizard and **Settings → Integrations** use the same GitHub.com setup. GitHub is optional. You can finish the wizard with only Web Chat and a provider.

1. Choose **Create an app**. Leave the organization blank for a personal app. Review the requested permissions and select **Prepare GitHub App**, then **Continue on GitHub**. GitHub lets you confirm the name. The [manifest registration flow](https://docs.github.com/en/apps/sharing-github-apps/registering-a-github-app-from-a-manifest) delivers the generated key to the orchestrator. Keep the original tab open.
2. If you already have an app, choose **Use existing app** instead. Enter its numeric App ID and select its RSA private key file in the owner dashboard. Phleet checks the credentials with GitHub before saving.
3. **Install on GitHub** and choose the repositories the app should see. Some organizations require administrator approval. Return to Phleet and select **Sync**. Registration alone does not give the app repository access.
4. To use this app with the lead agent during first-run setup, select **Use for agents** and confirm. You can also import repositories without selecting an agent default.

The generated private app requests write access to contents, issues and pull requests and read access to checks, statuses and Actions. It does not request repository administration access. A lead already authorized to create repositories can do so with its GitHub tools. Otherwise it can send a request with a link to GitHub’s new repository form. Check visibility and ownership there before creating it.

### Local and remote dashboards

On the default local installation links point to `http://localhost:3700`. On a remote installation set `GitHub__DashboardOrigin=https://dashboard.example.test` in the deployment’s `.env` and recreate the orchestrator. Use the HTTPS origin the owner actually opens, without a path. An existing `SecretIntake__PublicOrigin` is the fallback for remote links. For a local dashboard on a custom port, set the loopback origin with that port.

The browser must be able to return to `/github-return.html` on that origin. No inbound GitHub webhook is required. Keep the return URL query out of reverse-proxy access logs. The bundled nginx disables access logging for this path. Registration state is single-use, bound to the initiating browser session and origin, and expires after 30 minutes. If registration fails after GitHub creates the app, generate a new key in GitHub’s app settings and use the existing-app option.

### Choose a repository connection

Open **Settings → Repositories → Import from GitHub**. Filter by installation, search by owner or repository name, and optionally select a project. Phleet [lists the repositories accessible to each installation](https://docs.github.com/en/rest/apps/installations#list-repositories-accessible-to-the-app-installation) and verifies the selection again before saving. The local alias and archive state survive reimport. **Change connection** selects another app that can see the same repository. You can still register repositories manually.

A lost installation or removed grant leaves the local record intact. An unsuccessful API check shows **Unverified**. For a renamed repository, import it again to update its name. If a different repository reuses a saved name, the picker shows **Name conflict** and blocks the import. Check the original repository’s identity and update its saved name before importing the replacement.

### Agent credentials and disconnecting

A project's repository links describe its resources. They grant no GitHub permissions. The app chosen for a repository is used for discovery and verification. An agent’s `git` and `gh` commands keep using the credentials provisioned for that agent, including the existing account routing. Selecting another connection on a repository does not change an agent’s credentials.

Additional app keys live in the owner-only `github-apps.env` beside the deployment’s `.env`. Protect both files and their backups. The agent default uses the existing `GITHUB_APP_ID` and `GITHUB_APP_PEM` settings. New defaults selected here require explicit Env Refs. The wizard includes them when launching the lead with a default configured. For existing agents add the references and reprovision. Use a [GitHub App secret binding](secret-placeholders.md#github-app) to keep the private key outside agent containers. Older installations retain their existing credential delivery behavior.

**Reconnect** verifies a new key for the same App ID before replacing the saved one. **Disconnect** removes Phleet’s stored connection and leaves projects, repositories and the GitHub App intact. To change the agent default, disconnect the current default before activating another. Reprovision running agents and revoke obsolete keys or uninstall the app on GitHub when retiring access.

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

The existing project context and repository tools remain available. An agent with repository discovery tools can see private repository metadata for the connected apps. Grant these tools only to trusted agents.
