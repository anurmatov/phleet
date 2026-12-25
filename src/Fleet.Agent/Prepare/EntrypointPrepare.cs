using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Fleet.Agent.Configuration;
using Fleet.Shared;
using Microsoft.Extensions.Configuration;

namespace Fleet.Agent.Prepare;

/// <summary>
/// <c>dotnet Fleet.Agent.dll prepare &lt;verb&gt;</c>: what <c>entrypoint.sh</c> needs from the
/// generated configuration before it starts the agent.
/// </summary>
/// <remarks>
/// <para>
/// The script used to read <c>appsettings.json</c> itself, through inline Node and Python, and so
/// carried its own copy of every provider name, option key and path it used. This reads the
/// configuration the way the host does (<see cref="AgentOptions"/>, the JSON file and then the
/// environment) and takes names and paths from the constants the rest of the code uses.
/// </para>
/// <para>
/// <see cref="FactsVerb"/> prints <c>NAME=value</c> lines the script acts on: which provider to
/// prepare credentials for, whether a hosted key is handed over and under which name. It refuses
/// (exit 1) a configuration it cannot read, an unknown provider (PV1) and a hosted provider without a
/// usable key name; the script then exits 1 as well, where it used to fall back to <c>claude</c>.
/// <see cref="ConfigVerb"/> writes the provider CLI's own configuration file: the Codex
/// <c>config.toml</c> or the Antigravity CLI's <c>mcp_config.json</c> (gemini). A failed rewrite
/// is exit 1: the CLI's home persists across starts, so an old file could keep removed MCP tools
/// active.
/// </para>
/// <para>
/// Neither verb may see a hosted-provider key. The script removes the reserved names from its
/// environment before the first call (<c>EntrypointPrepareTests</c> covers it), and nothing
/// here opens <see cref="HostedModelProviders.KeyFilePath"/>: <see cref="FactsVerb"/> only names it.
/// </para>
/// </remarks>
public static partial class EntrypointPrepare
{
    public const string Command = "prepare";
    public const string FactsVerb = "facts";
    public const string ConfigVerb = "config";

    /// <summary>For tests: resolve every absolute path below this directory.</summary>
    public const string RootOption = "--root";

    /// <summary>The names <see cref="FactsVerb"/> prints, in order. <c>entrypoint.sh</c> reads exactly these.</summary>
    public static IReadOnlyList<string> FactNames { get; } =
    [
        "PROVIDER", "HOSTED_PROVIDER", "HOSTED_KEY_ENV", "HOSTED_KEY_FILE", "HOSTED_KEY_MISSING",
        "CLAUDE_LOCAL_MODEL", "GH_TOKEN_PLACEHOLDER",
    ];

