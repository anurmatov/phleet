using Fleet.Memory.Configuration;
using Fleet.Memory.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Fleet.Memory.Tests;

/// <summary>
/// The one registration of the search index, <see cref="VectorIndexRegistration"/>. Nothing here
/// connects, and nothing is named so that <c>tests/memory-qdrant/run.sh</c> selects it. That the
/// service itself refuses to start on a fault is in <see cref="IndexConnectionTests"/>.
/// </summary>
public sealed class VectorIndexRegistrationTests
{
    private const string Key = "synthetic-qdrant-api-key-0123456789abcdef";

    private static IConfiguration Settings(params (string Key, string Value)[] settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value)).Build();

    private static ServiceProvider Provider(IConfiguration configuration)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.Configure<EmbeddingOptions>(configuration.GetSection(EmbeddingOptions.Section));
        services.Configure<StorageOptions>(configuration.GetSection(StorageOptions.Section));
        services.AddVectorIndex(configuration);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void TheIndex_IsOneStore_ThatOnlyTheInterfaceResolves()
    {
        using var provider = Provider(Settings(("Qdrant:Url", "http://qdrant.example.test:6334"), ("Qdrant:Collection", "fleet_example")));

        var index = provider.GetRequiredService<IVectorIndex>();

        Assert.IsType<VectorStore>(index);
        Assert.Same(index, provider.GetRequiredService<IVectorIndex>());
        Assert.Null(provider.GetService<VectorStore>());
        var options = provider.GetRequiredService<IOptions<QdrantOptions>>().Value;
        Assert.Equal(("http://qdrant.example.test:6334", "fleet_example"), (options.Url, options.Collection));
    }

    [Theory]
    [InlineData("")]
    [InlineData("qdrant")]
    public void TheIndex_IsQdrant_UnlessTheBackendSaysOtherwise(string backend)
    {
        var settings = Settings(("Index:Backend", backend), ("Qdrant:Url", "grpc://qdrant.example.test:6334"), ("Qdrant:ApiKey", Key));

        // Qdrant's own fault is found, so it is Qdrant's settings that count.
        Assert.StartsWith("Qdrant:ApiKey is set and", VectorIndexRegistration.DescribeFault(settings));
        using var provider = Provider(Settings(("Index:Backend", backend), ("Qdrant:Url", "http://qdrant.example.test:6334")));
        Assert.IsType<VectorStore>(provider.GetRequiredService<IVectorIndex>());
    }

    /// <summary>Qdrant settings left behind that would refuse the start, or be logged, if anything read them.</summary>
    [Theory]
    [InlineData("sqlite")]
    [InlineData(" SQLite ")]
    public void OnSqlite_NoQdrantSettingIsRead(string backend)
    {
        var settings = Settings(("Index:Backend", backend), ("Qdrant:Url", "grpc://qdrant.example.test:6334"), ("Qdrant:ApiKey", Key),
            ("Storage:Path", "/never-opened"));

        Assert.Null(VectorIndexRegistration.DescribeFault(settings));
        using var provider = Provider(settings);
        var log = new CapturingLogger<VectorIndexRegistrationTests>();
        provider.LogVectorIndex(log);

        Assert.IsType<SqliteVectorIndex>(provider.GetRequiredService<IVectorIndex>());
        Assert.Equal(("", ""), (provider.GetRequiredService<IOptions<QdrantOptions>>().Value.Url, provider.GetRequiredService<IOptions<QdrantOptions>>().Value.ApiKey));
        Assert.Empty(log.Entries);
    }

    [Fact]
    public void AnUnknownBackend_IsRefused() =>
        Assert.Equal("Index:Backend is neither qdrant nor sqlite.", VectorIndexRegistration.DescribeFault(Settings(("Index:Backend", "postgres"))));

    /// <summary>The setting moved to options of its own; what an operator writes did not.</summary>
    [Theory]
    [InlineData(null, 0.85f)]
    [InlineData("0.5", 0.5f)]
    [InlineData("0", 0f)]
    public void TheDuplicateHint_IsStillReadFromItsKey(string? given, float expected)
    {
        var configuration = given is null ? Settings() : Settings(("Qdrant:SimilarityThreshold", given));

        var options = configuration.GetSection(DuplicateHintOptions.Section).Get<DuplicateHintOptions>() ?? new DuplicateHintOptions();

        Assert.Equal(expected, options.SimilarityThreshold);
    }

    [Theory]
    [InlineData("http://qdrant.example.test:6334", "", null)]
    [InlineData("https://qdrant.example.test:6334", Key, LogLevel.Information)]
    [InlineData("http://qdrant.example.test:6334", Key, LogLevel.Warning)]
    public void TheConnection_IsLoggedOnlyWithAKey_AndNeverTheKey(string url, string key, LogLevel? expected)
    {
        using var provider = Provider(Settings(("Qdrant:Url", url), ("Qdrant:ApiKey", key)));
        var log = new CapturingLogger<VectorIndexRegistrationTests>();

        provider.LogVectorIndex(log);

        if (expected is null)
        {
            Assert.Empty(log.Entries);
            return;
        }
        var entry = Assert.Single(log.Entries);
        Assert.Equal(expected, entry.Level);
        Assert.StartsWith($"Qdrant connection: {url}, with an API key", entry.Message);
        Assert.DoesNotContain(Key, entry.Message);
    }
}
