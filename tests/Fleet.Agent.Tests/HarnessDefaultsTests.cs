using Fleet.Shared;

namespace Fleet.Agent.Tests;

/// <summary>
/// #460 Part 1 and 3b: <see cref="HarnessDefaults.Build"/> returns exactly the per-mode table values
/// (AC-U1), the clamp rule (AC-U2), the <c>--tools</c> kept set and name rule (AC-U4), the env
/// additions (AC-U5), and merges <c>harnessExtra</c> by the precedence rules (AC-X2). The snapshot
/// cases list every entry, so any added or removed default fails here.
/// </summary>
public sealed class HarnessDefaultsTests
{
    private const string Url = "http://inference-host:11434";
    private static readonly string[] SixFileTools = ["Read", "Grep", "Glob", "Write", "Edit", "Bash"];

    private static HarnessPlan Codex(bool local, int? window = null, string? extra = null) =>
        HarnessDefaults.Build(new HarnessInput
        {
            Provider = "codex", Local = local, ContextWindow = window, HarnessExtra = extra,
            AllowedTools = ["mcp__fleet-memory__memory_get"],
        });

    private static HarnessPlan Claude(bool local, IReadOnlyList<string>? tools = null, int? window = null,
        string? extra = null, string? effort = null) =>
        HarnessDefaults.Build(new HarnessInput
        {
            Provider = "claude", Local = local, ContextWindow = window, HarnessExtra = extra,
            AllowedTools = tools ?? SixFileTools,
            LocalBaseUrl = local ? Url : null, Model = local ? "qwen3.8:27b" : "claude-opus-5-5", Effort = effort,
        });

    private static (string, object)[] Thread(HarnessPlan plan) =>
        plan.CodexThreadConfig!.Select(s => (s.Name, s.Value)).ToArray();

    private const string RootToml =
        "check_for_update_on_startup = false\n\n[analytics]\nenabled = false\n\n[history]\npersistence = \"none\"\n";

    // ── AC-U1: the table values, per harness and mode ─────────────────────────────────────────────

    [Fact]
    public void CodexCloud_IsExactlyTheTable()
    {
        var plan = Codex(local: false, window: 131_072);

        Assert.Equal(("codex", "cloud"), (plan.Provider, plan.Mode));
        Assert.Equal(RootToml, plan.CodexRootToml);
        Assert.Equal(
            [("features.apps", false), ("features.remote_plugin", false), ("features.skill_mcp_dependency_install", false)],
            Thread(plan));
        Assert.Null(plan.ClaudeArgs);
        Assert.Null(plan.ClaudeEnv);
        Assert.Equal((HarnessDefaults.ExtraNone, null), (plan.ExtraState, plan.ExtraReason));
    }

    [Fact]
    public void CodexLocal_IsExactlyTheTable()
    {
        var plan = Codex(local: true, window: 131_072);

        Assert.Equal("local", plan.Mode);
        Assert.Equal(RootToml, plan.CodexRootToml);
        Assert.Equal(
        [
            ("web_search", "disabled"), ("features.view_image", false), ("model_reasoning_summary", "none"),
            ("tool_output_token_limit", 8192), ("features.apps", false), ("features.remote_plugin", false),
            ("features.skill_mcp_dependency_install", false),
        ], Thread(plan));
    }

    [Fact]
    public void CodexHosted_IsCloud()
    {
        // A hosted provider (zai/) has no local server URL, so the caller passes Local = false.
        Assert.Equal(Codex(local: false).PlanSha256, Codex(local: false, window: 65_536).PlanSha256);
        Assert.Equal("cloud", Codex(local: false).Mode);
    }

    [Fact]
    public void ClaudeCloud_IsExactlyTheTable()
    {
        var plan = Claude(local: false, window: 131_072);

        Assert.Equal(("claude", "cloud"), (plan.Provider, plan.Mode));
        Assert.Null(plan.CodexRootToml);
        Assert.Null(plan.CodexThreadConfig);
        // No --tools: the agent keeps every built-in unless harnessExtra narrows it.
        Assert.Equal(["--exclude-dynamic-system-prompt-sections", "--strict-mcp-config"], plan.ClaudeArgs);
        Assert.Equal([new("CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC", "1")], plan.ClaudeEnv);
    }