    [GeneratedRegex("^[A-Z_][A-Z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex EnvVarName();

    public static int Run(IReadOnlyList<string> args, TextWriter stdout, TextWriter stderr) =>
        Run(args, stdout, stderr, Environment.GetEnvironmentVariable);

    public static int Run(IReadOnlyList<string> args, TextWriter stdout, TextWriter stderr, Func<string, string?> environment)
    {
        if (!TryParse(args, out var verb, out var root))
        {
            stderr.WriteLine($"ERROR: usage: {Command} {FactsVerb}|{ConfigVerb} [{RootOption} <directory>]");
            return 2;
        }

        var paths = new PreparePaths(root, environment("HOME") ?? "");
        AgentOptions agent;
        try
        {
            agent = LoadAgentOptions(paths, environment);
        }
        catch (Exception ex)
        {
            // The outer message names the file or the key, never a value.
            stderr.WriteLine($"ERROR: cannot read the agent configuration ({paths.Appsettings}): {ex.Message}");
            return 1;
        }

        try
        {
            return verb == FactsVerb ? Facts(agent, paths, stdout, stderr, environment) : Config(agent, paths, stdout, stderr);
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"ERROR: {Command} {verb} failed: {ex.Message}");
            return 1;
        }
    }

    private static bool TryParse(IReadOnlyList<string> args, out string verb, out string? root)
    {
        verb = args.Count > 0 ? args[0] : "";
        root = null;
        if (verb is not (FactsVerb or ConfigVerb))
            return false;
        if (args.Count == 1)
            return true;
        if (args.Count != 3 || args[1] != RootOption || args[2].Length == 0)
            return false;
        root = args[2];
        return true;
    }

    /// <summary>
    /// The <c>Agent</c> section as the host binds it: the generated JSON file, then the environment.
    /// </summary>
    internal static AgentOptions LoadAgentOptions(PreparePaths paths, Func<string, string?> environment)
    {
        var environmentName = environment("DOTNET_ENVIRONMENT") ?? environment("ASPNETCORE_ENVIRONMENT") ?? "Production";
        var configuration = new ConfigurationBuilder()
            .SetBasePath(paths.AppDirectory)
            .AddJsonFile("appsettings.json", optional: false, reloadOnChange: false)
            .AddJsonFile($"appsettings.{environmentName}.json", optional: true, reloadOnChange: false)
            .AddEnvironmentVariables()
            .Build();

        var section = configuration.GetSection(AgentOptions.Section);
        // A scalar the script acts on must be a scalar. An object or array there binds as "not set",
        // which would pick Claude credentials for a configuration that says something else.
        foreach (var key in new[] { nameof(AgentOptions.Provider), nameof(AgentOptions.AnthropicBaseUrl), nameof(AgentOptions.HostedProvider), nameof(AgentOptions.HostedProviderKeyEnv) })
        {
            if (section.GetSection(key).GetChildren().Any())
                throw new InvalidOperationException($"'{AgentOptions.Section}:{key}' must be a single value.");
        }

        // Name, Role and WorkDir are `required` for the compiler only; the binder does not enforce
        // them and neither does this: the host's own startup gate does.
        return section.Get<AgentOptions>() ?? throw new InvalidOperationException($"the '{AgentOptions.Section}' section is missing.");
    }

    private static int Facts(AgentOptions agent, PreparePaths paths, TextWriter stdout, TextWriter stderr, Func<string, string?> environment)
    {
        var keyEnv = agent.HostedProviderKeyEnv ?? "";
        // `$` also matches before a final newline; a name is one line.
        var keyEnvUsable = EnvVarName().IsMatch(keyEnv) && !keyEnv.Contains('\n');
        if (agent.HostedProvider && !keyEnvUsable)
        {
            stderr.WriteLine("ERROR: hosted provider enabled but Agent.HostedProviderKeyEnv is missing or invalid.");
            return 1;
        }

        // PV1 (#386): an unknown provider fails closed. It used to fall through to the Claude branch
        // and receive Claude credentials in a container where the model drives a shell.
        if (AgentProviders.DescribeFault(agent.Provider) is { } fault)
        {
            stderr.WriteLine($"ERROR: {fault}");
            return 1;
        }
        var provider = AgentProviders.Normalize(agent.Provider);

        var facts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PROVIDER"] = provider,
            ["HOSTED_PROVIDER"] = Flag(agent.HostedProvider),
            // Only a well-formed name is passed on; the script compares it and never evaluates it.
            ["HOSTED_KEY_ENV"] = keyEnvUsable ? keyEnv : "",
            ["HOSTED_KEY_FILE"] = paths.HostedKeyFile,
            ["HOSTED_KEY_MISSING"] = HostedModelProviders.MissingSecretPlaceholder,
            // Any non-empty URL counts, whitespace included: that is a fault the startup gate
            // rejects, so the script fails closed (no credentials copied) rather than open.
            ["CLAUDE_LOCAL_MODEL"] = Flag(ClaudeLocalModel.IsEnabled(provider, agent.AnthropicBaseUrl)),
            ["GH_TOKEN_PLACEHOLDER"] = Flag(SecretPlaceholders.IsPlaceholder(environment("GH_TOKEN"))),
        };
        foreach (var name in FactNames)
            stdout.Write($"{name}={facts[name]}\n");
        return 0;
    }

    private static string Flag(bool value) => value ? "true" : "false";

    private static int Config(AgentOptions agent, PreparePaths paths, TextWriter stdout, TextWriter stderr)
    {
        switch (AgentProviders.Normalize(agent.Provider))
        {
            case AgentProviders.Claude:
                return 0;
            case AgentProviders.Codex:
                return WriteCodexConfig(agent, paths, stderr) ? 0 : 1;
            case AgentProviders.Gemini:
                return WriteAntigravityMcpConfig(agent, paths, stdout, stderr) ? 0 : 1;
            default:
                stderr.WriteLine($"ERROR: {AgentProviders.UnknownProviderText(agent.Provider)}");
                return 1;
        }
    }

