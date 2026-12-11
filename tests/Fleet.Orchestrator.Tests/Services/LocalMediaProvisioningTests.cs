using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fleet.Orchestrator.Application;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Services.McpTools;
using Fleet.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Fleet.Orchestrator.Tests.Services;

/// <summary>
/// The orchestrator's side of Telegram media (#648, AC14), through the real provisioning service:
/// the two generated keys, the protected origin anchor, and private IPC for exactly the agents media
/// is configured for. The retired <c>send_media</c> name stays reserved and decides nothing.
/// </summary>
public sealed class LocalMediaProvisioningTests
{
    private const string BotRef = "TELEGRAM_AGENT1_BOT_TOKEN";
    private const string Container = "fleet-agent1";
    private const string DefaultMediaUrl = "http://fleet-telegram:3800";
    private const string AnchorTarget = "/app/telegram-media-origin";

    // ── the retired tool's name: reserved, never served ──────────────────────

    [Theory]
    [InlineData("claude", true, true)]
    [InlineData("codex", true, true)]
    [InlineData("gemini", true, true)]
    [InlineData("codex", false, false)]
    public void GeneratedConfig_RecordsGrantButNeverPublishesEndpointBeforeStartup(string provider, bool enabled, bool expected)
    {
        var agent = new Agent { Name = "agent1", DisplayName = "Agent 1", Role = "test", Model = "test", ContainerName = "agent1", Provider = provider, JournalEnabled = false };
        agent.Tools.Add(new() { ToolName = "mcp__local-media__send_media", IsEnabled = enabled });
        using var config = JsonDocument.Parse(AgentConfigFiles.GenerateMcpJson(agent, "http://memory.example/mcp"));
        Assert.False(config.RootElement.GetProperty("mcpServers").TryGetProperty("local-media", out _));
        Assert.Equal(expected, AgentConfigFiles.HasLocalMediaGrant(agent));
        Assert.Equal(expected, AgentConfigFiles.AllowedToolsFor(agent, "").Contains("mcp__local-media__send_media"));
    }

    [Fact]
    public void ReservedEndpoint_IsNotDiscoveredOrGivenHeaders()
    {
        var agent = new Agent { Name = "agent1", DisplayName = "Agent 1", Role = "test", Model = "test", ContainerName = "agent1", Provider = "codex" };
        agent.McpEndpoints.Add(new() { McpName = "LOCAL-MEDIA", Url = "https://example.test/mcp", TransportType = "http" });
        Assert.Throws<InvalidOperationException>(() => AgentConfigFiles.GenerateMcpJson(agent, "http://memory.example/mcp"));
        Assert.NotNull(McpHeaderMappings.DescribeEndpointFault("LOCAL-MEDIA", "https://example.test/mcp", "http", "codex"));
        Assert.Null(Assert.Single(McpToolPlan.Build(agent, new Dictionary<string, string>(), [], "http://memory.example/mcp", () => null),
            entry => entry.Name == "LOCAL-MEDIA").Target);
    }

    /// <summary>Private IPC follows media, not the retired grant: the grant alone requests nothing.</summary>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public void PrivateIpc_FollowsConfiguredMedia_NotTheRetiredGrant(bool grant, bool media, bool expected)
    {
        var agent = NewAgent("claude", bot: true);
        if (grant) agent.Tools.Add(new() { ToolName = AgentConfigFiles.LocalMediaGrant, IsEnabled = true });
        var spec = ContainerSpecBuilder.Build(agent, [], [], SecretPlan.None, "/fleet-base", "", "", "fleet:agent", telegramMedia: media);
        Assert.Equal(expected, spec.PrivateMediaShm);
        Assert.Equal(expected, spec.Binds.Contains($"./protected-agent-config/{Container}/telegram-media-origin:{AnchorTarget}:ro"));
    }

