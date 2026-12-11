using System.Text.Json;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;
using Fleet.Shared;
using Microsoft.Extensions.Logging;

namespace Fleet.Orchestrator.Tests.Services;

/// <summary>
/// #460 provisioning: a codex agent gets <c>.generated/codex-root.toml</c> from the same plan the
/// effective-settings view serves, written before the container is created; <c>Agent.HarnessExtra</c>
/// appears in the generated appsettings only when set (every other agent keeps its bytes, see
/// <see cref="ProviderGoldenTests"/>); a stored value the allowlist refuses is logged once and the
/// mode defaults are written.
/// </summary>
public sealed class HarnessProvisioningTests
{
    private static async Task<ProvisioningHarness> ProvisionAsync(string provider, string model, string? extra, string? url = null)
    {
        var h = ProvisioningHarness.Create();
        // A gemini agent signs in with its API key, an Env Ref with a value in .env.
        File.AppendAllText(h.EnvFile, "GEMINI_API_KEY=synthetic-gemini-api-key\n");
        await h.SeedAsync(db => db.Agents.Add(new Agent
        {
            Name = "agent1", DisplayName = "agent1", Role = "developer", Model = model, Provider = provider,
            ContainerName = "fleet-agent1", MemoryLimitMb = 1024, LocalBaseUrl = url,
            ContextWindow = url is null ? null : 131_072, HarnessExtra = extra,
            EnvRefs = provider == "gemini" ? [new AgentEnvRef { EnvKeyName = "GEMINI_API_KEY" }] : [],
        }));
        var result = await h.Service.ProvisionAsync("agent1");
        Assert.True(result.Success, result.Message);
        return h;
    }