    /// <summary>
    /// Written even without <c>.mcp.json</c>, so a stale file from an earlier start never survives.
    /// A missing, unreadable or directory root file is one warning and the MCP tables are still
    /// written, so the agent never loses its MCP tools; the CLI then uses its built-in defaults.
    /// </summary>
    private static bool WriteCodexConfig(AgentOptions agent, PreparePaths paths, TextWriter stderr)
    {
        try
        {
            var root = "";
            try
            {
                if (Directory.Exists(paths.CodexRootToml))
                    throw new IOException("is a directory");
                // Decoded leniently and byte-order mark kept, as the file is copied through.
                root = new UTF8Encoding(false).GetString(File.ReadAllBytes(paths.CodexRootToml));
            }
            catch (Exception ex)
            {
                stderr.WriteLine($"WARN: codex-root.toml unavailable: {Reason(ex)}");
            }

            var mcpJson = ReadMcpJson(paths);
            var text = CodexConfigToml.Build(root, mcpJson, agent.AllowedTools, agent.McpHeaderSupport, stderr.WriteLine);
            Directory.CreateDirectory(paths.CodexHome);
            WriteConfigAtomically(paths.CodexConfig, text);
            return true;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"WARN: codex config.toml not written: {ex.Message}");
            return false;
        }
    }

    private static byte[]? ReadMcpJson(PreparePaths paths) => WithoutRetiredLocalMedia(
        File.Exists(paths.McpJson) || Directory.Exists(paths.McpJson) ? File.ReadAllBytes(paths.McpJson) : null);

    /// <summary>
    /// The MCP server name of the retired agent-local media tool (#660). It stays reserved: no
    /// provider is ever given a server of that name, in any case.
    /// </summary>
    internal const string RetiredLocalMediaServer = "local-media";

    private static bool IsRetiredLocalMedia(string serverName) =>
        serverName.Equals(RetiredLocalMediaServer, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// <paramref name="input"/> itself when no <c>mcpServers</c> object in it (every copy of a repeated
    /// key) names <see cref="RetiredLocalMediaServer"/>, otherwise a copy without those entries. An older
    /// or hand-made <c>.mcp.json</c> may still carry one. Throws on malformed JSON; a root or
    /// <c>mcpServers</c> that is not an object is returned unchanged, as the provider's own parser owns
    /// that error.
    /// </summary>
    internal static byte[]? WithoutRetiredLocalMedia(byte[]? input)
    {
        if (input is null) return null;
        using var document = JsonDocument.Parse(input);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.EnumerateObject().Any(property =>
                IsServerList(property) && property.Value.EnumerateObject().Any(server => IsRetiredLocalMedia(server.Name))))
            return input;

        // Copy the JSON verbatim in meaning, including repeated unrelated keys. Codex's
        // compatibility parser deliberately keeps the last value for those keys.
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output))
        {
            writer.WriteStartObject();
            foreach (var property in root.EnumerateObject())
            {
                if (!IsServerList(property))
                {
                    property.WriteTo(writer);
                    continue;
                }
                writer.WriteStartObject(property.Name);
                foreach (var server in property.Value.EnumerateObject())
                    if (!IsRetiredLocalMedia(server.Name)) server.WriteTo(writer);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
        return output.ToArray();

        static bool IsServerList(JsonProperty property) =>
            property.NameEquals("mcpServers") && property.Value.ValueKind == JsonValueKind.Object;
    }

    /// <summary>
    /// Replaces <paramref name="path"/> with an owner-only (0600) file: written under a new name
    /// beside it, then renamed over it, so a reader sees the old file or the whole new one.
    /// </summary>
    internal static void WriteConfigAtomically(string path, string text)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            WriteOwnerOnly(temporary, text);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// The Codex config can carry MCP header values (#593): the file is made readable and writable by
    /// its owner only (0600) before a byte of it is written, whether it is new or already there.
    /// </summary>
    internal static void WriteOwnerOnly(string path, string text)
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            if (File.Exists(path))
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        using var stream = new FileStream(path, options);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(text);
    }

    /// <summary>
    /// The Antigravity CLI's MCP file, for its owner only (it can carry header values). Written on
    /// every start, with no servers when <c>.mcp.json</c> is missing or cannot be read, so a file
    /// from an earlier start never survives. False when it cannot be written: that earlier file
    /// would survive in the persistent CLI home with servers and headers since removed, so the
    /// agent must not start. The CLI's settings are not a file: the executor passes them for each
    /// process (<c>--settings</c>).
    /// </summary>
    private static bool WriteAntigravityMcpConfig(AgentOptions agent, PreparePaths paths, TextWriter stdout, TextWriter stderr)
    {
        AntigravityMcpConfig.Result result;
        try
        {
            var present = File.Exists(paths.McpJson) || Directory.Exists(paths.McpJson);
            if (!present)
                stderr.WriteLine($"WARN: {paths.McpJson} not found; gemini agent will start without MCP tools");
            result = AntigravityMcpConfig.Build(ReadMcpJson(paths), agent.AllowedTools, agent.McpHeaderSupport, stderr.WriteLine);
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"WARN: {paths.McpJson} could not be used — gemini agent will start without MCP tools ({ex.GetType().Name})");
            result = AntigravityMcpConfig.Build(null, agent.AllowedTools, agent.McpHeaderSupport, stderr.WriteLine);
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(paths.AntigravityMcpConfig)!);
            WriteConfigAtomically(paths.AntigravityMcpConfig, result.Text);
            WriteAntigravityCreditSafeguards(paths);
            stdout.WriteLine($"Gemini MCP: wrote {result.ServerCount} server(s) to {paths.AntigravityMcpConfig}");
            return true;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"ERROR: Failed to write {paths.AntigravityMcpConfig} ({ex.GetType().Name}). A file from an earlier "
                           + "start could keep MCP servers and headers that were removed, so the gemini agent does not start.");
            return false;
        }
    }

    /// <summary>
    /// Ensures AI credit overages stay disabled on every gemini container startup so subscription
    /// agents stay within included plan quota.
    /// </summary>
    private static void WriteAntigravityCreditSafeguards(PreparePaths paths)
    {
        var configPath = Path.Combine(paths.GeminiHome, "config", "config.json");
        JsonObject configObj;
        try
        {
            configObj = File.Exists(configPath) && JsonNode.Parse(File.ReadAllText(configPath)) is JsonObject existing
                ? existing
                : new JsonObject();
        }
        catch (JsonException)
        {
            configObj = new JsonObject();
        }

        if (configObj["userSettings"] is not JsonObject userSettings)
        {
            userSettings = new JsonObject();
            configObj["userSettings"] = userSettings;
        }
        userSettings["useAiCredits"] = false;
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
        WriteOwnerOnly(configPath, configObj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");

        var settingsPath = Path.Combine(paths.GeminiHome, "antigravity-cli", "settings.json");
        JsonObject settingsObj;
        try
        {
            settingsObj = File.Exists(settingsPath) && JsonNode.Parse(File.ReadAllText(settingsPath)) is JsonObject existing
                ? existing
                : new JsonObject();
        }
        catch (JsonException)
        {
            settingsObj = new JsonObject();
        }

        settingsObj["useG1Credits"] = false;
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        WriteOwnerOnly(settingsPath, settingsObj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
    }

    private static string Reason(Exception ex) => ex switch
    {
        FileNotFoundException or DirectoryNotFoundException => "ENOENT",
        UnauthorizedAccessException => "EACCES",
        _ => ex.Message,
    };
}

/// <summary>
/// Where things are in the agent container. <paramref name="root"/> is null there; a test passes a
/// scratch directory and every path below resolves inside it.
/// </summary>
public sealed class PreparePaths(string? root, string home)
{
    /// <summary>The agent's install directory, which also holds the generated <c>appsettings.json</c>.</summary>
    public string AppDirectory { get; } = Resolve(root, Path.GetDirectoryName(HarnessDefaults.CodexRootTomlContainerPath)!);

    public string Appsettings => Path.Combine(AppDirectory, "appsettings.json");

    public string CodexRootToml { get; } = Resolve(root, HarnessDefaults.CodexRootTomlContainerPath);

    /// <summary>The fleet's MCP server list, mounted read-only by provisioning.</summary>
    public string McpJson { get; } = Resolve(root, "/workspace/.mcp.json");

    public string CodexHome { get; } = Resolve(root, "/root/.codex");

    public string CodexConfig => Path.Combine(CodexHome, "config.toml");

    public string GeminiHome { get; } = Resolve(root, home + "/.gemini");

    /// <summary>The Antigravity CLI's MCP server list.</summary>
    public string AntigravityMcpConfig => Path.Combine(GeminiHome, "config", "mcp_config.json");

    /// <summary>Where the script puts a hosted-provider key for the agent to read once and delete.</summary>
    public string HostedKeyFile { get; } = Resolve(root, HostedModelProviders.KeyFilePath);

    private static string Resolve(string? root, string path) =>
        root is null ? path : Path.Combine(root, path.TrimStart('/'));
}
