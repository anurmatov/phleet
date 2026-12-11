using Fleet.Orchestrator.Data;
using Fleet.Shared;

namespace Fleet.Orchestrator.Services;

/// <summary>
/// Writes what <see cref="AgentFileRenderer"/> rendered into the agent's <c>.generated/</c>
/// directory, and the protected Telegram media anchor outside it (#648), before the container is
/// created. Decides nothing but whether that anchor's boundary holds.
/// </summary>
internal sealed class AgentFileWriter(ILogger logger)
{
    /// <summary>
    /// Writes appsettings.json, .mcp.json, and settings.json into the agent's
    /// .generated/ workspace directory before the container is started.
    /// </summary>
    internal async Task WriteConfigFilesAsync(Agent agent, string baseDir, GeneratedFiles files)
    {
        var generatedDir = Path.Combine(baseDir, "workspaces", agent.ContainerName, ".generated");
        Directory.CreateDirectory(generatedDir);

        // The style file is written BEFORE settings.json, so "settings.json names a style that
        // exists on disk" is a fact about the order rather than a hope. GenerateSettingsJson
        // refuses the reference outright when the row is missing.
        await WriteOutputStyleFileAsync(agent, generatedDir, files.Style);

        // Owner-only like .mcp.json: appsettings.json carries the agent's media bearer (#648).
        await WriteOwnerOnlyAsync(Path.Combine(generatedDir, "appsettings.json"), files.Appsettings);
        await WriteOwnerOnlyAsync(Path.Combine(generatedDir, ".mcp.json"), files.McpJson);
        await File.WriteAllTextAsync(Path.Combine(generatedDir, "settings.json"),    files.SettingsJson);

        if (files.CodexRootToml is not null)
            await File.WriteAllTextAsync(Path.Combine(generatedDir, HarnessDefaults.CodexRootTomlFileName), files.CodexRootToml);

        logger.LogInformation(
            "Generated config files for '{Agent}' in {Dir}",
            agent.Name, generatedDir);
    }

