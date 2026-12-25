using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Fleet.Agent.Prepare;
using Fleet.Agent.Tests.Harness;
using Fleet.Shared;

namespace Fleet.Agent.Tests;

/// <summary>
/// <c>dotnet Fleet.Agent.dll prepare</c>: what <c>entrypoint.sh</c> learns from the generated
/// configuration, the provider CLI files written for it, and the child environment it receives.
/// </summary>
public sealed class EntrypointPrepareTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"entrypoint-prepare-{Guid.NewGuid():N}");
    private readonly Dictionary<string, string> _environment = new() { ["HOME"] = "/root" };

    public EntrypointPrepareTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "app"));
        Directory.CreateDirectory(Path.Combine(_root, "workspace"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    // ── facts ────────────────────────────────────────────────────────────────

    [Fact]
    public void Facts_AreTheNamesTheScriptReads_InOrder()
    {
        Appsettings("""{"Agent":{"Provider":"codex","HostedProvider":true,"HostedProviderKeyEnv":"ZAI_CODING_PLAN_API_KEY"}}""");

        var run = Prepare("facts");

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(
            [
                "PROVIDER=codex",
                "HOSTED_PROVIDER=true",
                "HOSTED_KEY_ENV=ZAI_CODING_PLAN_API_KEY",
                $"HOSTED_KEY_FILE={Path.Combine(_root, "run/phleet-hosted-key")}",
                "HOSTED_KEY_MISSING=<secret>",
                "CLAUDE_LOCAL_MODEL=false",
                "GH_TOKEN_PLACEHOLDER=false",
            ],
            run.OutputLines);
        Assert.Equal(EntrypointPrepare.FactNames, run.OutputLines.Select(l => l[..l.IndexOf('=')]));
        Assert.Empty(run.Error);
    }

    [Fact]
    public void Facts_InTheContainer_NameTheSharedKeyFilePath()
    {
        Assert.Equal(HostedModelProviders.KeyFilePath, new PreparePaths(root: null, home: "/root").HostedKeyFile);
        Assert.Equal("/app/appsettings.json", new PreparePaths(root: null, home: "/root").Appsettings);
        Assert.Equal("/root/.codex/config.toml", new PreparePaths(root: null, home: "/root").CodexConfig);
        Assert.Equal("/root/.gemini/config/mcp_config.json", new PreparePaths(root: null, home: "/root").AntigravityMcpConfig);
        Assert.Equal("/workspace/.mcp.json", new PreparePaths(root: null, home: "/root").McpJson);
    }

    [Theory]
    [InlineData("""{"Agent":{"Name":"example"}}""", "claude")]
    [InlineData("""{"Agent":{"Name":"example","Provider":null}}""", "claude")]
    [InlineData("""{"Agent":{"Provider":""}}""", "claude")]
    [InlineData("""{"Agent":{"Provider":"claude"}}""", "claude")]
    [InlineData("""{"Agent":{"Provider":"codex"}}""", "codex")]
    public void Facts_Provider_MissingNullOrEmptyMeansClaude(string appsettings, string expected)
    {
        Appsettings(appsettings);

        var run = Prepare("facts");

        Assert.Equal(0, run.ExitCode);
        Assert.Equal($"PROVIDER={expected}", run.OutputLines[0]);
    }

    [Theory]
    // Whitespace-only is a fault the startup gate rejects; here it must not copy credentials.
    [InlineData("""{"Agent":{"AnthropicBaseUrl":"http://inference.example:11434"}}""", "true")]
    [InlineData("""{"Agent":{"AnthropicBaseUrl":" "}}""", "true")]
    [InlineData("""{"Agent":{"AnthropicBaseUrl":""}}""", "false")]
    [InlineData("""{"Agent":{"AnthropicBaseUrl":null}}""", "false")]
    [InlineData("""{"Agent":{"Provider":"codex","AnthropicBaseUrl":"http://inference.example:11434"}}""", "false")]
    public void Facts_ClaudeLocalModel_IsTheSharedPredicate(string appsettings, string expected)
    {
        Appsettings(appsettings);

        var run = Prepare("facts");

        Assert.Equal(0, run.ExitCode);
        Assert.Contains($"CLAUDE_LOCAL_MODEL={expected}", run.OutputLines);
    }

    [Fact]
    public void Facts_GhTokenPlaceholder_IsDecidedByTheSharedShape()
    {
        Appsettings("""{"Agent":{"Name":"example"}}""");

        _environment["GH_TOKEN"] = SecretPlaceholders.Create();
        Assert.Contains("GH_TOKEN_PLACEHOLDER=true", Prepare("facts").OutputLines);

        _environment["GH_TOKEN"] = "ghs_" + new string('a', 36);
        Assert.Contains("GH_TOKEN_PLACEHOLDER=false", Prepare("facts").OutputLines);

        _environment["GH_TOKEN"] = SecretPlaceholders.Create() + "\n";
        Assert.Contains("GH_TOKEN_PLACEHOLDER=false", Prepare("facts").OutputLines);
    }

    [Fact]
    public void Configuration_IsReadAsTheHostReadsIt_EnvironmentOverTheFile()
    {
        // The script's own readers saw only the file, so a container whose environment overrode it
        // had a script and a host that disagreed. The option used here is one the host never reads,
        // so setting it for a moment cannot disturb another test's host.
        Appsettings("""{"Agent":{"Provider":"codex","McpHeaderSupport":false}}""");
        Write("workspace/.mcp.json", """{"mcpServers":{"journal":{"url":"http://journal/mcp","headers":{"Authorization":"Bearer t"}}}}""");

        Assert.Equal(0, Prepare("config").ExitCode);
        Assert.DoesNotContain("[mcp_servers.journal]", Read("root/.codex/config.toml"));

        var run = PrepareWithProcessEnvironment("Agent__McpHeaderSupport", "true", "config");

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("http_headers = { \"Authorization\" = \"Bearer t\" }", Read("root/.codex/config.toml"));
    }

    public static TheoryData<string, string, string> Refusals => new()
    {
        { "unreadable JSON", """{"Agent":{"Provider":"codex" """, "cannot read the agent configuration" },
        { "no Agent section", """{"Telegram":{"BotToken":""}}""", "the 'Agent' section is missing" },
        { "an empty Agent section", """{"Agent":{}}""", "the 'Agent' section is missing" },
        { "provider is an object", """{"Agent":{"Provider":{"name":"codex"}}}""", "'Agent:Provider' must be a single value" },
        { "provider is a list", """{"Agent":{"Provider":["codex"]}}""", "'Agent:Provider' must be a single value" },
        { "local URL is an object", """{"Agent":{"AnthropicBaseUrl":{"u":"http://x"}}}""", "'Agent:AnthropicBaseUrl' must be a single value" },
        { "unknown provider", """{"Agent":{"Provider":"foo"}}""", "ERROR: Unknown provider 'foo'; use claude, codex or gemini." },
        { "provider differs by case", """{"Agent":{"Provider":"Codex"}}""", "ERROR: Unknown provider 'Codex'; use claude, codex or gemini." },
        { "hosted without a key name", """{"Agent":{"Provider":"codex","HostedProvider":true}}""", "Agent.HostedProviderKeyEnv is missing or invalid" },
        { "hosted with a key name that is not a variable name", """{"Agent":{"Provider":"codex","HostedProvider":true,"HostedProviderKeyEnv":"zai key"}}""", "Agent.HostedProviderKeyEnv is missing or invalid" },
        { "a value of the wrong type", """{"Agent":{"MaxTurns":"many"}}""", "cannot read the agent configuration" },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public void Facts_RefuseInsteadOfFallingBackToClaude(string _, string appsettings, string expected)
    {
        Appsettings(appsettings);

        var run = Prepare("facts");

        Assert.Equal(1, run.ExitCode);
        Assert.Empty(run.Output);
        Assert.Contains(expected, run.Error);
    }

    [Fact]
    public void Facts_WithoutAConfigurationFile_Refuse()
    {
        var run = Prepare("facts");

        Assert.Equal(1, run.ExitCode);
        Assert.Empty(run.Output);
        Assert.Contains("cannot read the agent configuration", run.Error);
    }

    [Fact]
    public void Facts_NeverPassOnAKeyNameThatIsNotOneName()
    {
        // Not hosted, so not refused; the script must still never see a second line it would read.
        Appsettings("""{"Agent":{"HostedProviderKeyEnv":"A\nPROVIDER=gemini"}}""");

        var run = Prepare("facts");

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(EntrypointPrepare.FactNames.Count, run.OutputLines.Count);
        Assert.Equal("PROVIDER=claude", run.OutputLines[0]);
        Assert.Contains("HOSTED_KEY_ENV=", run.OutputLines);
    }

    [Theory]
    [InlineData]
    [InlineData("write")]
    [InlineData("facts", "--root")]
    [InlineData("facts", "--elsewhere", "/x")]
    [InlineData("facts", "--root", "/x", "more")]
    public void UnknownArguments_AreAUsageError(params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = EntrypointPrepare.Run(args, stdout, stderr, _ => null);

        Assert.Equal(2, exit);
        Assert.Empty(stdout.ToString());
        Assert.Contains("usage: prepare facts|config", stderr.ToString());
    }

    // ── config ───────────────────────────────────────────────────────────────

    [Fact]
    public void Config_Codex_WritesRootThenMcpTables()
    {
        Appsettings("""{"Agent":{"Provider":"codex","AllowedTools":["mcp__alpha__memory_get","Read"]}}""");
        Write("app/codex-root.toml", "check_for_update_on_startup = false\n");
        Write("workspace/.mcp.json", """{"mcpServers":{"alpha":{"url":"http://alpha:3100"},"local":{"command":"node"}}}""");
        Write("root/.codex/config.toml", "stale = true\n");

        var run = Prepare("config");

        Assert.Equal(0, run.ExitCode);
        Assert.Empty(run.Error);
        Assert.Equal(
            "check_for_update_on_startup = false\n\n[mcp_servers.alpha]\nurl = \"http://alpha:3100\"\nenabled_tools = [\"memory_get\"]\n\n",
            Read("root/.codex/config.toml"));
    }

    [Theory]
    [InlineData("missing", "ENOENT")]
    [InlineData("directory", "is a directory")]
    public void Config_Codex_WithoutAUsableRootFile_WarnsOnceAndKeepsTheMcpTables(string kind, string reason)
    {
        Appsettings("""{"Agent":{"Provider":"codex"}}""");
        Write("workspace/.mcp.json", """{"mcpServers":{"alpha":{"url":"http://alpha:3100"}}}""");
        if (kind == "directory")
            Directory.CreateDirectory(Path.Combine(_root, "app/codex-root.toml"));

        var run = Prepare("config");

        Assert.Equal(0, run.ExitCode);
        Assert.Equal($"WARN: codex-root.toml unavailable: {reason}", run.Error.TrimEnd());
        Assert.Equal("[mcp_servers.alpha]\nurl = \"http://alpha:3100\"\nenabled_tools = []\n\n", Read("root/.codex/config.toml"));
    }

    [Fact]
    public void Config_Codex_WithoutMcpJson_StillReplacesAStaleFile()
    {
        Appsettings("""{"Agent":{"Provider":"codex"}}""");
        Write("app/codex-root.toml", "model = \"x\"\n");
        Write("root/.codex/config.toml", "[mcp_servers.gone]\nurl = \"http://gone\"\n");

        Assert.Equal(0, Prepare("config").ExitCode);

        Assert.Equal("model = \"x\"\n", Read("root/.codex/config.toml"));
    }

    [Fact]
    public void Config_Codex_UpgradeWithBrokenInput_RefusesToStartWithAnUnfilteredTable()
    {
        const string previous = "[mcp_servers.legacy]\nurl = \"http://example.test/mcp\"\n";
        Appsettings("""{"Agent":{"Provider":"codex"}}""");
        Write("app/codex-root.toml", "");
        Write("root/.codex/config.toml", previous);
        Write("workspace/.mcp.json", "{not json");

        var run = Prepare("config");

        Assert.Equal(1, run.ExitCode);
        Assert.Equal(previous, Read("root/.codex/config.toml"));
    }

    [Fact]
    public void Config_Codex_WithUnusableMcpJson_RefusesAndWritesNothing()
    {
        Appsettings("""{"Agent":{"Provider":"codex"}}""");
        Write("app/codex-root.toml", "model = \"x\"\n");
        Write("workspace/.mcp.json", "{not json");

        var run = Prepare("config");

        Assert.Equal(1, run.ExitCode);
        Assert.StartsWith("WARN: codex config.toml not written: ", run.Error);
        Assert.False(File.Exists(Path.Combine(_root, "root/.codex/config.toml")));
    }

    private const string AntigravityMcpFile = "root/.gemini/config/mcp_config.json";

    [Fact]
    public void Config_Gemini_WritesTheAntigravityMcpFile_HttpWithHeadersAndStdio_ForItsOwnerOnly()
    {
        Appsettings("""{"Agent":{"Provider":"gemini","McpHeaderSupport":true,"AllowedTools":["mcp__alpha__read","mcp__alpha__read","mcp__beta__ping","mcp__local__echo","mcp__empty__noop","Read"]}}""");
        Write("workspace/.mcp.json", """
            {"mcpServers":{
              "alpha":{"type":"http","url":"http://alpha:3100/mcp","headers":{"Authorization":"Bearer example-token"}},
              "beta":{"type":"http","url":"http://beta:3001"},
              "local":{"command":"node","args":["server.js","--flag"],"env":{"MODE":"x"},"cwd":"/ignored"},
              "ungranted":{"type":"http","url":"http://ungranted:3002"},
              "empty":{"type":"http"}}}
            """);
        // A file from an earlier start, readable by everyone: replaced, and closed.
        Write(AntigravityMcpFile, """{"mcpServers":{"old":{"url":"http://old"}}}""");

        var run = Prepare("config");

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("WARN: skipping MCP server 'empty' (neither a url nor a command)", run.Error.TrimEnd());
        Assert.Equal($"Gemini MCP: wrote 3 server(s) to {Path.Combine(_root, AntigravityMcpFile)}", run.Output.TrimEnd());
        // The shape the pinned CLI reads: url + headers, or command + args + env, each with enabledTools.
        // Zero-grant servers ("ungranted") are omitted; no "type", no "cwd".
        Assert.Equal(
            """
            {
              "mcpServers": {
                "alpha": {
                  "url": "http://alpha:3100/mcp",
                  "headers": {
                    "Authorization": "Bearer example-token"
                  },
                  "enabledTools": [
                    "read"
                  ]
                },
                "beta": {
                  "url": "http://beta:3001",
                  "enabledTools": [
                    "ping"
                  ]
                },
                "local": {
                  "command": "node",
                  "args": [
                    "server.js",
                    "--flag"
                  ],
                  "env": {
                    "MODE": "x"
                  },
                  "enabledTools": [
                    "echo"
                  ]
                }
              }
            }

            """.ReplaceLineEndings("\n"),
            Read(AntigravityMcpFile));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(_root, AntigravityMcpFile)));
        // The legacy Gemini CLI settings file is not written; Antigravity credit safeguards are written.
        Assert.False(File.Exists(Path.Combine(_root, "root/.gemini/settings.json")));
        Assert.Contains("\"useAiCredits\": false", Read("root/.gemini/config/config.json"));
        Assert.Contains("\"useG1Credits\": false", Read("root/.gemini/antigravity-cli/settings.json"));
    }

    [Fact]
    public void Config_Gemini_LeavesOutAServerWithHeaders_WhenTheOrchestratorDidNotSayHeadersAreSent()
    {
        Appsettings("""{"Agent":{"Provider":"gemini","AllowedTools":["mcp__alpha__ping","mcp__beta__ping"]}}""");
        Write("workspace/.mcp.json", """{"mcpServers":{"alpha":{"url":"http://alpha:3100","headers":{"Authorization":"Bearer example-token"}},"beta":{"url":"http://beta:3001"}}}""");

        var run = Prepare("config");

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("WARN: skipping MCP server 'alpha' (it has headers and Agent.McpHeaderSupport is not set)", run.Error.TrimEnd());
        var text = Read(AntigravityMcpFile);
        Assert.DoesNotContain("alpha", text);
        Assert.DoesNotContain("example-token", text);
        Assert.Contains("\"beta\"", text);
    }

    [Fact]
    public void Config_Gemini_ZeroMatchingGrants_ReplacesStaleUnfilteredConfigWithEmptyServers()
    {
        Appsettings("""{"Agent":{"Provider":"gemini","McpHeaderSupport":true,"AllowedTools":["mcp__other__ping"]}}""");
        Write("workspace/.mcp.json", """{"mcpServers":{"alpha":{"url":"http://alpha:3100","headers":{"Authorization":"Bearer example-token"}}}}""");
        Write(AntigravityMcpFile, """{"mcpServers":{"alpha":{"url":"http://alpha:3100"}}}""");

        var run = Prepare("config");

        Assert.Equal(0, run.ExitCode);
        Assert.Empty(run.Error);
        Assert.Equal("{\n  \"mcpServers\": {}\n}\n", Read(AntigravityMcpFile));
    }

    [Fact]
    public void Config_Gemini_WithoutMcpJson_WritesAFileWithNoServers()
    {
        Appsettings("""{"Agent":{"Provider":"gemini"}}""");
        Write(AntigravityMcpFile, """{"mcpServers":{"old":{"url":"http://old"}}}""");

        var run = Prepare("config");

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("not found; gemini agent will start without MCP tools", run.Error);
        Assert.Equal("{\n  \"mcpServers\": {}\n}\n", Read(AntigravityMcpFile));
    }

    [Fact]
    public void Config_Gemini_WhenMcpJsonCannotBeRead_WarnsAndWritesNoServersOverTheOldFile()
    {
        Appsettings("""{"Agent":{"Provider":"gemini","McpHeaderSupport":true}}""");
        Write("workspace/.mcp.json", "{not json");
        Write(AntigravityMcpFile, """{"mcpServers":{"old":{"url":"http://old","headers":{"Authorization":"Bearer stale"}}}}""");

        var run = Prepare("config");

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("gemini agent will start without MCP tools", run.Error);
        Assert.DoesNotContain("not json", run.Error);
        Assert.Equal("{\n  \"mcpServers\": {}\n}\n", Read(AntigravityMcpFile));
    }

    /// <summary>
    /// The CLI home persists across starts, so a file that cannot be replaced would keep the MCP
    /// servers and headers of an earlier start: the verb fails, and the script stops the agent.
    /// A directory where the file goes stands in for any write failure.
    /// </summary>
    [Fact]
    public void Config_Gemini_WhenTheFileCannotBeReplaced_FailsInsteadOfKeepingTheOldOne()
    {
        Appsettings("""{"Agent":{"Provider":"gemini","McpHeaderSupport":true}}""");
        Write("workspace/.mcp.json", """{"mcpServers":{"alpha":{"url":"http://alpha:3100"}}}""");
        Directory.CreateDirectory(Path.Combine(_root, AntigravityMcpFile));

        var run = Prepare("config");

        Assert.Equal(1, run.ExitCode);
        Assert.StartsWith($"ERROR: Failed to write {Path.Combine(_root, AntigravityMcpFile)} (", run.Error);
        Assert.Contains("the gemini agent does not start", run.Error);
        Assert.DoesNotContain("wrote", run.Output);
    }

    [Fact]
    public void Config_Claude_WritesNothing()
    {
        Appsettings("""{"Agent":{"Provider":"claude"}}""");
        Write("workspace/.mcp.json", """{"mcpServers":{"alpha":{"url":"http://alpha:3100"}}}""");

        var run = Prepare("config");

        Assert.Equal(0, run.ExitCode);
        Assert.Empty(run.Output);
        Assert.Empty(run.Error);
        Assert.False(Directory.Exists(Path.Combine(_root, "root")));
    }

    // ── the exact text ───────────────────────────────────────────────────────

    [Fact]
    public void Codex_BuildsTomlWithHeadersEscapingAndExplicitToolFilters()
    {
        var mcp = Encoding.UTF8.GetBytes("""
            {
              "mcpServers": {
                "alpha": { "type": "http", "url": "http://alpha:3100?agent=1" },
                "gamma": { "type": "http", "url": "http://gamma:8083/mcp", "headers": { "X-Quote": "a\"b\\c", "X-Unicode": "héllo ✓" } },
                "empty-headers": { "type": "http", "url": "http://empty:5", "headers": {} },
                "stdio-only": { "command": "node", "args": ["x.js"] }
              }
            }
            """);
        string[] allowed = ["Read", "mcp__alpha__memory_get", "mcp__alpha__memory_search"];

        var toml = CodexConfigToml.Build(rootToml: "", mcp, allowed, mcpHeaderSupport: true, _ => { });

        var expected = """
            [mcp_servers.alpha]
            url = "http://alpha:3100?agent=1"
            enabled_tools = ["memory_get", "memory_search"]

            [mcp_servers.gamma]
            url = "http://gamma:8083/mcp"
            http_headers = { "X-Quote" = "a\"b\\c", "X-Unicode" = "héllo ✓" }
            enabled_tools = []

            [mcp_servers.empty-headers]
            url = "http://empty:5"
            enabled_tools = []
            """.ReplaceLineEndings("\n") + "\n\n";
        Assert.Equal(expected, toml);
    }

    // ── the script ───────────────────────────────────────────────────────────

    private static readonly string[] Script = File.ReadAllLines(RepoPaths.Resolve("entrypoint.sh"));

    private static IEnumerable<string> ScriptCode => Script.Where(l => !l.TrimStart().StartsWith('#'));

    [Fact]
    public void Script_ReadsExactlyTheFactsTheBinaryPrints()
    {
        var marker = Array.IndexOf(Script, "# phleet:prepare-facts");
        Assert.True(marker >= 0, "the '# phleet:prepare-facts' marker is missing from entrypoint.sh");
        Assert.StartsWith("while IFS='=' read -r", Script[marker + 1]);

        var names = Script.Skip(marker + 1)
            .TakeWhile(l => !l.StartsWith("done", StringComparison.Ordinal))
            .Select(l => l.Trim())
            .Where(l => l.EndsWith(";;", StringComparison.Ordinal))
            .Select(l => l[..l.IndexOf(')')])
            .ToList();

        Assert.Equal(EntrypointPrepare.FactNames, names);
        // Each one assigns the variable of its own name, so a renamed fact cannot be read as another.
        foreach (var name in names)
            Assert.Contains(Script, l => l.Trim() == $"{name}) {name}=\"$_FACT_VALUE\" ;;");
    }

    [Fact]
    public void Script_BranchesOnExactlyTheLaunchableProviders()
    {
        var compared = ScriptCode
            .SelectMany(l => System.Text.RegularExpressions.Regex.Matches(l, "\"\\$PROVIDER\" !?= \"([^\"]*)\"").Select(m => m.Groups[1].Value))
            .ToHashSet(StringComparer.Ordinal);

        Assert.Equal(AgentProviders.All.ToHashSet(StringComparer.Ordinal), compared);
    }

    [Fact]
    public void Script_HoldsNoCopyOfWhatTheBinaryOwns()
    {
        var code = string.Join('\n', ScriptCode);

        Assert.DoesNotMatch(@"(^|[^A-Za-z_])(node|python3?) ", code);
        Assert.DoesNotContain("appsettings", code);
        Assert.DoesNotContain(SecretPlaceholders.Prefix, code);
        Assert.DoesNotContain(HostedModelProviders.KeyFilePath, code);
        Assert.DoesNotContain(HostedModelProviders.MissingSecretPlaceholder, code);
        Assert.DoesNotContain(CodexConfigToml.McpToolPrefix, code);
        Assert.DoesNotContain("mcp_servers", code);
        Assert.DoesNotContain("mcpServers", code);
    }

    [Fact]
    public void Script_RemovesTheReservedNamesBeforeItStartsAnything()
    {
        // The binary's one-shot mode is a child process like any other: it must be started only
        // after the reserved names have left the environment, and it is the first thing started.
        var marker = Array.IndexOf(Script, "# phleet:reserved-key-names");
        var unset = Array.FindIndex(Script, marker, l => l.Trim() == "unset \"$_HOSTED_VAR\"");
        var loopEnd = Array.FindIndex(Script, marker, l => l == "done");
        Assert.True(marker >= 0 && unset > marker && unset < loopEnd, "the reserved-name loop no longer unsets each name");

        var code = Script.Select((line, index) => (line, index)).Where(l => !l.line.TrimStart().StartsWith('#')).ToList();
        var firstCall = code.First(l => l.line.Contains("fleet_prepare ") && !l.line.StartsWith("fleet_prepare()", StringComparison.Ordinal)).index;
        Assert.True(firstCall > loopEnd, "fleet_prepare is called before the reserved names are unset");

        // Nothing between the top of the script and that loop's end starts a process: no command
        // substitution, no pipe, no external command.
        var before = code.Where(l => l.index < loopEnd).Select(l => l.line.Trim()).Where(l => l.Length > 0).ToList();
        Assert.All(before, line => Assert.True(
            line == "#!/bin/bash" || line == "set -u" || line.StartsWith("fleet_prepare() {", StringComparison.Ordinal)
            || line == "_RESERVED_NAMES=\"\"" || line.StartsWith("for _HOSTED_VAR in ", StringComparison.Ordinal)
            || line.StartsWith("printf -v ", StringComparison.Ordinal) || line == "unset \"$_HOSTED_VAR\""
            || line.StartsWith("_RESERVED_NAMES=\"${_RESERVED_NAMES}", StringComparison.Ordinal),
            $"unexpected line before the reserved names are gone: {line}"));

        // And the binary is started in exactly two ways: through fleet_prepare, and as PID 1.
        Assert.Equal(
            ["fleet_prepare() { dotnet Fleet.Agent.dll prepare \"$@\"; }", "exec dotnet Fleet.Agent.dll"],
            ScriptCode.Where(l => l.Contains("dotnet ")).Select(l => l.Trim()));
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    public async Task Script_PrepareChildrenDoNotReceiveTheReservedKey(string hosted)
    {
        if (OperatingSystem.IsWindows()) return; // The entrypoint is a Unix shell script.
        const string keyName = "ZAI_CODING_PLAN_API_KEY";
        const string keyValue = "example-hosted-key-value 0123";
        Directory.CreateDirectory(Path.Combine(_root, "run"));
        Write("bin/dotnet", """
            #!/bin/bash
            set -eu
            [[ $# == 3 && $1 == Fleet.Agent.dll && $2 == prepare ]]
            case "$3" in
                facts|config) env > "$HOME/$3.env" ;;
                *) exit 2 ;;
            esac
            if [[ $3 == facts ]]; then
                printf '%s\n' PROVIDER=codex "HOSTED_PROVIDER=$TEST_HOSTED" \
                    HOSTED_KEY_ENV=ZAI_CODING_PLAN_API_KEY "HOSTED_KEY_FILE=$HOME/run/key" \
                    'HOSTED_KEY_MISSING=<secret>' CLAUDE_LOCAL_MODEL=false GH_TOKEN_PLACEHOLDER=false
            fi
            """ + "\n");
        File.SetUnixFileMode(Path.Combine(_root, "bin/dotnet"),
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        // Run the real startup through prepare config, before Git setup or any network waits.
        var end = Array.IndexOf(Script, "# Git identity");
        Assert.True(end > 0, "entrypoint startup boundary not found");
        var startup = string.Join('\n', Script.Take(end)) + "\n";
        foreach (var path in new[] { "/root/", "/run/", "/usr/local/share/ca-certificates/", "/etc/ssh" })
            startup = startup.Replace(path, _root + path, StringComparison.Ordinal);
        Write("startup.sh", startup);

        var info = new ProcessStartInfo("/bin/bash")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        info.ArgumentList.Add(Path.Combine(_root, "startup.sh"));
        info.Environment.Clear();
        info.Environment["HOME"] = _root;
        info.Environment["PATH"] = Path.Combine(_root, "bin") + ":/usr/bin:/bin";
        info.Environment["TEST_HOSTED"] = hosted;
        info.Environment[keyName] = keyValue;
        using var shell = Process.Start(info)!;
        var output = shell.StandardOutput.ReadToEndAsync();
        var error = shell.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await shell.WaitForExitAsync(timeout.Token); }
        finally { if (!shell.HasExited) shell.Kill(entireProcessTree: true); }

        var log = (await output) + (await error);
        Assert.DoesNotContain(keyValue, log);
        Assert.True(shell.ExitCode == 0, log);
        foreach (var verb in new[] { "facts", "config" })
        {
            var childEnvironment = Read(verb + ".env");
            Assert.Contains($"TEST_HOSTED={hosted}", childEnvironment);
            Assert.DoesNotContain(keyName + "=", childEnvironment);
            Assert.DoesNotContain(keyValue, childEnvironment);
        }
    }

    // ── provider CLI warm-up (#800) ──────────────────────────────────────────

    [Theory]
    [InlineData("claude", "claude --version")]
    [InlineData("gemini", "agy --version")]
    [InlineData("codex", "")]
    public async Task Script_FetchesOnlyTheAgentsOwnProviderCliBeforeStarting(string provider, string expectedCalls)
    {
        if (OperatingSystem.IsWindows()) return; // The entrypoint is a Unix shell script.
        var run = await RunWarmup(provider, failingCli: null);
        Assert.True(run.ExitCode == 0, run.Output + run.Error);
        Assert.Contains("started", run.Output);
        var calls = File.Exists(Path.Combine(_root, "calls")) ? Read("calls").Trim() : "";
        Assert.Equal(expectedCalls, calls);
    }

    [Theory]
    [InlineData("claude", "claude")]
    [InlineData("gemini", "agy")]
    public async Task Script_DoesNotStartWhenTheProviderCliCannotBeFetched(string provider, string cli)
    {
        if (OperatingSystem.IsWindows()) return;
        var run = await RunWarmup(provider, failingCli: cli);
        Assert.Equal(1, run.ExitCode);
        Assert.Contains($"the pinned {cli} CLI could not be fetched or run", run.Error);
        Assert.DoesNotContain("started", run.Output);
    }

    /// <summary>The real warm-up lines, with stand-in CLIs that record each call.</summary>
    private async Task<PrepareRun> RunWarmup(string provider, string? failingCli)
    {
        var marker = Array.IndexOf(Script, "# phleet:provider-cli-warmup");
        Assert.True(marker >= 0, "the '# phleet:provider-cli-warmup' marker is missing from entrypoint.sh");
        var block = Script.Skip(marker).TakeWhile(l => l.Length > 0);
        foreach (var cli in new[] { "claude", "agy" })
        {
            Write($"bin/{cli}", $"#!/bin/bash\necho \"{cli} $*\" >> \"$HOME/calls\"\nexit {(cli == failingCli ? 1 : 0)}\n");
            File.SetUnixFileMode(Path.Combine(_root, "bin", cli),
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        Write("warmup.sh", $"set -u\nPROVIDER={provider}\n{string.Join('\n', block)}\necho started\n");

        var info = new ProcessStartInfo("/bin/bash")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        info.ArgumentList.Add(Path.Combine(_root, "warmup.sh"));
        info.Environment.Clear();
        info.Environment["HOME"] = _root;
        info.Environment["PATH"] = Path.Combine(_root, "bin") + ":/usr/bin:/bin";
        using var shell = Process.Start(info)!;
        var output = shell.StandardOutput.ReadToEndAsync();
        var error = shell.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await shell.WaitForExitAsync(timeout.Token); }
        finally { if (!shell.HasExited) shell.Kill(entireProcessTree: true); }
        return new PrepareRun(shell.ExitCode, await output, await error);
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private sealed record PrepareRun(int ExitCode, string Output, string Error)
    {
        public IReadOnlyList<string> OutputLines => Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    private PrepareRun Prepare(string verb)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = EntrypointPrepare.Run([verb, EntrypointPrepare.RootOption, _root], stdout, stderr, name => _environment.GetValueOrDefault(name));
        return new PrepareRun(exit, stdout.ToString(), stderr.ToString());
    }

    /// <summary>
    /// The configuration's own environment source reads the process, so a test of it has to set the
    /// process variable. The name is this test's alone and is cleared again.
    /// </summary>
    private PrepareRun PrepareWithProcessEnvironment(string name, string value, string verb)
    {
        Environment.SetEnvironmentVariable(name, value);
        try { return Prepare(verb); }
        finally { Environment.SetEnvironmentVariable(name, null); }
    }

    private void Appsettings(string json) => Write("app/appsettings.json", json);

    private void Write(string relative, string content)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
    }

    private string Read(string relative) => File.ReadAllText(Path.Combine(_root, relative));
}
