using Fleet.Orchestrator.Data;
using Fleet.Shared;

namespace Fleet.Orchestrator.Tests.Services;

public sealed class GeminiProvisioningTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GeminiRefusesBeforeGeneratingFilesOrReplacingAContainer(bool legacyKey)
    {
        const string key = "synthetic-legacy-value";
        const string name = "agent1";
        const string container = "fleet-agent1";
        await using var harness = ProvisioningHarness.Create();
        if (legacyKey)
            File.AppendAllText(harness.EnvFile, $"GEMINI_API_KEY={key}\n");
        await harness.SeedAsync(db => db.Agents.Add(new Agent
        {
            Name = name, DisplayName = name, Role = "developer", Model = "gemini-4-neon-high",
            Provider = "gemini", ContainerName = container,
            EnvRefs = legacyKey ? [new() { EnvKeyName = "GEMINI_API_KEY" }] : [],
        }));
        harness.ContainerExists = true;

        var provision = await harness.Service.ProvisionAsync(name);
        var reprovision = await harness.Service.ReprovisionAsync(name, session: "fresh");
        Assert.False(provision.Success);
        Assert.False(reprovision.Success);
        Assert.Equal(AgentProviders.AntigravityUnavailable, provision.Message);
        Assert.Equal(provision.Message, reprovision.Message);
        Assert.Empty(harness.DockerRequests);
        Assert.False(Directory.Exists(harness.GeneratedDir(container)));

        var preview = await harness.Service.PreviewAsync(name);
        Assert.Contains(AgentProviders.AntigravityUnavailable, preview.Diffs);
        Assert.Empty(preview.Desired.Env);
        Assert.Empty(preview.Desired.Binds);
        Assert.Empty(harness.DockerRequests);
        Assert.DoesNotContain(key, string.Join("\n", harness.Logs.Entries.Select(e => e.Message)));
        if (legacyKey)
            Assert.Contains($"GEMINI_API_KEY={key}", await File.ReadAllTextAsync(harness.EnvFile));
    }
}
