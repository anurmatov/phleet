using Fleet.Memory.Configuration;
using Microsoft.Extensions.Options;

namespace Fleet.Memory.Data;

/// <summary>
/// The one place that says which search index fleet-memory runs on: <c>Index:Backend</c> is
/// <c>qdrant</c>, the default, or <c>sqlite</c>. The rest of the service is given an
/// <see cref="IVectorIndex"/> and cannot ask the container for the store behind it. On SQLite no
/// <c>Qdrant:*</c> connection setting is read, so what an earlier set-up left behind does no harm.
/// </summary>
internal static class VectorIndexRegistration
{
    private const string BackendKey = "Index:Backend";
    private const string Qdrant = "qdrant";
    private const string Sqlite = "sqlite";

    /// <summary>Compose hands an unset variable over as an empty string: that is the default too.</summary>
    private static string Backend(IConfiguration configuration) =>
        configuration[BackendKey]?.Trim().ToLowerInvariant() is { Length: > 0 } given ? given : Qdrant;

    /// <summary>
    /// What makes the index settings unusable, or null. Read from the raw configuration, so that the
    /// caller can refuse to start before anything is built or connected.
    /// </summary>
    public static string? DescribeFault(IConfiguration configuration) => Backend(configuration) switch
    {
        Qdrant => QdrantConnection.DescribeFault(
            configuration[$"{QdrantOptions.Section}:Url"], configuration[$"{QdrantOptions.Section}:ApiKey"]),
        Sqlite => null,
        _ => $"{BackendKey} is neither {Qdrant} nor {Sqlite}.",
    };

    /// <summary>Registers the search index and the settings it is built from.</summary>
    public static IServiceCollection AddVectorIndex(this IServiceCollection services, IConfiguration configuration)
    {
        if (Backend(configuration) == Sqlite)
            return services.AddSingleton<IVectorIndex, SqliteVectorIndex>();

        services.Configure<QdrantOptions>(configuration.GetSection(QdrantOptions.Section));
        services.AddSingleton<IVectorIndex, VectorStore>();
        return services;
    }

    /// <summary>
    /// Said only when a key is in use (nothing new is logged otherwise), and never the key. Over
    /// http the key is not encrypted, so that is a warning.
    /// </summary>
    public static void LogVectorIndex(this IServiceProvider services, ILogger logger)
    {
        var options = services.GetRequiredService<IOptions<QdrantOptions>>().Value;
        if (string.IsNullOrWhiteSpace(options.ApiKey)) return;

        var connection = QdrantConnection.From(options);
        if (connection.Https)
            logger.LogInformation("Qdrant connection: {Connection}", connection);
        else
            logger.LogWarning(
                "Qdrant connection: {Connection}. The API key is sent unencrypted over http: use this only on a trusted private network",
                connection);
    }
}
