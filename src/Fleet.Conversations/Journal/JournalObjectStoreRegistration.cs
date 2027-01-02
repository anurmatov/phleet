using Fleet.Conversations.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Fleet.Conversations.Journal;

/// <summary>
/// The one place that says which object store the journal's media live in: an S3-compatible bucket.
/// Everything outside this assembly is given an <see cref="IJournalObjectStore"/> and cannot name
/// the store behind it.
/// </summary>
public static class JournalObjectStoreRegistration
{
    /// <summary>
    /// Registers the store. A factory, not an instance: the store holds a client and credentials, so
    /// nothing is built, and <paramref name="options"/> is not read, until something asks for it.
    /// </summary>
    public static IServiceCollection AddJournalObjectStore(
        this IServiceCollection services, Func<IServiceProvider, JournalMediaOptions> options)
    {
        services.TryAddSingleton(provider =>
            Open(options(provider), provider.GetRequiredService<ILoggerFactory>()));
        return services;
    }

    /// <summary>
    /// The same store, built directly: for the journal listener, which has one of its own and probes
    /// it before anything is served, and for the operator commands, which have no container to ask.
    /// </summary>
    /// <exception cref="ArgumentException">The settings are unusable. Never contains a value of one.</exception>
    public static IJournalObjectStore Open(JournalMediaOptions options, ILoggerFactory loggers) =>
        new S3ObjectStore(options, loggers.CreateLogger<S3ObjectStore>());
}
