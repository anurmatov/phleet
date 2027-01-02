using Fleet.Orchestrator.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Fleet.Orchestrator.Tests.Services.Runtime;

/// <summary>Which runtime <see cref="AgentRuntimeRegistration"/> registers. Nothing here connects.</summary>
public sealed class AgentRuntimeRegistrationTests
{
    private static IConfiguration Configuration(string? backend) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["AgentRuntime:Backend"] = backend }).Build();

    /// <summary>Compose hands an unset variable over as an empty string.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(" Docker ")]
    public void Docker_is_the_default(string? backend)
    {
        var configuration = Configuration(backend);
        using var services = new ServiceCollection().AddLogging().AddSingleton(configuration)
            .AddSingleton<DockerService>().AddAgentRuntime(configuration).BuildServiceProvider();

        Assert.Null(AgentRuntimeRegistration.DescribeFault(configuration));
        Assert.IsType<DockerAgentRuntime>(services.GetRequiredService<IAgentRuntime>());
    }

    [Theory]
    [InlineData("dockerd")]
    [InlineData("process")]
    [InlineData("false")]
    public void Anything_else_is_refused_by_the_name_of_the_setting_and_never_taken_for_Docker(string backend)
    {
        var configuration = Configuration(backend);

        var fault = AgentRuntimeRegistration.DescribeFault(configuration);

        Assert.Equal("AgentRuntime:Backend is not docker.", fault);
        var thrown = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddAgentRuntime(configuration));
        Assert.Equal(fault, thrown.Message);
    }
}
