using System.Text;
using Fleet.Agent.Configuration;
using Fleet.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Fleet.Agent.Services;

/// <summary>
/// Shared service that builds the system prompt from role files and project contexts.
/// Shared by the executors; project file references require a known file-read capability.
/// </summary>
public sealed class PromptBuilder(
    IOptions<AgentOptions> config, ILogger<PromptBuilder> logger, IOptions<TelegramOptions>? telegram = null,
    AgentHarness? harness = null, SkillsHolder? skills = null, UserDirectory? users = null,
    AgentAvatar? avatar = null)
{
    private readonly AgentOptions _config = config.Value;

    /// <summary>The <c>roles/</c> directory name the base instruction is written to.</summary>
    internal const string BaseDirectoryName = "_base";

    /// <summary>
    /// Combined UTF-8 byte ceiling for inlining multiple project contexts directly into the system
    /// prompt. Multi-project agents with file-read tools whose assigned contexts exceed this get a
    /// compact index pointing to each mounted <c>context.md</c> instead.
    /// </summary>
    internal const int InlineProjectContextsMaxBytes = 8_192;

    /// <summary>
    /// Root the generated <c>roles/</c> and <c>projects/</c> trees are read from. Overridable for
    /// tests only — production always reads the files the orchestrator wrote beside the binary.
    /// </summary>
    internal string ContentRoot { get; init; } = AppContext.BaseDirectory;

    public string BuildSystemPrompt() => BuildSystemPrompt(out _);

    internal string BuildSystemPrompt(out string resumeInstructions)
    {
        var sb = new StringBuilder();

        // Every assigned instruction, in order. Before #309 this was two fixed paths, so an
        // operator could assign a review checklist or a chat-restraint rule, see it reported as
        // assigned by the config API and the dashboard, and the agent would never have read it.
        foreach (var directory in InstructionDirectories())
        {
            var path = Path.Combine(ContentRoot, "roles", directory, "system.md");
            if (File.Exists(path))
            {
                sb.AppendLine(File.ReadAllText(path));
                sb.AppendLine();
            }
            else
            {
                // The orchestrator writes a file for every name it puts in InstructionOrder, so a
                // miss means generation failed for that one. Silence here is what #309 is about.
                logger.LogWarning(
                    "[PromptBuilder] Assigned instruction '{Instruction}' has no system.md at {Path} "
                    + "— it is NOT in the assembled prompt", directory, path);
            }
        }

        // Load project contexts. Inline when there is only one project, the combined size fits
        // comfortably in the prompt, or the agent cannot read files on demand; otherwise emit a
        // compact index pointing to each mounted context.md so multi-project agents do not carry
        // tens of kilobytes of unrelated project dumps on every turn.
        var projectFiles = new List<(string Name, string Path, string Content, int Bytes)>();
        foreach (var project in _config.Projects)
        {
            var projectPath = Path.Combine(ContentRoot, "projects", project, "context.md");
            if (!File.Exists(projectPath))
                continue;
            var content = File.ReadAllText(projectPath);
            projectFiles.Add((project, projectPath, content, Encoding.UTF8.GetByteCount(content)));
        }

        if (projectFiles.Count > 0)
        {
            var totalBytes = projectFiles.Sum(p => p.Bytes);
            var inlineAll = projectFiles.Count == 1
                || totalBytes <= InlineProjectContextsMaxBytes
                || !CanReadProjectFiles();

            if (inlineAll)
            {
                foreach (var (name, _, content, _) in projectFiles)
                {
                    sb.AppendLine($"## Project Context: {name}");
                    sb.AppendLine();
                    sb.AppendLine(content);
                    sb.AppendLine();
                }
            }
            else
            {
                sb.AppendLine("## Assigned Projects");
                sb.AppendLine();
                sb.AppendLine("Each assigned project's context is mounted read-only below. Read the relevant file before acting on a project (do not guess host IPs, deploy rules, or invariants):");
                sb.AppendLine();
                foreach (var (name, path, content, _) in projectFiles)
                {
                    var summary = ExtractSummaryLine(name, content);
                    sb.AppendLine(string.IsNullOrEmpty(summary)
                        ? $"- `{name}` -> `{path}`"
                        : $"- `{name}` — {summary} -> `{path}`");
                }
                sb.AppendLine();
            }
        }

        if (users?.PromptSection() is { Length: > 0 } people)
            sb.AppendLine(people);

        // Inject memory instructions based on agent's tool access
        var hasMemoryStore = _config.AllowedTools.Any(t =>
            t.EndsWith("__memory_store", StringComparison.Ordinal) || t == "memory_store");
        var hasAnyMemoryTools = _config.AllowedTools.Any(t =>
            t.Contains("__memory_", StringComparison.Ordinal) || t.StartsWith("memory_", StringComparison.Ordinal));

        if (hasMemoryStore)
        {
            // Full memory access (co-CTO / memory gatekeeper)
            sb.AppendLine("## Memory Scoping");
            sb.AppendLine();
            if (_config.Projects.Count == 1)
            {
                sb.AppendLine($"Your project is **{_config.Projects[0]}**.");
                sb.AppendLine($"- When calling `memory_search` or `memory_list`, set `project` to `{_config.Projects[0]}` unless explicitly asked to search across all projects.");
            }
            else if (_config.Projects.Count > 1)
            {
                sb.AppendLine($"Your projects are **{string.Join(", ", _config.Projects)}**.");
                sb.AppendLine($"- When calling `memory_search` or `memory_list`, do not auto-scope to a single project — search across all projects unless the task specifies otherwise.");
            }
            sb.AppendLine($"- When calling `memory_store`, set `agent` to `{_config.Name}`.");
            sb.AppendLine($"- When calling `memory_store`, set `project` to the relevant project name (or leave empty for cross-project knowledge).");
        }
        else if (hasAnyMemoryTools)
        {
            // Read-only memory access
            sb.AppendLine("## Memory Access (Read-Only)");
            sb.AppendLine();
            if (_config.Projects.Count == 1)
            {
                sb.AppendLine($"Your project is **{_config.Projects[0]}**.");
                sb.AppendLine($"- When calling `memory_search` or `memory_list`, set `project` to `{_config.Projects[0]}` unless explicitly asked to search across all projects.");
            }
            else if (_config.Projects.Count > 1)
            {
                sb.AppendLine($"Your projects are **{string.Join(", ", _config.Projects)}**.");
                sb.AppendLine($"- When calling `memory_search` or `memory_list`, do not auto-scope to a single project — search across all projects unless the task specifies otherwise.");
            }

            var hasRequestStore = _config.AllowedTools.Any(t =>
                t.EndsWith("__request_memory_store", StringComparison.Ordinal) || t == "request_memory_store");
            sb.AppendLine(hasRequestStore
                ? "- You have read-only memory access; to persist durable knowledge, call `request_memory_store`."
                : "- You have read-only memory access; to persist durable knowledge, ask the CTO via `notify_cto`.");
        }

        if (hasAnyMemoryTools)
        {
            sb.AppendLine("- Search memory when working on an unfamiliar area or checking prior decisions/runbooks, and follow relevant `## Related` links with `memory_get`.");
        }

        // Provisioned bot agents carry the state. Legacy bot agents have only the token.
        if (_config.ReplyLookup is not null || !string.IsNullOrWhiteSpace(telegram?.Value.BotToken))
        {
            if (sb.Length > 0) sb.AppendLine();
            sb.Append(ReplyLookupBlock(_config.ReplyLookup));
        }

        // The output style, for providers that have no output-style mechanism (#314) and for
        // local-model claude (#365). Cloud claude reads the identical text as a style file, so the
        // orchestrator leaves this empty for it.
        //
        // Placed BEFORE the formatting block on purpose: the style carries register and length, and
        // the per-agent formatting mode still decides structure. Whatever the block below says about
        // markup is the last word on it.
        if (!string.IsNullOrWhiteSpace(_config.OutputStyleBody))
        {
            sb.AppendLine();
            sb.AppendLine(_config.OutputStyleBody);
        }

        // Inject Rich-mode formatting guidance. PlainText and LegacyHtml keep
        // the base instruction's guidance verbatim — Rich overrides the caution
        // against headers, lists, and tables that is correct for the other tiers
        // but wrong for this one.
        if (_config.FormattingMode == FormattingMode.Rich)
        {
            sb.AppendLine();
            sb.AppendLine("## Output Formatting");
            sb.AppendLine();
            sb.AppendLine("Your messages are sent via `sendRichMessage` (Bot API 10.1). The full");
            sb.AppendLine("Markdown-like subset below is supported and **renders as formatted content** —");
            sb.AppendLine("not as literal characters:");
            sb.AppendLine();
            sb.AppendLine("- `# Heading` / `## Subheading` — section headings");
            sb.AppendLine("- `- item` / `* item` — unordered list");
            sb.AppendLine("- `1. item` — ordered list");
            sb.AppendLine("- GFM table: `| col |` header row + `|---|` separator + `| val |` data rows");
            sb.AppendLine("- `**bold**`, `` `inline code` ``, fenced code blocks, `[label](url)` links");
            sb.AppendLine();
            sb.AppendLine("The base-instruction caution about `# headers` and `- bullets` rendering as");
            sb.AppendLine("literal characters does NOT apply here — use them when they aid clarity.");
            sb.AppendLine("The ~35-character line-length guideline inside fenced blocks still applies");
            sb.AppendLine("(mobile fences wrap rather than scroll, so long lines collapse into noise).");
        }

        // Live skills and avatar are read from /app/skills, not part of the persisted resume identity.
        resumeInstructions = sb.ToString();
        if (skills?.Index() is { Count: > 0 } index)
        {
            sb.AppendLine().AppendLine("## Available Skills");
            foreach (var skill in index)
                sb.Append("- ").AppendLine(SkillsHolder.Describe(skill));
        }

        if (avatar?.PromptHint() is { } avatarHint)
        {
            if (sb.Length > 0) sb.AppendLine();
            sb.AppendLine(avatarHint);
        }

        return sb.ToString();
    }

    private bool CanReadProjectFiles()
    {
        var provider = AgentProviders.Normalize(harness?.Plan?.Provider ?? _config.Provider);
        if (provider == AgentProviders.Codex)
            return harness?.Plan?.CodexThreadConfig?.Any(setting =>
                string.Equals(setting.Name, "features.shell_tool", StringComparison.OrdinalIgnoreCase)
                && (setting.Value is false || setting.Value is string value
                    && string.Equals(value, "false", StringComparison.OrdinalIgnoreCase))) != true;
        if (provider == AgentProviders.Gemini)
            return true;
        if (provider != AgentProviders.Claude)
            return false;
        if (harness?.Plan?.ClaudeArgs is not { } args)
            return _config.AllowedTools.Any(t =>
                string.Equals(t, "Read", StringComparison.OrdinalIgnoreCase)
                || string.Equals(t, "Bash", StringComparison.OrdinalIgnoreCase));
        if (args.Any(arg => arg == "--settings" || arg.StartsWith("--settings=", StringComparison.Ordinal)))
            return false; // External settings can change permissions.

        string[] available = ["Read", "Bash"]; // Both are built in when --tools is absent.
        var denied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Count; i++)
        {
            var flag = args[i];
            if (flag is not (HarnessExtra.ToolsFlag or HarnessExtra.DisallowedToolsFlag or "--disallowed-tools"))
                continue;
            if (++i == args.Count)
                return false;

            var names = args[i].Split([',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            // Scoped permission rules (e.g. Read(*)) may restrict file reads — stay conservative.
            if (names.Any(n => n.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '_' and not '-')))
                return false;

            if (flag == HarnessExtra.ToolsFlag)
                available = names;
            else
                denied.UnionWith(names);
        }

        return available.Any(t =>
            (string.Equals(t, "Read", StringComparison.OrdinalIgnoreCase)
             || string.Equals(t, "Bash", StringComparison.OrdinalIgnoreCase))
            && !denied.Contains(t));
    }

    internal static string ExtractSummaryLine(string projectName, string content)
    {
        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Trim().TrimStart('#').Trim();
            if (line.Length == 0 || line.StartsWith("<!--", StringComparison.Ordinal))
                continue;
            if (line.StartsWith(projectName, StringComparison.OrdinalIgnoreCase))
            {
                var rest = line[projectName.Length..].TrimStart();
                if (rest.Length == 0)
                    return string.Empty;
                if (rest[0] is '—' or '–' or '-' or ':')
                    line = rest[1..].TrimStart();
            }
            return line.Length <= 140 ? line : line[..137] + "...";
        }
        return string.Empty;
    }

    internal static string ReplyLookupBlock(string? state)
    {
        const string header = "## Telegram replies\n"
            + "Each Telegram message carries [telegram_message_id: M]. A reply also carries [reply_to_message_id: R]. Both ids belong to the current conversation. The replied-to text is never included.\n";
        if (state == "available")
            return header
                + "If message R is already in your context, use it. Otherwise call mcp__fleet-comms-journal__get_message with only telegram_message_id set to R. Never pass a chat id.\n"
                + "If the result is not_found or unavailable, say you cannot see the replied-to message and ask the sender to quote it. Never guess its content.\n";

        var reason = state is "journal_capture_off" or "provider_headers_unsupported" ? state : "tool_not_granted";
        return header
            + $"Reply lookup is unavailable on this agent (reason: {reason}). If message R is not in your context, say you cannot see the replied-to message and ask the sender to quote it. Never guess its content.\n";
    }

    /// <summary>
    /// The <c>roles/</c> directories to inline, in the order they are inlined (#309).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b><c>_base</c> is pinned first, whatever its load order.</b> It is the shared preamble every
    /// role builds on, and its position relative to the role instruction is behaviour this change
    /// is not allowed to alter. Everything else follows in the order the orchestrator supplied, so
    /// the <c>load_order</c> an operator sets is the order they get — including, deliberately, an
    /// extra instruction placed ahead of the role one.
    /// </para>
    /// <para>
    /// <b>Driven by the supplied list, never by a directory listing.</b> The generator only ever
    /// writes files, so unassigning an instruction leaves its directory behind; enumerating
    /// <c>roles/</c> would quietly resurrect a rule the operator had removed. The list is the set
    /// of assignments that actually exist.
    /// </para>
    /// <para>
    /// An empty list is pre-#309 generated config. The fallback is exactly the two paths this used
    /// to read, so an agent that has not been reprovisioned assembles byte for byte what it did
    /// before.
    /// </para>
    /// </remarks>
    internal IReadOnlyList<string> InstructionDirectories()
    {
        if (_config.InstructionOrder.Count == 0)
            return [BaseDirectoryName, _config.Role];

        var ordered = new List<string>(_config.InstructionOrder.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // Hoisted, not skipped. The loop below still walks past _base's own entry, and that
        // encounter is the hoist catching up with itself — NOT a repeat. Treating it as one made
        // every prompt build log a duplicate warning, which is how a real duplicate would have
        // gone unnoticed.
        var baseHoisted = _config.InstructionOrder.Contains(BaseDirectoryName, StringComparer.Ordinal);
        if (baseHoisted)
        {
            ordered.Add(BaseDirectoryName);
            seen.Add(BaseDirectoryName);
        }

        var basePending = baseHoisted;

        foreach (var name in _config.InstructionOrder)
        {
            if (basePending && string.Equals(name, BaseDirectoryName, StringComparison.Ordinal))
            {
                // The hoisted entry. A SECOND _base after this one is a genuine repeat and falls
                // through to the warning below.
                basePending = false;
                continue;
            }

            // Not a silent drop: a repeat would inline the same bytes twice, which for a safety
            // rule reads as emphasis and for a long one wastes context. Reported either way.
            if (!seen.Add(name))
            {
                logger.LogWarning(
                    "[PromptBuilder] Instruction '{Instruction}' appears more than once in "
                    + "InstructionOrder — inlining it once", name);
                continue;
            }

            ordered.Add(name);
        }

        return ordered;
    }

    /// <summary>
    /// Assembles the system prompt and writes it atomically to
    /// <c>{WorkDir}/system-prompt.md</c> (via tmp + rename). Returns the absolute
    /// path to the written file. Always writes — even when the prompt is empty —
    /// so the caller can unconditionally pass <c>--append-system-prompt-file</c>.
    ///
    /// Throws on any write failure. Never falls back to inline delivery; a write
    /// failure must be loud and fatal to prevent silent re-exposure of E2BIG risk.
    /// </summary>
    public string WriteSystemPromptFile() => WriteSystemPromptFile(out _);

    internal string WriteSystemPromptFile(out string resumeInstructions)
    {
        var content = BuildSystemPrompt(out resumeInstructions);
        var filePath = Path.Combine(_config.WorkDir, "system-prompt.md");
        var tmpPath = filePath + ".tmp";

        try
        {
            // Write with UTF-8 without BOM, matching .generated/ file conventions.
            File.WriteAllText(tmpPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            // Atomic rename — prevents Claude from reading a partially-written file.
            File.Move(tmpPath, filePath, overwrite: true);
        }
        catch (Exception ex)
        {
            logger.LogError("[PromptBuilder] Failed to write system-prompt.md: {Message}", ex.Message);
            throw;
        }

        if (!File.Exists(filePath))
            throw new InvalidOperationException(
                $"[PromptBuilder] system-prompt.md not found at expected path after write: {filePath}");

        var byteCount = new FileInfo(filePath).Length;
        logger.LogDebug("[PromptBuilder] Wrote system-prompt.md: {Bytes} bytes at {Path}", byteCount, filePath);

        return filePath;
    }
}
