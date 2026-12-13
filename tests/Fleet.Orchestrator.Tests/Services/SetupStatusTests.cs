using Fleet.Orchestrator.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleet.Orchestrator.Tests.Services;

public sealed class SetupStatusTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("false", false)]
    [InlineData("true", true)]
    public void UsageStatusReportsEnabledEvenWithoutAReceiver(string? enabled, bool expected)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Provisioning:EnvFilePath"] = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), ".env"),
            ["Usage:Enabled"] = enabled,
        }).Build();
        var readiness = new UsageReadiness(config);
        Assert.False(readiness.IsReady);
        var setup = new SetupService(config, null!, null!, null!, NullLogger<SetupService>.Instance, null!, readiness);

        Assert.Equal(expected, setup.GetStatus().UsageEnabled);
    }
}
