using Fleet.Orchestrator.Data;
using Fleet.Shared;

namespace Fleet.Orchestrator.Services;

/// <summary>
/// Writes what <see cref="AgentFileRenderer"/> rendered into the agent's <c>.generated/</c>
/// directory, before the container is created. Decides nothing.
/// </summary>
internal sealed class AgentFileWriter(ILogger logger)
{
    /// <summary>
    /// Writes appsettings.json, .mcp.json, and settings.json into the agent's
    /// .generated/ workspace directory before the container is started.
    /// </summary>
    internal async Task WriteConfigFilesAsync(Agent agent, string baseDir, GeneratedFiles files)
    {
        var generatedDir = GeneratedDirectory(agent, baseDir);
        Directory.CreateDirectory(generatedDir);

        // The style file is written BEFORE settings.json, so "settings.json names a style that
        // exists on disk" is a fact about the order rather than a hope. GenerateSettingsJson
        // refuses the reference outright when the row is missing.
        await WriteOutputStyleFileAsync(agent, generatedDir, files.Style);

        await File.WriteAllTextAsync(RejectLink(Path.Combine(generatedDir, "appsettings.json")), files.Appsettings);
        await WriteOwnerOnlyAsync(RejectLink(Path.Combine(generatedDir, ".mcp.json")), files.McpJson);
        await File.WriteAllTextAsync(RejectLink(Path.Combine(generatedDir, "settings.json")), files.SettingsJson);

        if (files.CodexRootToml is not null)
            await File.WriteAllTextAsync(RejectLink(Path.Combine(generatedDir, HarnessDefaults.CodexRootTomlFileName)), files.CodexRootToml);

        logger.LogInformation(
            "Generated config files for '{Agent}' in {Dir}",
            agent.Name, generatedDir);
    }

    /// <summary>
    /// Writes <paramref name="text"/> to a file only its owner can read or write (0600), made so before
    /// a byte of it is written: <c>.mcp.json</c> can carry header values (#593) and the journal token.
    /// The owner is this process's user, which is the agent container's user (both run as root), and
    /// the file reaches the agent through a read-only bind mount.
    /// </summary>
    internal static async Task WriteOwnerOnlyAsync(string path, string text)
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            // UnixCreateMode applies only to a new file; an existing one keeps its mode unless changed first.
            if (File.Exists(path))
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        await using var stream = new FileStream(path, options);
        await using var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false));
        await writer.WriteAsync(text);
    }

    private async Task WriteOutputStyleFileAsync(Agent agent, string generatedDir, OutputStyle? style)
    {
        var dir = RejectLink(Path.Combine(generatedDir, "output-styles"));

        if (!AgentConfigFiles.HasStyleFile(agent) || style is null)
        {
            // A stale file from a previous provision would still be mounted and discoverable, so
            // clearing the style has to remove it rather than merely stop naming it.
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            return;
        }

        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(
            RejectLink(Path.Combine(dir, $"{style.Name}.md")), OutputStyleRenderer.ForStyleFile(style));

        logger.LogInformation(
            "Wrote output style '{Style}' for '{Agent}' to {Dir}", style.Name, agent.Name, dir);
    }

    /// <summary>
    /// Writes the rendered instruction files into the agent's .generated/roles/ workspace directory
    /// before the container is started.
    /// </summary>
    internal async Task WriteInstructionFilesAsync(Agent agent, string baseDir, GeneratedFiles files)
    {
        var rolesDir = RejectLink(Path.Combine(GeneratedDirectory(agent, baseDir), "roles"));

        if (files.Instructions is null)
        {
            if (Directory.Exists(rolesDir))
                RemoveStaleSubdirectories(rolesDir, new HashSet<string>(StringComparer.Ordinal), "instruction", agent.Name);
            return;
        }

        Directory.CreateDirectory(rolesDir);

        var activeDirs = files.Instructions
            .Select(i => i.Directory)
            .ToHashSet(StringComparer.Ordinal);
        RemoveStaleSubdirectories(rolesDir, activeDirs, "instruction", agent.Name);

        foreach (var instruction in files.Instructions)
        {
            var dir = RejectLink(Path.Combine(rolesDir, instruction.Directory));
            Directory.CreateDirectory(dir);

            await File.WriteAllTextAsync(RejectLink(Path.Combine(dir, "system.md")), instruction.Content);
        }

        logger.LogInformation(
            "Generated instruction files for '{Agent}' in {Dir} ({Count} instruction(s))",
            agent.Name, rolesDir, agent.Instructions.Count);
    }

    /// <summary>
    /// Writes <c>projects/{name}/context.md</c> for every assignment into the agent's
    /// <c>.generated/projects/</c> directory before the container is started.
    /// </summary>
    internal async Task WriteProjectContextFilesAsync(Agent agent, string baseDir, ProjectContextPlan plan)
    {
        var projectsDir = RejectLink(Path.Combine(GeneratedDirectory(agent, baseDir), "projects"));
        Directory.CreateDirectory(projectsDir);

        var activeDirs = plan.Assignments
            .Select(a => a.ProjectName)
            .ToHashSet(StringComparer.Ordinal);
        RemoveStaleSubdirectories(projectsDir, activeDirs, "project", agent.Name);

        // A full.md is left over from a card-mode provision before cards were removed (#346). Nothing
        // reads it any more; delete every one so a formerly-card agent ends up identical to any other.
        foreach (var dir in Directory.EnumerateDirectories(projectsDir))
        {
            var fullMd = Path.Combine(dir, "full.md");
            if (File.Exists(fullMd))
            {
                File.Delete(fullMd);
                logger.LogInformation(
                    "Removed stale full.md for project '{Project}' of '{Agent}'", Path.GetFileName(dir), agent.Name);
            }
        }

        if (plan.Assignments.Count == 0)
        {
            logger.LogInformation("No projects configured for '{Agent}' — skipping project context file generation", agent.Name);
            return;
        }

        foreach (var assignment in plan.Assignments)
        {
            var dir = RejectLink(Path.Combine(projectsDir, assignment.ProjectName));
            Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(RejectLink(Path.Combine(dir, "context.md")), assignment.ContextMd);
        }

        logger.LogInformation(
            "Generated project context files for '{Agent}' in {Dir} ({Count} project(s))",
            agent.Name, projectsDir, plan.Assignments.Count);
    }

    private void RemoveStaleSubdirectories(string parentDir, HashSet<string> activeDirs, string kind, string agentName)
    {
        // Include dangling links and reject them before deleting any stale directories.
        var dirs = Directory.EnumerateFileSystemEntries(parentDir).Select(RejectLink).Where(Directory.Exists).ToArray();
        foreach (var dir in dirs)
        {
            var name = Path.GetFileName(dir);
            if (activeDirs.Contains(name))
                continue;

            Directory.Delete(dir, recursive: true);
            logger.LogInformation(
                "Removed unassigned {Kind} directory '{Name}' for '{Agent}'", kind, name, agentName);
        }
    }

    private static string GeneratedDirectory(Agent agent, string baseDir)
    {
        var workspace = RejectLink(Path.Combine(baseDir, "workspaces", agent.ContainerName));
        return RejectLink(Path.Combine(workspace, ".generated"));
    }

    private static string RejectLink(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException($"Generated workspace path '{path}' must not be a symbolic link or reparse point.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        return path;
    }
}
