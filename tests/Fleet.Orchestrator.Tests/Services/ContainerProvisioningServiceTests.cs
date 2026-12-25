using System.Text.Json;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;

namespace Fleet.Orchestrator.Tests.Services;

public class ContainerProvisioningServiceTests
{
    // ── WithAgentParam ────────────────────────────────────────────────────────
    // Covers the idempotency invariant: any pre-existing query string is stripped
    // before ?agent= is appended, so re-provisioning an agent whose DB URL already
    // carries ?agent= (or any other query param) never produces a double-query URL.

    [Fact]
    public void WithAgentParam_NoQuery_LeavesUrl()
    {
        var result = ContainerProvisioningService.WithAgentParam(
            "http://fleet-memory:3100", "myagent");

        Assert.Equal("http://fleet-memory:3100", result);
    }

    [Fact]
    public void WithAgentParam_ExistingAgentQuery_RemovesCaller()
    {
        // This is the actual bug: re-provisioning an agent whose DB URL already
        // had ?agent=old produced http://...?agent=old?agent=new (malformed).
        var result = ContainerProvisioningService.WithAgentParam(
            "http://fleet-memory:3100?agent=old", "new");

        Assert.Equal("http://fleet-memory:3100", result);
    }

    [Fact]
    public void WithAgentParam_TrailingSlashAndQuery_StripsSlashAndQuery()
    {
        var result = ContainerProvisioningService.WithAgentParam(
            "http://fleet-memory:3100/?agent=old", "foo");

        Assert.Equal("http://fleet-memory:3100", result);
    }

    [Fact]
    public void WithAgentParam_PathSegmentsPreserved()
    {
        var result = ContainerProvisioningService.WithAgentParam(
            "http://fleet-temporal-bridge:3001/mcp", "adev");

        Assert.Equal("http://fleet-temporal-bridge:3001/mcp", result);
    }

    [Fact]
    public void WithAgentParam_UnrelatedQueryParams_Preserved()
    {
        // Only the obsolete caller parameter is removed.
        var result = ContainerProvisioningService.WithAgentParam(
            "http://fleet-telegram:3800/mcp?foo=bar&baz=qux", "myagent");

        Assert.Equal("http://fleet-telegram:3800/mcp?foo=bar&baz=qux", result);
    }

    [Fact]
    public void WithAgentParam_IdempotentOnAlreadyCorrectUrl()
    {
        // Calling WithAgentParam twice (simulate two reprovisions) yields the same URL.
        var once = ContainerProvisioningService.WithAgentParam(
            "http://fleet-memory:3100", "foo");
        var twice = ContainerProvisioningService.WithAgentParam(once, "foo");

        Assert.Equal(once, twice);
    }

    // ── NormalizeFleetMemoryMcpUrl: defensive strip ───────────────────────────
    // Ensures malformed FleetMemory:McpUrl values (from old config or misconfiguration)
    // are cleaned before being written to .mcp.json.