    [Fact]
    public void ClaudeLocal_IsExactlyTheTable()
    {
        var plan = Claude(local: true, window: 131_072, effort: "off");

        Assert.Equal("local", plan.Mode);
        Assert.Equal(
        [
            "--disallowedTools", "WebSearch",
            "--exclude-dynamic-system-prompt-sections", "--strict-mcp-config",
        ], plan.ClaudeArgs);
    }

    // ── AC-U2: the clamp, and absence when the window is unset ─────────────────────────────────────

    [Theory]
    [InlineData(32_768, 4_000)]
    [InlineData(131_072, 8_192)]
    [InlineData(1_048_576, 25_000)]
    public void OutputLimits_Clamp(int window, int expected)
    {
        Assert.Contains(("tool_output_token_limit", (object)expected), Thread(Codex(local: true, window: window)));
        Assert.Contains(new KeyValuePair<string, string>("MAX_MCP_OUTPUT_TOKENS", expected.ToString()),
            Claude(local: true, window: window).ClaudeEnv!);
    }

    [Fact]
    public void OutputLimits_AreAbsentWhenTheWindowIsUnset()
    {
        Assert.DoesNotContain(Thread(Codex(local: true)), s => s.Item1 == "tool_output_token_limit");
        Assert.DoesNotContain(Claude(local: true).ClaudeEnv!, e => e.Key == "MAX_MCP_OUTPUT_TOKENS");
        Assert.Null(HarnessDefaults.OutputTokenLimit(null));
    }

    // ── AC-U4: --tools — only from an explicit harnessExtra line ──────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Tools_TheSixBinderDefaults_AreNoRestriction(bool local)
    {
        // An agent whose bound AllowedTools is exactly the six defaults keeps every built-in.
        var plan = Claude(local, tools: HarnessDefaults.AgentDefaultAllowedTools.ToArray());

        Assert.DoesNotContain("--tools", plan.ClaudeArgs!);
        Assert.Empty(plan.Notes);
    }

    [Theory]
    [InlineData]
    [InlineData("mcp__fleet-memory__memory_search", "mcp__fleet-temporal__notify_cto")]
    [InlineData("Read", "Write", "Edit", "Bash", "Glob", "Grep", "WebFetch", "NotebookEdit", "Bash(git *)")]
    public void Tools_AllowedToolsAloneNeverNarrow(params string[] tools)
    {
        Assert.DoesNotContain("--tools", Claude(local: false, tools: tools).ClaudeArgs!);
    }

    [Fact]
    public void Tools_ExtraNarrows_KeepingTheKeptSet_TheAllowedBuiltIns_AndTheNames_WithANote()
    {
        var plan = Claude(local: true, tools: ["Bash(git *)", "Bash(npm test)", "Read", "mcp__fleet-memory__*", "Read", "Agent"],
            extra: "--tools NotebookEdit,Read");

        Assert.Equal("Agent,Task,ToolSearch,Skill,TodoWrite,TaskStop,SendMessage,Bash,Read,NotebookEdit", plan.ClaudeArgs![1]);
        Assert.Empty(plan.Replaced);
        Assert.StartsWith("harnessExtra line 1: '--tools' narrows this agent's built-in tools", Assert.Single(plan.Notes));
    }

    [Fact]
    public void Tools_ExtraNarrowing_NeverDropsAKeptOrAllowedName_InEitherMode()
    {
        foreach (var local in new[] { false, true })
        {
            var names = Claude(local, SixFileTools, extra: "--tools Edit").ClaudeArgs![1].Split(',');
            Assert.Superset(HarnessDefaults.KeptTools.ToHashSet(), names.ToHashSet());
            Assert.Superset(SixFileTools.ToHashSet(), names.ToHashSet());
            Assert.Equal(!local, names.Contains("WebFetch") && names.Contains("WebSearch"));
        }
    }

    [Fact]
    public void Tools_InputOrderDoesNotChangeThePlan()
    {
        Assert.Equal(Claude(false, ["Read", "Bash"], extra: "--tools Edit").PlanSha256,
            Claude(false, ["Bash", "Read"], extra: "--tools Edit").PlanSha256);
    }

    // ── AC-U5: env ─────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void LocalEnv_KeepsEveryCurrentEntry_ThenAddsTheTwoDefaults()
    {
        var current = ClaudeLocalModel.BuildEnvironment(Url, "qwen3.8:27b", "off");

        var env = Claude(local: true, window: 131_072, effort: "off").ClaudeEnv!;

        Assert.Equal(
            [.. current, new("CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC", "1"), new("MAX_MCP_OUTPUT_TOKENS", "8192")],
            env);
    }

