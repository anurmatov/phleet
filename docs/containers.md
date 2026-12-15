# Manage containers

Open **Fleet → Containers** in the web dashboard to check services, follow logs and restart a specific container. Sign in as the owner on an installation with authentication configured. Open mode, app credentials and service credentials cannot use the container management API.

## Find a problem

1. Filter by **Unhealthy** to see containers whose Docker health checks are failing. A **Running** container without a health check may still have an application problem. The **Agents** page reports agent heartbeats and tasks separately.
2. Search by container name or image, or select a group. The summary always covers the installation, even when the list is filtered.
3. Open **Logs** to read the last 200 lines and follow output. Search the text, filter by level, pause or disable auto-scroll. The viewer keeps up to 2,000 recent entries. Reopen it after a restart or disconnection.

The orchestrator filters recognized credentials, key material and values from sensitive environment variables, including custom Env Refs and secret bindings. Routine status messages, workflow IDs and commit hashes remain searchable. Logs may still contain private messages or other application data. Treat them as private. Docker must support reading logs for the container.

## Read resource usage

The page refreshes every ten seconds while visible. **Refresh** requests a new sample immediately.

- CPU is measured between samples. One fully used core is 100%, so totals can exceed 100%. The first reading after startup or a counter reset needs another sample.
- Memory excludes inactive file cache when Docker reports it. Totals cover the running containers that supplied each metric. The counts under CPU and memory show how many contributed.
- A dash means unavailable. Restart counts come from Docker for the current containers. They are not a history of dashboard actions.
- Setup jobs can exit normally after initialization. They appear separately from stopped services.

## Start, stop or restart

Choose an action on a row and confirm it. Stopping or restarting a container interrupts work. Changing a broker or database can also interrupt other services. If a container has been replaced, refresh and check the new row before acting.

The dashboard, orchestrator, orchestrator database and setup jobs are read only here. Use the [CLI](cli.md) on the host if the dashboard or sign-in is unavailable. Restarting uses the same container and configuration. Use **Reprovision** on the Agents page for saved agent configuration changes, or [manage profiles](setup.md#4-managing-the-stack-and-optional-profiles) with the CLI.

## Which containers appear?

The orchestrator uses its [existing Docker socket](architecture.md#host-access-docker-socket). The browser has no direct Docker access. The inventory discovers running and stopped services by Compose project label. It checks the service, working directory and configuration file labels and excludes one-off containers. The service label determines the group and which controls are available, even when Compose generates the container name. For agents, it checks the stored agent record and the workspace and generated configuration mounts under the installation directory.

If a container is missing, check the installation directory, Compose project and provisioned mounts. A matching name alone is insufficient. Actions and logs recheck ownership and use the full container ID. Agent actions go through the existing agent lifecycle checks.