    [Theory]
    [InlineData("http://fleet-memory:3100/mcp",   "http://fleet-memory:3100")]  // canonical broken config
    [InlineData("http://fleet-memory:3100/mcp/",  "http://fleet-memory:3100")]  // trailing slash variant
    [InlineData("http://fleet-memory:3100/MCP",   "http://fleet-memory:3100")]  // case-insensitive
    [InlineData("http://fleet-memory:3100/",      "http://fleet-memory:3100")]  // root trailing slash
    [InlineData("http://fleet-memory:3100",       "http://fleet-memory:3100")]  // already correct — no-op
    public void NormalizeFleetMemoryMcpUrl_StripsMcpSuffix(string input, string expected)
    {
        var result = ContainerProvisioningService.NormalizeFleetMemoryMcpUrl(input);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("http://fleet-memory:3100/mcp/v1")]  // deeper path — left intact
    public void NormalizeFleetMemoryMcpUrl_PreservesNonTrailingMcpPath(string input)
    {
        var result = ContainerProvisioningService.NormalizeFleetMemoryMcpUrl(input);
        Assert.Equal(input, result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-url")]
    public void NormalizeFleetMemoryMcpUrl_InvalidInput_FallsBackToDefault(string? input)
    {
        var result = ContainerProvisioningService.NormalizeFleetMemoryMcpUrl(input);
        Assert.Equal("http://fleet-memory:3100", result);
    }

    // ── GenerateMcpJson: auto-inject transport and URL ────────────────────────
    // Agents with no explicit fleet-memory DB row must receive type=http (not sse)
    // and a URL with no /mcp segment in the auto-injected fleet-memory entry.

    private static (string type, string url) GetAutoInjectedFleetMemory(Agent agent, string mcpUrl)
    {
        var json = ContainerProvisioningService.GenerateMcpJson(agent, mcpUrl);
        var doc = System.Text.Json.JsonDocument.Parse(json);
        var server = doc.RootElement.GetProperty("mcpServers").GetProperty("fleet-memory");
        return (server.GetProperty("type").GetString()!, server.GetProperty("url").GetString()!);
    }

    [Fact]
    public void GenerateMcpJson_NoExplicitFleetMemoryRow_UsesHttpTransport()
    {
        // Agent with no explicit fleet-memory endpoint row → auto-inject must use type=http
        var agent = MinimalAgent("atester", "claude");
        var (type, _) = GetAutoInjectedFleetMemory(agent, "http://fleet-memory:3100");
        Assert.Equal("http", type);
    }

    [Fact]
    public void GenerateMcpJson_NoExplicitFleetMemoryRow_UrlHasNoMcpSegment()
    {
        // Auto-injected URL must not contain /mcp
        var agent = MinimalAgent("atester", "claude");
        var (_, url) = GetAutoInjectedFleetMemory(agent, "http://fleet-memory:3100");
        Assert.DoesNotContain("/mcp", url);
        Assert.DoesNotContain("agent=", url);
    }

    [Fact]
    public void GenerateMcpJson_BrokenMcpUrlConfig_StillProducesCorrectUrl()
    {
        // Defensive strip: even if McpUrl in config still has /mcp, normalization fixes it.
        var agent = MinimalAgent("atester", "claude");
        var (type, url) = GetAutoInjectedFleetMemory(agent,
            ContainerProvisioningService.NormalizeFleetMemoryMcpUrl("http://fleet-memory:3100/mcp"));
        Assert.Equal("http", type);
        Assert.DoesNotContain("/mcp", url);
    }

    [Fact]
    public void GenerateMcpJson_AgentWithoutJournalEndpoint_IsByteIdenticalToMain()
    {
        const string expected = """
            {
              "mcpServers": {
                "fleet-memory": {
                  "type": "http",
                  "url": "http://fleet-memory:3100"
                }
              }
            }
            """;

        var actual = ContainerProvisioningService.GenerateMcpJson(
            MinimalAgent("agolden", "claude"), "http://fleet-memory:3100");

        Assert.Equal(expected.ReplaceLineEndings("\n"), actual.ReplaceLineEndings("\n"));
    }

    // ── GenerateAppsettingsJson: provider MCP filter auto-grants ──────────────
    // entrypoint.sh reads AllowedTools from appsettings.json to generate Codex config.toml
    // enabled_tools and Antigravity mcp_config.json enabledTools. So the baseline grants
    // (memory_get, notify_cto) that GenerateSettingsJson injects for Claude must also appear
    // in AllowedTools for Codex and Gemini agents.

    private static List<string> GetAllowedTools(Agent agent, string ctoAgentName = "acto")
    {
        var json = ContainerProvisioningService.GenerateAppsettingsJson(agent, ctoAgentName);
        var doc = JsonDocument.Parse(json);
        return doc.RootElement
            .GetProperty("Agent")
            .GetProperty("AllowedTools")
            .EnumerateArray()
            .Select(e => e.GetString()!)
            .ToList();
    }

    private static Agent MinimalAgent(string name, string provider) => new()
    {
        Name = name,
        DisplayName = name,
        Role = "test",
        Model = "test-model",
        ContainerName = $"fleet-{name}",
        Provider = provider,
    };

    [Theory]
    [InlineData("codex")]
    [InlineData("gemini")]
    public void GenerateAppsettingsJson_ProviderWithMcpFilter_AutoGrantsBothBaselineTools(string provider)
    {
        var agent = MinimalAgent("agent1", provider);
        var tools = GetAllowedTools(agent, "agent-cto");

        Assert.Contains("mcp__fleet-memory__memory_get", tools);
        Assert.Contains("mcp__fleet-temporal__notify_cto", tools);
    }

    [Theory]
    [InlineData("codex")]
    [InlineData("gemini")]
    public void GenerateAppsettingsJson_CtoProviderWithMcpFilter_GetsMemoryGetButNotNotifyCto(string provider)
    {
        // CTO self-loop guard: notify_cto is not granted to the CTO agent itself.
        var agent = MinimalAgent("agent-cto", provider);
        var tools = GetAllowedTools(agent, "agent-cto");

        Assert.Contains("mcp__fleet-memory__memory_get", tools);
        Assert.DoesNotContain("mcp__fleet-temporal__notify_cto", tools);
    }

    [Theory]
    [InlineData("claude")]
    public void GenerateAppsettingsJson_NonFilteredProvider_NoAutoGrantsInAllowedTools(string provider)
    {
        // Claude gets its baseline grants via settings.json (GenerateSettingsJson).
        var agent = MinimalAgent("agent1", provider);
        var tools = GetAllowedTools(agent, "agent-cto");

        Assert.DoesNotContain("mcp__fleet-memory__memory_get", tools);
        Assert.DoesNotContain("mcp__fleet-temporal__notify_cto", tools);
    }

    [Theory]
    [InlineData("codex")]
    [InlineData("gemini")]
    public void GenerateAppsettingsJson_ProviderWithMcpFilter_NoDuplication_WhenToolAlreadyPresent(string provider)
    {
        // If the tool is already in the DB list, don't add it a second time.
        var agent = MinimalAgent("agent1", provider);
        agent.Tools.Add(new AgentTool { ToolName = "mcp__fleet-memory__memory_get", IsEnabled = true, AgentId = 0 });

        var tools = GetAllowedTools(agent, "agent-cto");

        Assert.Single(tools, t => t == "mcp__fleet-memory__memory_get");
    }

    [Fact]
    public void GenerateAppsettingsJson_GeminiAgent_CanonicalizesMixedCaseBaselineGrants()
    {
        var agent = MinimalAgent("agent1", "gemini");
        agent.Tools.Add(new AgentTool { ToolName = "mcp__fleet-memory__MEMORY_GET", IsEnabled = true, AgentId = 0 });
        agent.Tools.Add(new AgentTool { ToolName = "MCP__FLEET-TEMPORAL__Notify_Cto", IsEnabled = true, AgentId = 0 });

        var tools = GetAllowedTools(agent, "agent-cto");

        Assert.Equal("mcp__fleet-memory__memory_get", Assert.Single(tools, t => string.Equals(t, "mcp__fleet-memory__memory_get", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal("mcp__fleet-temporal__notify_cto", Assert.Single(tools, t => string.Equals(t, "mcp__fleet-temporal__notify_cto", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void GenerateAppsettingsJson_GeminiCtoAgent_CanonicalizesMemoryGetWithoutAutoGrantingNotifyCto()
    {
        var agent = MinimalAgent("agent-cto", "gemini");
        agent.Tools.Add(new AgentTool { ToolName = "MCP__FLEET-MEMORY__MEMORY_GET", IsEnabled = true, AgentId = 0 });
        agent.Tools.Add(new AgentTool { ToolName = "mcp__fleet-memory__memory_get", IsEnabled = true, AgentId = 0 });

        var tools = GetAllowedTools(agent, "agent-cto");

        Assert.Equal("mcp__fleet-memory__memory_get", Assert.Single(tools, t => string.Equals(t, "mcp__fleet-memory__memory_get", StringComparison.OrdinalIgnoreCase)));
        Assert.DoesNotContain(tools, t => string.Equals(t, "mcp__fleet-temporal__notify_cto", StringComparison.OrdinalIgnoreCase));
    }

    // ── #335: hosted-provider flags and the codex credential bind ─────────────

    private static (bool Hosted, JsonElement KeyEnv) GetHostedFlags(Agent agent)
    {
        var doc = JsonDocument.Parse(ContainerProvisioningService.GenerateAppsettingsJson(agent, "acto"));
        var a = doc.RootElement.GetProperty("Agent");
        return (a.GetProperty("HostedProvider").GetBoolean(), a.GetProperty("HostedProviderKeyEnv").Clone());
    }

    [Theory]
    [InlineData("codex", "zai/glm-5.3", true, "ZAI_CODING_PLAN_API_KEY")]
    [InlineData("codex", "acme/x", false, null)]
    [InlineData("codex", "gpt-5.4", false, null)]
    [InlineData("codex", "ollama/gpt-oss:20b", false, null)]
    [InlineData("claude", "zai/glm-5.3", false, null)]
    public void GenerateAppsettingsJson_EmitsHostedProviderFlags(
        string provider, string model, bool expectedHosted, string? expectedKeyEnv)
    {
        var agent = MinimalAgent("ahosted", provider);
        agent.Model = model;

        var (hosted, keyEnv) = GetHostedFlags(agent);

        Assert.Equal(expectedHosted, hosted);
        if (expectedKeyEnv is null)
            Assert.Equal(JsonValueKind.Null, keyEnv.ValueKind);
        else
            Assert.Equal(expectedKeyEnv, keyEnv.GetString());
    }

    [Theory]
    [InlineData("zai/glm-5.3", false)]
    [InlineData("acme/x", true)]
    [InlineData("gpt-5.4", true)]
    public void BuildBinds_HostedCodexAgent_GetsNoCodexCredentialBind(string model, bool expectBind)
    {
        var baseDir = Path.Combine(Path.GetTempPath(), $"prov-{Guid.NewGuid():N}");
        Directory.CreateDirectory(baseDir);
        try
        {
            File.WriteAllText(Path.Combine(baseDir, ".codex-credentials.json"), "{}");
            var agent = MinimalAgent("ahosted", "codex");
            agent.Model = model;

            var binds = ContainerProvisioningService.BuildBinds(agent, baseDir);

            Assert.Equal(expectBind, binds.Any(b => b.Contains(".codex-credentials.json", StringComparison.Ordinal)));
            // Everything else a codex agent needs is still mounted.
            Assert.Contains(binds, b => b.EndsWith(":/root/.codex", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(baseDir, recursive: true);
        }
    }

    // ── BuildBinds: MountDockerSock flag ─────────────────────────────────────
    // Verifies the exact security invariant introduced by #186: docker.sock is
    // mounted only when the agent's MountDockerSock flag is true.

    [Fact]
    public void BuildBinds_MountDockerSockTrue_IncludesDockerSockBind()
    {
        var agent = MinimalAgent("adev", "claude");
        agent.MountDockerSock = true;

        var binds = ContainerProvisioningService.BuildBinds(agent, "/fake/base");

        Assert.Contains("/var/run/docker.sock:/var/run/docker.sock", binds);
    }

    [Fact]
    public void BuildBinds_MountDockerSockFalse_ExcludesDockerSockBind()
    {
        var agent = MinimalAgent("acanary", "claude");
        agent.MountDockerSock = false;

        var binds = ContainerProvisioningService.BuildBinds(agent, "/fake/base");

        Assert.DoesNotContain("/var/run/docker.sock:/var/run/docker.sock", binds);
    }

    // ── #340: Claude local model mode ────────────────────────────────────────

    private const string LocalUrl = "http://inference-host:11434";

    private static Agent LocalAgent(string? baseUrl = LocalUrl)
    {
        var agent = MinimalAgent("alocal", "claude");
        agent.Model = "qwen3.8:27b-agent";
        agent.LocalBaseUrl = baseUrl;
        return agent;
    }

    private static List<string> BindsWithAllHostCredentialFiles(Agent agent)
    {
        var baseDir = Path.Combine(Path.GetTempPath(), $"prov-{Guid.NewGuid():N}");
        Directory.CreateDirectory(baseDir);
        try
        {
            foreach (var file in new[] { ".claude-credentials.json", ".codex-credentials.json", ".gemini-credentials.json" })
                File.WriteAllText(Path.Combine(baseDir, file), "{}");
            return ContainerProvisioningService.BuildBinds(agent, baseDir);
        }
        finally
        {
            Directory.Delete(baseDir, recursive: true);
        }
    }

    // The binds main produced for MinimalAgent("agolden", provider) with every host credential file
    // present, captured from main at 9a2b6cc.
    private static string[] MainBinds(string credentialBind) =>
    [
        "./workspaces/fleet-agolden:/workspace",
        "./workspaces/fleet-agolden/.generated/projects:/app/projects:ro",
        "./workspaces/fleet-agolden/.generated/appsettings.json:/app/appsettings.json:ro",
        "./workspaces/fleet-agolden/claude:/root/.claude",
        "./workspaces/fleet-agolden/.generated/settings.json:/root/.claude/settings.json:ro",
        "./workspaces/fleet-agolden/codex:/root/.codex",
        "./workspaces/fleet-agolden/.generated/.mcp.json:/workspace/.mcp.json:ro",
        "./workspaces/fleet-agolden/.generated/roles:/app/roles:ro",
        "./agent-skills/fleet-agolden:/app/skills:ro",
        credentialBind,
    ];

    [Fact]
    public void BuildBinds_LocalClaudeAgent_GetsNoClaudeCredentialBind_EvenWhenTheHostFileExists()
    {
        var binds = BindsWithAllHostCredentialFiles(LocalAgent());

        Assert.DoesNotContain(binds, b => b.Contains(".claude-credentials.json", StringComparison.Ordinal));
        Assert.DoesNotContain(binds, b => b.Contains("/root/.claude-host", StringComparison.Ordinal));
        // Everything else a claude agent needs is still mounted.
        Assert.Contains(binds, b => b.EndsWith(":/root/.claude", StringComparison.Ordinal));
        Assert.Contains(binds, b => b.EndsWith(":/root/.claude/settings.json:ro", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("claude", "./.claude-credentials.json:/root/.claude-host/.credentials.json:ro")]
    [InlineData("codex", "./.codex-credentials.json:/root/.codex-host/auth.json:ro")]
    public void BuildBinds_AgentsWithoutTheField_EqualMain(string provider, string credentialBind)
    {
        var binds = BindsWithAllHostCredentialFiles(MinimalAgent("agolden", provider));

        // #460: codex agents gain exactly the read-only codex-root.toml bind; nothing else changes.
        var codexRoot = ContainerProvisioningService.CodexRootTomlBind("fleet-agolden");
        Assert.Equal(provider == "codex" ? 1 : 0, binds.Count(b => b == codexRoot));
        Assert.Equal(MainBinds(credentialBind), binds.Where(b => b != codexRoot));
        // The Antigravity CLI's home is a gemini agent's alone.
        Assert.DoesNotContain(binds, b => b.Contains("/root/.gemini", StringComparison.Ordinal));
    }

    [Fact]
    public void GeminiMountsPersistentHomeAndHostOAuthToken()
    {
        var binds = BindsWithAllHostCredentialFiles(MinimalAgent("agolden", "gemini"));
        Assert.Contains("./workspaces/fleet-agolden/gemini:/root/.gemini", binds);
        Assert.Contains("./.gemini-credentials.json:/root/.gemini-host/antigravity-oauth-token:ro", binds);
        Assert.DoesNotContain(binds, b => b.Contains("oauth_creds", StringComparison.Ordinal));
        Assert.DoesNotContain(binds, b => b.Contains(".claude-credentials.json", StringComparison.Ordinal));
        Assert.DoesNotContain(binds, b => b.Contains(".codex-credentials.json", StringComparison.Ordinal));
    }

    // GenerateAppsettingsJson for MinimalAgent("agolden", "claude") on main at 9a2b6cc, verbatim.
    private const string MainClaudeAppsettings = """
        {
          "Agent": {
            "Name": "agolden",
            "ContainerName": "fleet-agolden",
            "Role": "test",
            "Model": "test-model",
            "Provider": "claude",
            "Projects": [],
            "AllowedTools": [],
            "PermissionMode": "acceptEdits",
            "MaxTurns": 50,
            "WorkDir": "/workspace",
            "ProactiveIntervalMinutes": 0,
            "GroupListenMode": "mention",
            "GroupDebounceSeconds": 15,
            "WarmupTimeoutSeconds": 60,
            "ShortName": "",
            "ShowStats": true,
            "PrefixMessages": false,
            "FormattingMode": 0,
            "SuppressToolMessages": false,
            "Effort": null,
            "JsonSchema": null,
            "AgentsJson": null,
            "CodexSandboxMode": null,
            "HostedProvider": false,
            "HostedProviderKeyEnv": null,
            "InstructionOrder": []
          },
          "Telegram": {
            "AllowedUserIds": [],
            "AllowedGroupIds": [],
            "SendOnly": false,
            "CanReceiveChatRequests": false,
            "RequestReceivedMessage": null
          }
        }
        """;

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    public void GenerateAppsettingsJson_AgentsWithoutTheField_DifferFromMainOnlyByOneNullLine(string provider)
    {
        const string addedLine = "    \"AnthropicBaseUrl\": null,\n";
        var expectedMain = MainClaudeAppsettings.Replace("\"Provider\": \"claude\"", $"\"Provider\": \"{provider}\"");
        if (provider == "codex")
            expectedMain = expectedMain.Replace("\"AllowedTools\": [],",
                "\"AllowedTools\": [\n      \"mcp__fleet-memory__memory_get\",\n      \"mcp__fleet-temporal__notify_cto\"\n    ],");

        var json = ContainerProvisioningService.GenerateAppsettingsJson(MinimalAgent("agolden", provider), "acto")
            .ReplaceLineEndings("\n");

        Assert.Equal(1, json.Split(addedLine).Length - 1);
        Assert.Equal(expectedMain.ReplaceLineEndings("\n"), json.Replace(addedLine, ""));
    }

    [Theory]
    [InlineData("http://inference-host:11434", "http://inference-host:11434")]
    [InlineData("HTTP://Inference-Host:11434/", "http://inference-host:11434")]
    public void GenerateAppsettingsJson_LocalAgent_EmitsTheCanonicalBaseUrl(string stored, string emitted)
    {
        var doc = JsonDocument.Parse(ContainerProvisioningService.GenerateAppsettingsJson(LocalAgent(stored), "acto"));

        Assert.Equal(emitted, doc.RootElement.GetProperty("Agent").GetProperty("AnthropicBaseUrl").GetString());
    }

    [Fact]
    public void GenerateAppsettingsJson_LocalAgent_NeverCarriesThePlaceholderToken()
    {
        var json = ContainerProvisioningService.GenerateAppsettingsJson(LocalAgent(), "acto");

        Assert.DoesNotContain(Fleet.Shared.ClaudeLocalModel.PlaceholderAuthToken, json);
    }

    [Theory]
    // V1 — a hand-edited row: the field left behind on a provider change.
    [InlineData("codex", "qwen3.8:27b-agent", LocalUrl, null, "must be ollama/<tag> or lmstudio/<tag>")]
    // V2, V3
    [InlineData("claude", "qwen3.8:27b-agent", "http://inference-host:11434/v1", null, "has a path")]
    [InlineData("claude", "qwen3.8:27b-agent", "  ", null, "has surrounding whitespace")]
    [InlineData("claude", "qwen3.8:27b-agent", "http://127.0.0.1:11434", null, "is the container")]
    // V4–V7
    [InlineData("claude", "qwen 27b", LocalUrl, null, "not allowed in a CLI argument")]
    [InlineData("claude", "sonnet", LocalUrl, null, "is a Claude model id")]
    [InlineData("claude", "lmstudio/qwen3", LocalUrl, null, "selects the codex path")]
    [InlineData("claude", "qwen3.8:27b-agent", LocalUrl, "high", "must be empty (model default, sent as xhigh), off, low, medium or xhigh")]
    [InlineData("claude", "qwen3.8:27b-agent", LocalUrl, "max", "must be empty (model default, sent as xhigh), off, low, medium or xhigh")]
    public void GenerateAppsettingsJson_RefusesAnInvalidLocalConfig(
        string provider, string model, string baseUrl, string? effort, string expected)
    {
        var agent = MinimalAgent("alocal", provider);
        agent.Model = model;
        agent.LocalBaseUrl = baseUrl;
        agent.Effort = effort;

        var ex = Assert.Throws<InvalidOperationException>(
            () => ContainerProvisioningService.GenerateAppsettingsJson(agent, "acto"));

        Assert.Contains("alocal", ex.Message);
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public void GenerateAppsettingsJson_V8_CloudClaudeOff_Refuses()
    {
        var agent = MinimalAgent("acloud", "claude");
        agent.Model = "claude-sonnet-5";
        agent.Effort = "off";

        var ex = Assert.Throws<InvalidOperationException>(
            () => ContainerProvisioningService.GenerateAppsettingsJson(agent, "cto-agent"));

        Assert.Contains("applies only to local Claude models", ex.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("off")]
    [InlineData("low")]
    [InlineData("medium")]
    [InlineData("xhigh")]
    public void GenerateAppsettingsJson_LocalThinkingVocabulary_Generates(string? effort)
    {
        var agent = LocalAgent();
        agent.Effort = effort;

        // Effort is already emitted by the generator; presence is the assert (byte-identity for
        // null is covered by the #340 fixtures).
        var json = ContainerProvisioningService.GenerateAppsettingsJson(agent, "cto-agent");
        Assert.Contains("\"Effort\"", json);
    }

    [Theory]
    [InlineData("/root/.claude/.credentials.json")]
    [InlineData("/root/.claude-host/.credentials.json")]
    [InlineData("/root/.claude.json")]
    public void GenerateAppsettingsJson_LocalAgent_RefusesAClaudeCredentialMount(string mountPath)
    {
        var agent = LocalAgent();
        agent.CredentialMounts.Add(new AgentCredentialMount
        {
            MountPath = mountPath,
            CredentialFile = new CredentialFile { Name = "c", FileName = "c", FilePath = "/tmp/c" },
        });

        var ex = Assert.Throws<InvalidOperationException>(
            () => ContainerProvisioningService.GenerateAppsettingsJson(agent, "acto"));

        Assert.Contains(mountPath, ex.Message);
    }

    [Fact]
    public void GenerateAppsettingsJson_LocalAgent_AllowsAnUnrelatedCredentialMount()
    {
        var agent = LocalAgent();
        agent.CredentialMounts.Add(new AgentCredentialMount
        {
            MountPath = "/workspace/.ssh/server.key",
            CredentialFile = new CredentialFile { Name = "k", FileName = "k", FilePath = "/tmp/k" },
        });

        ContainerProvisioningService.GenerateAppsettingsJson(agent, "acto");
    }

    private static AgentCredentialMount Mount(string mountPath) => new()
    {
        MountPath = mountPath,
        CredentialFile = new CredentialFile { Name = "c", FileName = "c", FilePath = "/tmp/c" },
    };

    [Theory]
    [InlineData("pi")]
    [InlineData("foo")]
    [InlineData("Claude")]
    [InlineData("GEMINI")]
    [InlineData(" pi")]
    public void BuildBinds_AnUnknownProvider_RaisesPV1_InsteadOfMountingClaudeCredentials(string provider)
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => BindsWithAllHostCredentialFiles(MinimalAgent("afoo", provider)));

        Assert.Equal($"Unknown provider '{provider}'; use claude, codex or gemini.", ex.Message);
    }

    [Fact]
    public void BuildBinds_AnEmptyProvider_IsStillClaude()
    {
        var binds = BindsWithAllHostCredentialFiles(MinimalAgent("agolden", ""));

        Assert.Equal(MainBinds("./.claude-credentials.json:/root/.claude-host/.credentials.json:ro"), binds);
    }

    [Theory]
    [InlineData("claude", "claude-opus-5-5", null, null)]
    [InlineData("claude", "qwen3.8-flash-next", "http://inference-host:8000", "xhigh")]
    [InlineData("codex", "ollama/qwen3.8-flash-next", "http://inference-host:8000", "none")]
    [InlineData("codex", "zai/glm-5.3", null, "high")]
    [InlineData("", "claude-opus-5-5", null, null)]
    public void DescribeProviderPreflightFault_IgnoresEveryOtherProvider_EvenWithACredentialMount(
        string provider, string model, string? url, string? effort)
    {
        // Claude and codex keep their own local-model provisioning path.
        var agent = MinimalAgent("aother", provider);
        agent.Model = model;
        agent.LocalBaseUrl = url;
        agent.Effort = effort;
        agent.ContextWindow = 4_096;
        agent.CredentialMounts.Add(Mount("/root/.codex-host/auth.json"));

        Assert.Null(ContainerProvisioningService.DescribeProviderPreflightFault(agent));
    }
}
