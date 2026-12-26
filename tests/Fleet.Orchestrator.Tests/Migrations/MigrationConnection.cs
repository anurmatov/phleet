using System.Runtime.CompilerServices;

namespace Fleet.Orchestrator.Tests.Migrations;

/// <summary>
/// The migration tests run without connection pools. Each has its own database, so the next test
/// cannot use its idle connections, and they add up until MySQL, at 151 by default, refuses a new one.
/// </summary>
internal static class MigrationConnection
{
    [ModuleInitializer]
    internal static void WithoutPools()
    {
        const string variable = RemovedProviderColumnMigrationTests.ConnectionVariable;
        if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } configured)
            Environment.SetEnvironmentVariable(variable, $"{configured.TrimEnd().TrimEnd(';')};Pooling=false");
    }
}