    /// <summary>
    /// Writes <paramref name="text"/> to a file only its owner can read or write (0600):
    /// <c>.mcp.json</c> can carry header values (#593) and the journal token, and
    /// <c>appsettings.json</c> the media bearer (#648). The text goes into a NEW file created 0600
    /// beside the target, which is then renamed over it, so a reader that still holds an older file
    /// open (made 0644 by an earlier version) keeps reading that old file and never the new content.
    /// Files are written before the container that binds them is created, so it binds the new one.
    /// The owner is this process's user, which is the agent container's user (both run as root), and
    /// the file reaches the agent through a read-only bind mount.
    /// </summary>
    internal static async Task WriteOwnerOnlyAsync(string path, string text)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!,
            "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N"));
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            await using (var stream = new FileStream(temporary, options))
            await using (var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false)))
                await writer.WriteAsync(text);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // ── the protected media anchor (#648) ────────────────────────────────────

    private const UnixFileMode OwnerOnlyDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary><c>&lt;baseDir&gt;/protected-agent-config/&lt;container&gt;</c>: operator-owned, outside every workspace.</summary>
    internal static string ProtectedConfigDir(string baseDir, string containerName) =>
        Path.Combine(baseDir, ContainerSpecBuilder.ProtectedConfigDirectory, containerName);

    /// <summary>The host file bound read-only at <see cref="ContainerSpecBuilder.TelegramMediaOriginContainerPath"/>.</summary>
    internal static string TelegramMediaOriginPath(string baseDir, string containerName) =>
        Path.Combine(ProtectedConfigDir(baseDir, containerName), ContainerSpecBuilder.TelegramMediaOriginFileName);

    /// <summary>
    /// Why the protected anchor cannot be established for this container, or null. Reads only; a
    /// provision runs it before anything is written, and again just before the anchor is.
    /// </summary>
    /// <param name="otherBinds">Every other bind of the container, expanded (host paths absolute).</param>
    /// <remarks>
    /// The anchor is the agent's only trusted source for the media origin, so nothing the agent can
    /// write may reach it, and nothing may hide it: the protected path must not resolve through a
    /// symlink below the base directory; no other bind's source, as written or with its links
    /// followed, may contain or lie inside the protected directory, whatever its mode; and no bind
    /// target may be, contain or lie inside <see cref="ContainerSpecBuilder.TelegramMediaOriginContainerPath"/>.
    /// A bind this cannot read is a conflict. Any conflict leaves media unconfigured, never refuses.
    /// </remarks>
    internal static string? DescribeTelegramMediaAnchorConflict(string baseDir, string containerName, IEnumerable<string> otherBinds)
    {
        if (containerName is "" or "." or ".." || containerName.IndexOfAny(['/', '\\', '\0', ':']) >= 0)
            return "container_name_unusable";

        var protectedDir = Path.GetFullPath(ProtectedConfigDir(baseDir, containerName));
        var realBase = RealPath(baseDir);
        var realDir = RealPath(protectedDir);
        var realFile = RealPath(TelegramMediaOriginPath(baseDir, containerName));
        if (realBase is null || realDir is null || realFile is null)
            return "protected_path_unresolvable";
        if (realFile != Path.Combine(realBase, ContainerSpecBuilder.ProtectedConfigDirectory, containerName, ContainerSpecBuilder.TelegramMediaOriginFileName))
            return "protected_path_symlink";

        foreach (var bind in otherBinds)
        {
            var parts = bind.Split(':');
            if (parts.Length is < 2 or > 3 || !parts[0].StartsWith('/') || !parts[1].StartsWith('/'))
                return "bind_unreadable";
            if (Overlaps(Path.GetFullPath(parts[1]), ContainerSpecBuilder.TelegramMediaOriginContainerPath))
                return "bind_target_shadows_anchor";
            if (Overlaps(Path.GetFullPath(parts[0]), protectedDir)
                || RealPath(parts[0]) is not { } realSource || Overlaps(realSource, realDir))
                return "bind_source_overlaps_protected_directory";
        }
        return null;
    }

    /// <summary>
    /// Writes the approved URL to the protected anchor before the container is created: both
    /// directories owner-only, the file 0600, UTF-8 with no BOM and no trailing newline. The boundary
    /// is checked again first, so a link placed since the preflight is not followed. Returns why it
    /// could not be written, or null; the caller then provisions without media.
    /// </summary>
    internal async Task<string?> WriteTelegramMediaOriginAsync(
        Agent agent, string baseDir, IReadOnlyList<string> otherBinds, string url)
    {
        if (DescribeTelegramMediaAnchorConflict(baseDir, agent.ContainerName, otherBinds) is { } before)
            return before;
        try
        {
            CreateOwnerOnlyDirectory(Path.Combine(baseDir, ContainerSpecBuilder.ProtectedConfigDirectory));
            CreateOwnerOnlyDirectory(ProtectedConfigDir(baseDir, agent.ContainerName));
            if (DescribeTelegramMediaAnchorConflict(baseDir, agent.ContainerName, otherBinds) is { } after)
                return after;
            await WriteOwnerOnlyAsync(TelegramMediaOriginPath(baseDir, agent.ContainerName), url);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "protected_anchor_unwritable";
        }

        logger.LogInformation("Wrote the protected Telegram media origin for '{Agent}'", agent.Name);
        return null;
    }

    private static void CreateOwnerOnlyDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
            return;
        }
        // The mode applies only to a new directory; an existing one is made owner-only too.
        Directory.CreateDirectory(path, OwnerOnlyDirectory);
        File.SetUnixFileMode(path, OwnerOnlyDirectory);
    }

    /// <summary>Whether one absolute path is, contains or lies inside the other.</summary>
    private static bool Overlaps(string a, string b)
    {
        a = Trimmed(a);
        b = Trimmed(b);
        return a == b || a == "/" || b == "/"
            || a.StartsWith(b + "/", StringComparison.Ordinal)
            || b.StartsWith(a + "/", StringComparison.Ordinal);

        static string Trimmed(string path)
        {
            var trimmed = path.TrimEnd('/');
            return trimmed.Length == 0 ? "/" : trimmed;
        }
    }

    /// <summary>
    /// <paramref name="path"/> with every symlink in it followed, as far as it exists; what does not
    /// exist is kept as written. Null for a relative path, an unreadable component or a link loop.
    /// </summary>
    internal static string? RealPath(string path)
    {
        if (!path.StartsWith('/')) return null;
        var pending = new Stack<string>();
        Push(pending, path);
        var current = "/";
        var links = 0;
        while (pending.Count > 0)
        {
            var part = pending.Pop();
            if (part == ".") continue;
            if (part == "..")
            {
                current = Path.GetDirectoryName(current) ?? "/";
                continue;
            }

            var next = current == "/" ? "/" + part : current + "/" + part;
            string? target;
            try
            {
                target = new FileInfo(next).LinkTarget;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                target = null; // nothing exists from here on; the rest stays as written
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }

            if (target is null)
            {
                current = next;
                continue;
            }
            if (++links > 40) return null;
            if (target.StartsWith('/')) current = "/";
            Push(pending, target);
        }
        return current;

        static void Push(Stack<string> stack, string path)
        {
            var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (var i = parts.Length - 1; i >= 0; i--) stack.Push(parts[i]);
        }
    }

    private async Task WriteOutputStyleFileAsync(Agent agent, string generatedDir, OutputStyle? style)
    {
        var dir = Path.Combine(generatedDir, "output-styles");

        if (!AgentConfigFiles.HasStyleFile(agent) || style is null)
        {
            // A stale file from a previous provision would still be mounted and discoverable, so
            // clearing the style has to remove it rather than merely stop naming it.
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            return;
        }

        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(
            Path.Combine(dir, $"{style.Name}.md"), OutputStyleRenderer.ForStyleFile(style));

        logger.LogInformation(
            "Wrote output style '{Style}' for '{Agent}' to {Dir}", style.Name, agent.Name, dir);
    }

    /// <summary>
    /// Writes the rendered instruction files into the agent's .generated/roles/ workspace directory
    /// before the container is started.
    /// </summary>
    internal async Task WriteInstructionFilesAsync(Agent agent, string baseDir, GeneratedFiles files)
    {
        if (files.Instructions is null)
            return;

        var rolesDir = Path.Combine(baseDir, "workspaces", agent.ContainerName, ".generated", "roles");

        foreach (var instruction in files.Instructions)
        {
            var dir = Path.Combine(rolesDir, instruction.Directory);
            Directory.CreateDirectory(dir);

            await File.WriteAllTextAsync(Path.Combine(dir, "system.md"), instruction.Content);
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
        var projectsDir = Path.Combine(baseDir, "workspaces", agent.ContainerName, ".generated", "projects");
        Directory.CreateDirectory(projectsDir);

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

        if (agent.Projects.Count == 0)
        {
            logger.LogInformation("No projects configured for '{Agent}' — skipping project context file generation", agent.Name);
            return;
        }

        foreach (var assignment in plan.Assignments)
        {
            var dir = Path.Combine(projectsDir, assignment.ProjectName);
            Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(Path.Combine(dir, "context.md"), assignment.ContextMd);
        }

        logger.LogInformation(
            "Generated project context files for '{Agent}' in {Dir} ({Count} project(s))",
            agent.Name, projectsDir, agent.Projects.Count);
    }
}
