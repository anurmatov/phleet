using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;
using Fleet.Shared;

namespace Fleet.Orchestrator.Tests.Services;

public sealed class GeminiProvisioningTests
{
    [Fact]
    public async Task GeminiProvisionsAndReprovisionsWithPersistentHomeAndHostOAuthToken()
    {
        const string name = "agent1";
        const string container = "fleet-agent1";
        await using var harness = ProvisioningHarness.Create();
        await File.WriteAllTextAsync(Path.Combine(harness.BaseDir, ".gemini-credentials.json"), """{"token":{"refresh_token":"rt"}}""");

        await harness.SeedAsync(db => db.Agents.Add(new Agent
        {
            Name = name, DisplayName = name, Role = "developer", Model = "gemini-4-neon-high",
            Provider = "gemini", ContainerName = container,
        }));

        var provision = await harness.Service.ProvisionAsync(name);
        Assert.True(provision.Success, provision.Message);
        Assert.True(Directory.Exists(harness.GeneratedDir(container)));

        var preview = await harness.Service.PreviewAsync(name);
        Assert.DoesNotContain(preview.Diffs, d => d.Contains("antigravity_subscription_unqualified", StringComparison.Ordinal));
        Assert.Contains($"./workspaces/{container}/gemini:/root/.gemini", preview.Desired.Binds);
        Assert.Contains("./.gemini-credentials.json:/root/.gemini-host/antigravity-oauth-token:ro", preview.Desired.Binds);

        harness.ContainerExists = true;
        var reprovision = await harness.Service.ReprovisionAsync(name, session: "fresh");
        Assert.True(reprovision.Success, reprovision.Message);
    }
}