    [Fact]
    public async Task Codex_WritesCodexRootToml_FromThePlan_BeforeTheContainerIsCreated()
    {
        await using var h = await ProvisionAsync("codex", "gpt-5.5", "history.persistence = \"save-all\"");

        var file = Path.Combine(h.GeneratedDir("fleet-agent1"), HarnessDefaults.CodexRootTomlFileName);
        Assert.Equal(
            "check_for_update_on_startup = false\n\n[analytics]\nenabled = false\n\n[history]\npersistence = \"save-all\"\n",
            await File.ReadAllTextAsync(file));
        // Written in the config step that precedes the create call, and mounted read-only at the
        // pinned path, so the bind never mounts a missing source as an empty directory.
        Assert.Contains(h.DockerRequests, r => r.Contains("/containers/create", StringComparison.Ordinal));
        Assert.Contains(h.CreateBodies, b => b.Contains("codex-root.toml:/app/codex-root.toml:ro", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("claude", "claude-opus-5-5")]
    public async Task OtherProviders_GetNoCodexRootToml(string provider, string model)
    {
        await using var h = await ProvisionAsync(provider, model, null);

        Assert.True(File.Exists(Path.Combine(h.GeneratedDir("fleet-agent1"), "appsettings.json")));
        Assert.False(File.Exists(Path.Combine(h.GeneratedDir("fleet-agent1"), HarnessDefaults.CodexRootTomlFileName)));
        Assert.DoesNotContain(h.CreateBodies, b => b.Contains(HarnessDefaults.CodexRootTomlFileName, StringComparison.Ordinal));
    }

    [Fact]
    public async Task HarnessExtra_IsWrittenToAppsettings_OnlyWhenSet()
    {
        const string extra = "--disallowedTools WebSearch\nMAX_MCP_OUTPUT_TOKENS=12000\n";
        await using var with = await ProvisionAsync("claude", "claude-opus-5-5", extra);
        await using var without = await ProvisionAsync("claude", "claude-opus-5-5", null);

        var withJson = await File.ReadAllTextAsync(Path.Combine(with.GeneratedDir("fleet-agent1"), "appsettings.json"));
        var withoutJson = await File.ReadAllTextAsync(Path.Combine(without.GeneratedDir("fleet-agent1"), "appsettings.json"));

        Assert.Equal(extra, JsonDocument.Parse(withJson).RootElement.GetProperty("Agent").GetProperty("HarnessExtra").GetString());
        Assert.False(JsonDocument.Parse(withoutJson).RootElement.GetProperty("Agent").TryGetProperty("HarnessExtra", out _));
    }

    [Fact]
    public async Task NativeDraftIsOnlyInTheReservedEnvironmentSlot()
    {
        const string draft = "# codex-native-v1\nmodel_verbosity = \"low\"";
        await using var h = await ProvisionAsync("codex", "sol", draft);
        var appsettings = await File.ReadAllTextAsync(Path.Combine(h.GeneratedDir("fleet-agent1"), "appsettings.json"));
        Assert.DoesNotContain("model_verbosity", appsettings);
        Assert.DoesNotContain("model_verbosity", await File.ReadAllTextAsync(
            Path.Combine(h.GeneratedDir("fleet-agent1"), HarnessDefaults.CodexRootTomlFileName)));
        Assert.Contains(h.CreateBodies, b => b.Contains(HarnessExtra.NativeOverridesEnv + "=", StringComparison.Ordinal));

        var spoof = HarnessExtra.NativeOverridesEnv.ToLowerInvariant();
        var agent = new Agent
        {
            Name = "agent-a", DisplayName = "agent-a", Role = "test", ContainerName = "agent-a",
            Model = "sol", Provider = "codex", ShortName = "agent-a", EnvRefs = [new AgentEnvRef { EnvKeyName = spoof }],
        };
        var secrets = SecretPlan.None with
        {
            Env = [HarnessExtra.NativeOverridesEnv + "=secret-spoof",
                HarnessExtra.NativePlanStateEnv.ToLowerInvariant() + "=secret-spoof"],
        };
        var refs = new Dictionary<string, string> { [spoof] = "env-spoof" };
        var env = ContainerSpecBuilder.BuildEnv(agent, refs, "", "", [], secrets);
        Assert.DoesNotContain(env, e => e.StartsWith(spoof + "=", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(HarnessExtra.NativePlanStateEnv + "=none", Assert.Single(env,
            e => e.StartsWith(HarnessExtra.NativePlanStateEnv + "=", StringComparison.OrdinalIgnoreCase)));
        agent.HarnessExtra = draft;
        env = ContainerSpecBuilder.BuildEnv(agent, refs, "", "", [], secrets);
        Assert.Equal(HarnessExtra.NativeOverridesEnv + "=" + draft,
            Assert.Single(env, e => e.StartsWith(spoof + "=", StringComparison.OrdinalIgnoreCase)));
        var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(draft)));
        Assert.Equal($"{HarnessExtra.NativePlanStateEnv}=required:codex:{digest}", Assert.Single(env,
            e => e.StartsWith(HarnessExtra.NativePlanStateEnv + "=", StringComparison.OrdinalIgnoreCase)));
    }

    [Theory]
    [InlineData("chatgpt_base_url = \"https://rejected.example\"")]
    [InlineData("# before\0after\nmodel_verbosity = \"high\"")]
    public async Task MalformedSavedNativeDraftRefusesReprovisionBeforeContainerRemoval(string body)
    {
        await using var h = await ProvisionAsync("codex", "sol", null);
        await h.SeedAsync(db =>
        {
            var row = db.Agents.Single();
            row.HarnessExtra = "# codex-native-v1\n" + body;
        });
        var result = await h.Service.ReprovisionAsync("agent1");
        Assert.False(result.Success);
        Assert.Contains("Invalid saved Codex native", result.Message);
        Assert.DoesNotContain(h.DockerRequests, r => r.Contains("DELETE", StringComparison.OrdinalIgnoreCase) || r.Contains("/stop", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AStoredValueTheAllowlistRefuses_LogsOnce_AndWritesTheModeDefaults()
    {
        await using var h = await ProvisionAsync("codex", "ollama/qwen3.8:27b", "web_search = \"live\"", "http://inference-host:11434");

        var warnings = h.Logs.Entries.Where(e => e.Message.StartsWith("harnessExtra ignored", StringComparison.Ordinal)).ToList();
        Assert.Single(warnings);
        Assert.Equal(LogLevel.Warning, warnings[0].Level);
        Assert.Contains("cannot enable web search in local mode", warnings[0].Message);
        Assert.Contains("persistence = \"none\"",
            await File.ReadAllTextAsync(Path.Combine(h.GeneratedDir("fleet-agent1"), HarnessDefaults.CodexRootTomlFileName)));
    }
}