    // ── AC-X2: precedence ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public void CodexExtra_ReplacesTheDefault_AndLandsInTheRightPart()
    {
        var plan = Codex(local: true, window: 131_072,
            extra: "tool_output_token_limit = 12000\nhistory.persistence = \"save-all\"\n# note\n\nweb_search = \"disabled\"");

        Assert.Contains(("tool_output_token_limit", (object)12_000), Thread(plan));
        Assert.Contains("[history]\npersistence = \"save-all\"\n", plan.CodexRootToml);
        Assert.Equal(["tool_output_token_limit", "history.persistence", "web_search"], plan.Replaced);
        Assert.Equal(HarnessDefaults.ExtraApplied, plan.ExtraState);
    }

    [Fact]
    public void CodexExtra_ANewKeyIsAdded()
    {
        var plan = Codex(local: false, extra: "web_search = \"disabled\"\nmodel_reasoning_summary = \"concise\"");

        Assert.Equal(
        [
            ("features.apps", false), ("features.remote_plugin", false), ("features.skill_mcp_dependency_install", false),
            ("web_search", "disabled"), ("model_reasoning_summary", "concise"),
        ], Thread(plan));
        Assert.Empty(plan.Replaced);
    }

    [Fact]
    public void RootToml_KeepsRootKeysBeforeAnyTable()
    {
        var plan = Codex(local: false, extra: "analytics.enabled = true\ncheck_for_update_on_startup = true");

        Assert.Equal(
            "check_for_update_on_startup = true\n\n[analytics]\nenabled = true\n\n[history]\npersistence = \"none\"\n",
            plan.CodexRootToml);
    }

    [Fact]
    public void ClaudeExtra_EnvReplacesTheDefault_AndANewNameIsAdded()
    {
        var local = Claude(local: true, window: 131_072, extra: "MAX_MCP_OUTPUT_TOKENS=12000\nCLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=0");
        Assert.Contains(new KeyValuePair<string, string>("MAX_MCP_OUTPUT_TOKENS", "12000"), local.ClaudeEnv!);
        Assert.Contains(new KeyValuePair<string, string>("CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC", "0"), local.ClaudeEnv!);
        Assert.Equal(["MAX_MCP_OUTPUT_TOKENS", "CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"], local.Replaced);

        var cloud = Claude(local: false, extra: "MAX_MCP_OUTPUT_TOKENS=12000");
        Assert.Equal([new("CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC", "1"), new("MAX_MCP_OUTPUT_TOKENS", "12000")], cloud.ClaudeEnv);
        Assert.Empty(cloud.Replaced);
    }

    [Fact]
    public void ClaudeExtra_CloudMayDisableWebSearch_AndRemoveTheDynamicSectionsFlag()
    {
        var plan = Claude(local: false, extra: "--disallowedTools WebSearch\n!--exclude-dynamic-system-prompt-sections");

        Assert.Equal(["--disallowedTools", "WebSearch", "--strict-mcp-config"], plan.ClaudeArgs);
        Assert.Equal(["--exclude-dynamic-system-prompt-sections"], plan.Replaced);
    }

    // ── #467: --disable-slash-commands, opt-in per agent ───────────────────────────────────────────

    [Fact]
    public void DisableSlashCommands_IsAddedToTheArgs_InEitherMode_AndChangesThePlan()
    {
        var cloud = Claude(local: false, extra: "--disable-slash-commands");
        Assert.Equal(["--disable-slash-commands", "--exclude-dynamic-system-prompt-sections", "--strict-mcp-config"], cloud.ClaudeArgs);

        var local = Claude(local: true, window: 131_072, extra: "--disable-slash-commands");
        Assert.Equal(
        [
            "--disallowedTools", "WebSearch", "--disable-slash-commands",
            "--exclude-dynamic-system-prompt-sections", "--strict-mcp-config",
        ], local.ClaudeArgs);

        foreach (var (plan, defaults) in new[] { (cloud, Claude(local: false)), (local, Claude(local: true, window: 131_072)) })
        {
            Assert.Equal(HarnessDefaults.ExtraApplied, plan.ExtraState);
            Assert.Empty(plan.Replaced);
            Assert.Equal(defaults.ClaudeEnv, plan.ClaudeEnv);
            Assert.NotEqual(defaults.PlanSha256, plan.PlanSha256);
        }
    }