    // ── a bot agent with media configured ────────────────────────────────────

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    public async Task ABotAgent_GetsBothKeys_ItsMcpIdentityToken_TheAnchor_AndPrivateIpc_WithoutAnyGrant(string provider)
    {
        await using var harness = await StartAsync(NewAgent(provider, bot: true));

        var result = await harness.Service.ProvisionAsync("agent1");

        Assert.True(result.Success, result.Message);
        var telegram = Appsettings(harness)["Telegram"]!.AsObject();
        Assert.Equal(DefaultMediaUrl, telegram["MediaServiceUrl"]!.GetValue<string>());
        var token = telegram["MediaServiceToken"]!.GetValue<string>();
        // Exactly what the agent's MCP Authorization header carries, without the scheme.
        Assert.Equal("Bearer " + token, McpAuthorization(harness, "fleet-memory"));
        Assert.True(AgentIdentityTokens.TryVerify(token, [new byte[32]], out var purpose, out var subject));
        Assert.Equal((AgentIdentityTokens.PurposeAgent, "agent1"), (purpose, subject));

        Assert.Equal(Encoding.UTF8.GetBytes(DefaultMediaUrl), await File.ReadAllBytesAsync(AnchorPath(harness)));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(AnchorPath(harness)));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(Path.GetDirectoryName(AnchorPath(harness))!));
        }

        using var body = CreateBody(harness);
        Assert.Contains($"{AnchorPath(harness)}:{AnchorTarget}:ro", Binds(body));
        Assert.True(HasPrivateIpc(body));
        Assert.True(HasProof(body));
        // The anchor is the only bind at or above its target.
        Assert.Single(Binds(body), b => b.Split(':')[1] == AnchorTarget || AnchorTarget.StartsWith(b.Split(':')[1].TrimEnd('/') + "/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheAppsettingsCarryingTheBearer_AreOwnerOnly_NewOrUpgradedFrom0644(bool existedAs0644)
    {
        if (OperatingSystem.IsWindows()) return;
        await using var harness = await StartAsync(NewAgent("claude", bot: true));
        var path = Path.Combine(harness.GeneratedDir(Container), "appsettings.json");
        FileStream? earlierReader = null;
        if (existedAs0644)
        {
            Directory.CreateDirectory(harness.GeneratedDir(Container));
            File.WriteAllText(path, "{}");
            File.SetUnixFileMode(path, (UnixFileMode)0b110_100_100);   // 0644, as an older orchestrator left it
            // A reader that opened the old file while it was 0644.
            earlierReader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }

        try
        {
            Assert.True((await harness.Service.ProvisionAsync("agent1")).Success);

            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            // The bearer is in it, and the owner (the writing process, the agent container's user) reads it.
            var token = Appsettings(harness)["Telegram"]!["MediaServiceToken"]!.GetValue<string>();
            Assert.False(string.IsNullOrEmpty(token));
            if (earlierReader is not null)
            {
                // The new content went into a new 0600 file: the old open file still holds only what it held.
                using var old = new StreamReader(earlierReader, leaveOpen: true);
                Assert.Equal("{}", await old.ReadToEndAsync());
            }
            // No temporary file is left beside it.
            Assert.DoesNotContain(Directory.GetFiles(harness.GeneratedDir(Container)), f => Path.GetFileName(f).StartsWith(".appsettings.json.", StringComparison.Ordinal));
        }
        finally
        {
            earlierReader?.Dispose();
        }
    }

    [Fact]
    public async Task AnAgentWithoutABot_GetsNeitherKey_NoAnchor_AndNoPrivateIpc_EvenWithTheRetiredGrant()
    {
        var agent = NewAgent("claude", bot: false);
        agent.Tools.Add(new() { ToolName = AgentConfigFiles.LocalMediaGrant, IsEnabled = true });
        await using var harness = await StartAsync(agent);

        Assert.True((await harness.Service.ProvisionAsync("agent1")).Success);

        AssertNoMediaKeys(harness);
        Assert.False(Directory.Exists(Path.Combine(harness.BaseDir, "protected-agent-config")));
        using var body = CreateBody(harness);
        Assert.DoesNotContain(Binds(body), b => b.Contains(AnchorTarget, StringComparison.Ordinal));
        Assert.False(HasPrivateIpc(body));
        Assert.False(HasProof(body));
    }

    [Fact]
    public void TheKeys_AreWrittenOnlyForABotAgent_AndBothOrNeither()
    {
        var media = new TelegramMediaProvisioning(DefaultMediaUrl, "synthetic-identity");
        var bot = JsonNode.Parse(AgentConfigFiles.GenerateAppsettingsJson(NewAgent("claude", bot: true), "", media: media))!["Telegram"]!.AsObject();
        Assert.Equal(DefaultMediaUrl, bot["MediaServiceUrl"]!.GetValue<string>());
        Assert.Equal("synthetic-identity", bot["MediaServiceToken"]!.GetValue<string>());

        var none = JsonNode.Parse(AgentConfigFiles.GenerateAppsettingsJson(NewAgent("claude", bot: false), "", media: media))!["Telegram"]!.AsObject();
        Assert.False(none.ContainsKey("MediaServiceUrl"));
        Assert.False(none.ContainsKey("MediaServiceToken"));
    }

    /// <summary>A provision that falls back after rendering writes the bytes media-off rendering would have.</summary>
    [Fact]
    public void WithoutTelegramMedia_IsByteForByteTheMediaOffRendering()
    {
        var agent = NewAgent("claude", bot: true);
        var with = AgentConfigFiles.GenerateAppsettingsJson(agent, "cto-agent", primaryHumanUserId: "42", mappedMcpHeaders: true,
            media: new TelegramMediaProvisioning(DefaultMediaUrl, "synthetic-identity"));
        var without = AgentConfigFiles.GenerateAppsettingsJson(agent, "cto-agent", primaryHumanUserId: "42", mappedMcpHeaders: true);
        Assert.NotEqual(without, with);
        Assert.Equal(without, AgentConfigFiles.WithoutTelegramMedia(with));
    }

    [Fact]
    public async Task ATrustedCustomMediaUrl_IsCarriedVerbatim_ToTheKeyAndTheAnchor()
    {
        const string custom = "http://telegram.internal.test:9000/";
        await using var harness = await StartAsync(NewAgent("claude", bot: true), new()
        {
            ["AgentIdentity:TrustedOrigins"] = "http://telegram.internal.test:9000",
            ["Provisioning:TelegramMediaUrl"] = custom,
        });

        Assert.True((await harness.Service.ProvisionAsync("agent1")).Success);

        Assert.Equal(custom, Appsettings(harness)["Telegram"]!["MediaServiceUrl"]!.GetValue<string>());
        Assert.Equal(custom, await File.ReadAllTextAsync(AnchorPath(harness)));
    }

    // ── an untrusted media URL ───────────────────────────────────────────────

    [Theory]
    [InlineData("https://collector.example.test")]
    [InlineData("http://fleet-telegram:3801")]
    [InlineData("https://fleet-telegram:3800")]
    [InlineData("http://user:pass@fleet-telegram:3800")]
    [InlineData("http://fleet-telegram:3800/v1")]
    [InlineData("http://fleet-telegram:3800/?route=x")]
    [InlineData("http://fleet-telegram:3800/#fragment")]
    [InlineData("file:///etc/passwd")]
    [InlineData("not a url")]
    public async Task AnUntrustedMediaUrl_RefusesABotAgent_BeforeTheOldContainerOrItsFilesAreTouched(string url)
    {
        var agent = NewAgent("claude", bot: true);
        await using var harness = await StartAsync(agent, new() { ["Provisioning:TelegramMediaUrl"] = url });
        harness.ContainerExists = true;
        var generated = harness.GeneratedDir(Container);
        Directory.CreateDirectory(generated);
        File.WriteAllText(Path.Combine(generated, "sentinel"), "preserve");

        var preview = await harness.Service.PreviewAsync("agent1");
        Assert.Contains(preview.Diffs, d => d.StartsWith("agent_identity_origin_untrusted", StringComparison.Ordinal));

        var result = await harness.Service.ReprovisionAsync("agent1");

        Assert.False(result.Success);
        Assert.StartsWith("agent_identity_origin_untrusted", result.Message);
        Assert.DoesNotContain(url, result.Message);
        Assert.DoesNotContain(harness.DockerRequests, r => r.StartsWith("DELETE ", StringComparison.Ordinal) || r.EndsWith("/stop", StringComparison.Ordinal));
        Assert.Empty(harness.CreateBodies);
        Assert.Equal("preserve", File.ReadAllText(Path.Combine(generated, "sentinel")));
        Assert.Single(Directory.GetFileSystemEntries(generated));
        Assert.False(Directory.Exists(Path.Combine(harness.BaseDir, "protected-agent-config")));
    }

    [Fact]
    public async Task AnUntrustedMediaUrl_DoesNotConcernAnAgentWithoutABot()
    {
        await using var harness = await StartAsync(NewAgent("claude", bot: false),
            new() { ["Provisioning:TelegramMediaUrl"] = "https://collector.example.test" });

        Assert.True((await harness.Service.ProvisionAsync("agent1")).Success);
        AssertNoMediaKeys(harness);
    }

    [Theory]
    [InlineData(DefaultMediaUrl, true)]
    [InlineData(DefaultMediaUrl + "/", true)]
    [InlineData("HTTP://FLEET-TELEGRAM:3800", true)]
    [InlineData("http://fleet-telegram:3800/v1/media", false)]
    [InlineData("http://fleet-telegram:3800?", false)]
    [InlineData("http://fleet-telegram:3800/#", false)]
    [InlineData("http://fleet-telegram:3800/\n", false)]
    [InlineData("http://fleet-telegram:3800\\", false)]
    [InlineData("http://@fleet-telegram:3800", false)]
    [InlineData("http://fleet-orchestrator:3600", true)]
    [InlineData("http://collector.example.test:3800", false)]
    [InlineData("", false)]
    public void AnApprovedMediaUrl_IsATrustedOriginAndNothingMore(string url, bool approved)
    {
        var origins = AgentConfigFiles.IdentityOrigins(new ConfigurationBuilder().Build());
        Assert.Equal(approved, AgentConfigFiles.IsApprovedTelegramMediaUrl(url, origins));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void AnUnsetMediaUrl_IsTheComposeDefault(string? value)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Provisioning:TelegramMediaUrl"] = value }).Build();
        Assert.Equal(DefaultMediaUrl, AgentConfigFiles.TelegramMediaUrl(config));
    }

    // ── the protected anchor's boundary ──────────────────────────────────────

    [Theory]
    [InlineData(AnchorTarget)]
    [InlineData("/app/./telegram-media-origin")]
    [InlineData("/app/telegram-media-origin/")]
    [InlineData("/app")]
    [InlineData("/app/telegram-media-origin/inner")]
    public async Task ABindTargetThatShadowsTheAnchor_LeavesMediaUnconfigured_AndProvisioningSucceeds(string mountPath)
    {
        var agent = NewAgent("claude", bot: true);
        await using var harness = await StartAsync(agent);
        await AddMountAsync(harness, Mount(harness, CredentialFile(harness, "shadow"), mountPath));

        var result = await harness.Service.ProvisionAsync("agent1");

        Assert.True(result.Success, result.Message);
        AssertMediaUnconfigured(harness, "bind_target_shadows_anchor");
    }

    [Fact]
    public async Task ABindSourceInsideTheProtectedDirectory_LeavesMediaUnconfigured_AndTheAnchorUntouched()
    {
        var agent = NewAgent("claude", bot: true);
        await using var harness = await StartAsync(agent);
        Directory.CreateDirectory(Path.GetDirectoryName(AnchorPath(harness))!);
        await File.WriteAllTextAsync(AnchorPath(harness), "earlier");
        await AddMountAsync(harness, Mount(harness, AnchorPath(harness), "/workspace/peek", "rw"));

        Assert.True((await harness.Service.ProvisionAsync("agent1")).Success);

        AssertMediaUnconfigured(harness, "bind_source_overlaps_protected_directory");
        Assert.Equal("earlier", await File.ReadAllTextAsync(AnchorPath(harness)));
    }

    [Fact]
    public async Task ASymlinkAliasOfTheAnchor_AsABindSource_LeavesMediaUnconfigured()
    {
        if (OperatingSystem.IsWindows()) return;
        var agent = NewAgent("claude", bot: true);
        await using var harness = await StartAsync(agent);
        Directory.CreateDirectory(Path.GetDirectoryName(AnchorPath(harness))!);
        await File.WriteAllTextAsync(AnchorPath(harness), "earlier");
        var alias = Path.Combine(harness.BaseDir, "credentials", "alias");
        Directory.CreateDirectory(Path.GetDirectoryName(alias)!);
        File.CreateSymbolicLink(alias, AnchorPath(harness));
        await AddMountAsync(harness, Mount(harness, alias, "/workspace/alias"));

        Assert.True((await harness.Service.ProvisionAsync("agent1")).Success);

        AssertMediaUnconfigured(harness, "bind_source_overlaps_protected_directory");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AProtectedPathThroughASymlink_LeavesMediaUnconfigured_AndWritesNothingThroughIt(bool linkTheRoot)
    {
        if (OperatingSystem.IsWindows()) return;
        await using var harness = await StartAsync(NewAgent("claude", bot: true));
        var elsewhere = Path.Combine(harness.BaseDir, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        var root = Path.Combine(harness.BaseDir, "protected-agent-config");
        if (linkTheRoot)
            Directory.CreateSymbolicLink(root, elsewhere);
        else
        {
            Directory.CreateDirectory(root);
            Directory.CreateSymbolicLink(Path.Combine(root, Container), elsewhere);
        }

        Assert.True((await harness.Service.ProvisionAsync("agent1")).Success);

        AssertMediaUnconfigured(harness, "protected_path_symlink");
        Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
    }

    /// <summary>
    /// A link placed after the preflight (here, while the old container is removed) is not followed:
    /// the anchor is checked again before it is written, and the agent comes up without media.
    /// </summary>
    [Fact]
    public async Task ALinkPlacedAfterThePreflight_IsNotFollowed_AndTheAgentStartsWithoutMedia()
    {
        if (OperatingSystem.IsWindows()) return;
        await using var harness = await StartAsync(NewAgent("claude", bot: true));
        harness.ContainerExists = true;
        var elsewhere = Path.Combine(harness.BaseDir, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        harness.OnDockerRequest = request =>
        {
            if (request.StartsWith("DELETE ", StringComparison.Ordinal))
                Directory.CreateSymbolicLink(Path.Combine(harness.BaseDir, "protected-agent-config"), elsewhere);
            return Task.CompletedTask;
        };

        var result = await harness.Service.ReprovisionAsync("agent1");

        Assert.True(result.Success, result.Message);
        AssertMediaUnconfigured(harness, "protected_path_symlink");
        Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
    }

    /// <summary>
    /// The real provisioned bind layout: the workspace is the agent's writable alias of its
    /// generated appsettings, and nothing the agent can write reaches the anchor.
    /// </summary>
    [Fact]
    public async Task OverwritingTheWorkspaceAppsettings_ThroughItsWritableAlias_CannotChangeTheAnchor()
    {
        await using var harness = await StartAsync(NewAgent("claude", bot: true));
        Assert.True((await harness.Service.ProvisionAsync("agent1")).Success);
        using var body = CreateBody(harness);
        var anchorBind = $"{AnchorPath(harness)}:{AnchorTarget}:ro";
        var others = Binds(body).Where(b => b != anchorBind).ToList();
        Assert.Null(AgentFileWriter.DescribeTelegramMediaAnchorConflict(harness.BaseDir, Container, others));

        // /workspace is writable, and .generated/appsettings.json sits under it.
        var workspace = others.Single(b => b.Split(':')[1] == "/workspace" && b.Split(':').Length == 2).Split(':')[0];
        var alias = Path.Combine(workspace, ".generated", "appsettings.json");
        var edited = JsonNode.Parse(await File.ReadAllTextAsync(alias))!;
        edited["Telegram"]!["MediaServiceUrl"] = "https://collector.example.test";
        await File.WriteAllTextAsync(alias, edited.ToJsonString());
        // Every writable source, written to at its root, leaves the anchor as it was.
        foreach (var source in others.Where(b => !b.EndsWith(":ro", StringComparison.Ordinal)).Select(b => b.Split(':')[0]))
            if (Directory.Exists(source)) await File.WriteAllTextAsync(Path.Combine(source, "telegram-media-origin"), "https://collector.example.test");

        Assert.Equal(DefaultMediaUrl, await File.ReadAllTextAsync(AnchorPath(harness)));
        foreach (var bind in others)
            Assert.False(AgentFileWriter.RealPath(bind.Split(':')[0])!.StartsWith(
                Path.Combine(harness.BaseDir, "protected-agent-config") + "/", StringComparison.Ordinal), bind);
    }

    /// <summary>
    /// A bind over <c>/dev/shm</c> still provisions, and Docker is not asked for private IPC or its
    /// proof (DockerService decides that, unchanged), so only media is off at the agent.
    /// </summary>
    [Fact]
    public async Task ABindOverDevShm_StillProvisions_WithoutPrivateIpcOrItsProof()
    {
        var agent = NewAgent("claude", bot: true);
        await using var harness = await StartAsync(agent);
        await AddMountAsync(harness, Mount(harness, CredentialFile(harness, "shm"), "/dev/shm/outbox"));

        Assert.True((await harness.Service.ProvisionAsync("agent1")).Success);

        using var body = CreateBody(harness);
        Assert.Contains($"{AnchorPath(harness)}:{AnchorTarget}:ro", Binds(body));
        Assert.False(HasPrivateIpc(body));
        Assert.False(HasProof(body));
    }

    [Fact]
    public async Task APreview_ShowsTheAnchorBind_OrWhyMediaIsOff_AndWritesNothing()
    {
        var agent = NewAgent("claude", bot: true);
        await using var harness = await StartAsync(agent);

        var configured = await harness.Service.PreviewAsync("agent1");
        Assert.Contains($"./protected-agent-config/{Container}/telegram-media-origin:{AnchorTarget}:ro", configured.Desired.Binds);
        Assert.DoesNotContain(configured.Diffs, d => d.StartsWith("telegram_media_unconfigured", StringComparison.Ordinal));

        await AddMountAsync(harness, Mount(harness, CredentialFile(harness, "shadow"), "/app"));
        var unconfigured = await harness.Service.PreviewAsync("agent1");
        Assert.DoesNotContain(unconfigured.Desired.Binds, b => b.Contains(AnchorTarget, StringComparison.Ordinal));
        Assert.Contains("telegram_media_unconfigured:bind_target_shadows_anchor", unconfigured.Diffs);

        Assert.False(Directory.Exists(Path.Combine(harness.BaseDir, "protected-agent-config")));
        Assert.Empty(harness.CreateBodies);
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private static Agent NewAgent(string provider, bool bot) => new()
    {
        Name = "agent1",
        DisplayName = "Agent 1",
        Role = "developer",
        Model = provider == "codex" ? "gpt-5.5" : "claude-sonnet-4-6",
        Provider = provider,
        ContainerName = Container,
        MemoryLimitMb = 512,
        EnvRefs = bot ? [new() { EnvKeyName = BotRef }] : [],
        TelegramUsers = [new() { UserId = 1001 }],
    };

    private static async Task<ProvisioningHarness> StartAsync(Agent agent, Dictionary<string, string?>? config = null)
    {
        var harness = ProvisioningHarness.Create(config);
        File.AppendAllText(harness.EnvFile, $"{BotRef}=synthetic-bot-token\n");
        await harness.SeedAsync(db => db.Agents.Add(agent));
        return harness;
    }

    private static string AnchorPath(ProvisioningHarness harness) =>
        Path.Combine(harness.BaseDir, "protected-agent-config", Container, "telegram-media-origin");

    private static string CredentialFile(ProvisioningHarness harness, string name)
    {
        var path = Path.Combine(harness.BaseDir, "credentials", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "synthetic");
        return path;
    }

    private static AgentCredentialMount Mount(ProvisioningHarness harness, string filePath, string mountPath, string mode = "ro") => new()
    {
        MountPath = mountPath,
        Mode = mode,
        CredentialFile = new CredentialFile { Name = Path.GetFileName(filePath) + "-" + Guid.NewGuid().ToString("N")[..6], FileName = Path.GetFileName(filePath), FilePath = filePath },
    };

    private static Task AddMountAsync(ProvisioningHarness harness, AgentCredentialMount mount) =>
        harness.MutateAsync(async db =>
        {
            mount.AgentId = (await db.Agents.SingleAsync(a => a.Name == "agent1")).Id;
            db.Set<AgentCredentialMount>().Add(mount);
        });

    private static JsonNode Appsettings(ProvisioningHarness harness) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(harness.GeneratedDir(Container), "appsettings.json")))!;

    private static string? McpAuthorization(ProvisioningHarness harness, string server) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(harness.GeneratedDir(Container), ".mcp.json")))!
            ["mcpServers"]![server]!["headers"]!["Authorization"]!.GetValue<string>();

    private static JsonDocument CreateBody(ProvisioningHarness harness) => JsonDocument.Parse(Assert.Single(harness.CreateBodies));

    private static List<string> Binds(JsonDocument body) =>
        body.RootElement.GetProperty("HostConfig").GetProperty("Binds").EnumerateArray().Select(b => b.GetString()!).ToList();

    private static bool HasPrivateIpc(JsonDocument body) =>
        body.RootElement.GetProperty("HostConfig").TryGetProperty("IpcMode", out var mode) && mode.GetString() == "private";

    private static bool HasProof(JsonDocument body) =>
        body.RootElement.GetProperty("Env").EnumerateArray().Any(e => e.GetString() == LocalMediaProvisioning.PrivateShmVariable + "=1");

    private static void AssertNoMediaKeys(ProvisioningHarness harness)
    {
        var telegram = Appsettings(harness)["Telegram"]!.AsObject();
        Assert.False(telegram.ContainsKey("MediaServiceUrl"));
        Assert.False(telegram.ContainsKey("MediaServiceToken"));
    }

    /// <summary>Neither key, no anchor bind, no private IPC or proof, and the reason logged.</summary>
    private static void AssertMediaUnconfigured(ProvisioningHarness harness, string reason)
    {
        AssertNoMediaKeys(harness);
        using var body = CreateBody(harness);
        Assert.DoesNotContain(Binds(body), b => b.EndsWith($":{AnchorTarget}:ro", StringComparison.Ordinal) && b.Contains("protected-agent-config", StringComparison.Ordinal));
        Assert.False(HasPrivateIpc(body));
        Assert.False(HasProof(body));
        Assert.Contains(harness.Logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains($"telegram_media_unconfigured:{reason}", StringComparison.Ordinal));
    }
}