    [Theory]
    [InlineData(false, "--disable-slash-commands")]
    [InlineData(true, "--disable-slash-commands")]
    [InlineData(false, "--tools Workflow\n--disable-slash-commands")]
    public void DisableSlashCommands_WithWorkflowKept_AddsANote(bool local, string extra)
    {
        var line = extra.Split('\n').ToList().IndexOf("--disable-slash-commands") + 1;
        var note = Assert.Single(Claude(local, extra: extra).Notes, n => n.Contains("Workflow description"));

        Assert.StartsWith($"harnessExtra line {line}: '--disable-slash-commands' with the Workflow tool kept", note);
        Assert.EndsWith("add a '--tools' line that leaves out Workflow.", note);
    }

    [Fact]
    public void DisableSlashCommands_WithWorkflowKeptThroughAllowedTools_AddsANote()
    {
        var plan = Claude(local: true, tools: [.. SixFileTools, "Workflow"], extra: "--tools WebFetch\n--disable-slash-commands");

        Assert.Contains("Workflow", plan.ClaudeArgs![1].Split(','));
        Assert.Single(plan.Notes, n => n.Contains("Workflow description"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DisableSlashCommands_WithAToolsLineThatDropsWorkflow_HasNoNote(bool local)
    {
        var plan = Claude(local, extra: "--tools WebFetch\n--disable-slash-commands");

        Assert.DoesNotContain("Workflow", plan.ClaudeArgs![1].Split(','));
        Assert.Contains("--disable-slash-commands", plan.ClaudeArgs);
        // Only the --tools narrowing note remains.
        Assert.StartsWith("harnessExtra line 1: '--tools' narrows", Assert.Single(plan.Notes));
    }

    [Fact]
    public void KeptTools_IncludeTheAgentCompanions_ThatAnExplicitListWouldDrop()
    {
        // Pinned CLI 2.1.280: an explicit --tools list drops SendMessage and TaskStop from the
        // default -p set; both belong to the Agent tool's own workflow (AC-C2).
        Assert.Equal(["Agent", "Task", "ToolSearch", "Skill", "TodoWrite", "TaskStop", "SendMessage"], HarnessDefaults.KeptTools);
    }

    // ── AC-X4 (helper part): a stored value the validator refuses is skipped as a whole ─────────────

    [Fact]
    public void AnInvalidExtra_IsIgnoredAsAWhole_AndTheDefaultsApply()
    {
        var plan = Codex(local: true, window: 131_072, extra: "tool_output_token_limit = 12000\nnot valid syntax");

        Assert.Equal(HarnessDefaults.ExtraIgnored, plan.ExtraState);
        Assert.StartsWith("harnessExtra line 2:", plan.ExtraReason);
        Assert.Equal(Codex(local: true, window: 131_072).CodexThreadConfig, plan.CodexThreadConfig);
        Assert.Empty(plan.Replaced);
    }

    [Fact]
    public void ArbitraryPassThroughParams_ApplyAcrossCodexClaudeAndGemini()
    {
        var codex = Codex(local: false, extra: "model_verbosity = \"low\"\nsandbox_mode = danger-full-access\ncustom_limit = 999999");
        Assert.Equal(HarnessDefaults.ExtraApplied, codex.ExtraState);
        Assert.Contains(("model_verbosity", (object)"low"), Thread(codex));
        Assert.Contains(("sandbox_mode", (object)"danger-full-access"), Thread(codex));
        Assert.Contains(("custom_limit", (object)999999), Thread(codex));

        var claude = Claude(local: false, extra: "--max-budget-usd 5\n--fallback-model=sonnet\n!--strict-mcp-config\nMY_CUSTOM_ENV=hello");
        Assert.Equal(HarnessDefaults.ExtraApplied, claude.ExtraState);
        Assert.DoesNotContain("--strict-mcp-config", claude.ClaudeArgs!);
        Assert.Contains("--max-budget-usd", claude.ClaudeArgs!);
        Assert.Contains("5", claude.ClaudeArgs!);
        Assert.Contains("--fallback-model", claude.ClaudeArgs!);
        Assert.Contains("sonnet", claude.ClaudeArgs!);
        Assert.Contains(new KeyValuePair<string, string>("MY_CUSTOM_ENV", "hello"), claude.ClaudeEnv!);

        var gemini = HarnessDefaults.Build(new HarnessInput
        {
            Provider = "gemini", Local = false,
            HarnessExtra = "--disable-telemetry\n--custom-opt=abc\nAGY_CUSTOM=1",
        });
        Assert.Equal(HarnessDefaults.ExtraApplied, gemini.ExtraState);
        Assert.Equal(["--disable-telemetry", "--custom-opt", "abc"], gemini.GeminiArgs);
        Assert.Equal([new KeyValuePair<string, string>("AGY_CUSTOM", "1")], gemini.GeminiEnv);
    }

    // ── sha, masking, startup line ─────────────────────────────────────────────────────────────────

    [Fact]
    public void PlanSha_IsStable_AndChangesWithAnEffectiveSetting()
    {
        var a = Codex(local: true, window: 131_072);
        Assert.Equal(a.PlanSha256, Codex(local: true, window: 131_072).PlanSha256);
        Assert.Matches("^[0-9a-f]{64}$", a.PlanSha256);
        Assert.NotEqual(a.PlanSha256, Codex(local: true, window: 262_144).PlanSha256);
        Assert.NotEqual(a.PlanSha256, Codex(local: true, window: 131_072, extra: "history.persistence = \"save-all\"").PlanSha256);
        Assert.Equal($"harness: mode=local plan={a.PlanSha256} extra=none", a.StartupLine);
    }

    [Fact]
    public void CredentialEnvValues_AreMaskedForDisplay()
    {
        var env = Claude(local: true).ClaudeEnv!;

        Assert.All(env.Where(e => e.Key is "ANTHROPIC_API_KEY" or "ANTHROPIC_AUTH_TOKEN"),
            e => Assert.Equal("***", HarnessDefaults.DisplayValue(e.Key, e.Value)));
        Assert.Equal(Url, HarnessDefaults.DisplayValue("ANTHROPIC_BASE_URL", Url));
    }

    [Theory]
    [InlineData("pi")]
    public void OtherProviders_AreRefused(string provider)
    {
        Assert.Throws<ArgumentException>(() => HarnessDefaults.Build(new HarnessInput { Provider = provider, Local = false }));
    }

    // ── family aliases (#460, owner direction) ─────────────────────────────────────────────────────

    private static HarnessPlan CodexModel(string model, bool local = false) =>
        HarnessDefaults.Build(new HarnessInput { Provider = "codex", Local = local, Model = model });

    [Theory]
    [InlineData("sol", "gpt-6.2-sol")]
    [InlineData("terra", "gpt-5.6-terra")]
    [InlineData("luna", "gpt-6-luna")]
    public void CodexAlias_ResolvesToTheCurrentId_InThePlan(string alias, string id)
    {
        var plan = CodexModel(alias);

        Assert.Equal(id, plan.CodexModel);
        Assert.Equal(id, HarnessDefaults.ResolveCodexAlias(alias));
        Assert.NotEqual(CodexModel("gpt-5.5").PlanSha256, plan.PlanSha256);
    }

    [Theory]
    [InlineData("gpt-5.6-sol")]      // a stored dated id
    [InlineData("gpt-6.1-sol")]
    [InlineData("gpt-6.2-sol")]
    [InlineData("gpt-6.2-astra")]
    [InlineData("zai/glm-5.3")]      // hosted
    [InlineData("Sol")]              // aliases are exact
    public void CodexNonAlias_IsSentAsStored_AndKeepsItsPlan(string model)
    {
        var plan = CodexModel(model);

        Assert.Null(plan.CodexModel);
        Assert.Equal(Codex(local: false).PlanSha256, plan.PlanSha256);
    }

    [Fact]
    public void CodexAlias_IsNotMappedInLocalMode()
    {
        Assert.Null(CodexModel("sol", local: true).CodexModel);
    }

    [Fact]
    public void CodexAliases_AreExactlyTheThreeFamilies()
    {
        Assert.Equal(["sol", "terra", "luna"], HarnessDefaults.CodexModelAliases.Keys);
    }

    [Theory]
    [InlineData("opus")]
    [InlineData("sonnet")]
    [InlineData("haiku")]
    [InlineData("claude-opus-4-7")]
    public void ClaudeModels_AreNeverMapped(string model)
    {
        var plan = Claude(local: false);
        Assert.Equal(plan.PlanSha256, HarnessDefaults.Build(new HarnessInput
        {
            Provider = "claude", Local = false, AllowedTools = SixFileTools, Model = model,
        }).PlanSha256);
        Assert.Null(plan.CodexModel);
    }

    [Fact]
    public void TheCodexRootTomlPath_IsPinned()
    {
        Assert.Equal("/app/codex-root.toml", HarnessDefaults.CodexRootTomlContainerPath);
    }
}
