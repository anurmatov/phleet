using Fleet.Comms;
using Fleet.Comms.Configuration;
using Fleet.Conversations.Contracts;
using Fleet.Conversations.Journal;
using Microsoft.Extensions.DependencyInjection;

namespace Fleet.Conversations.Tests;

/// <summary>The one registration of the object store, as Comms calls it. Nothing here connects.</summary>
public sealed class JournalObjectStoreRegistrationTests
{
    private static ServiceProvider Provider(Action<MediaOptions> media)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.Configure<CommsOptions>(options =>
        {
            options.ConversationConnectionString = "Server=db.example.test;";
            media(options.Media);
        });
        services.AddJournalMedia();
        return services.BuildServiceProvider();
    }

    [Fact]
    public void The_store_is_one_S3_store_that_only_the_interface_resolves()
    {
        using var provider = Provider(media =>
        {
            media.Endpoint = "http://store.example.test:9000";
            media.AccessKey = "synthetic-access";
            media.SecretKey = "synthetic-secret";
        });

        var store = provider.GetRequiredService<IJournalObjectStore>();

        Assert.Equal(TimeSpan.FromSeconds(30), Assert.IsType<S3ObjectStore>(store).RequestTimeout);
        Assert.Same(store, provider.GetRequiredService<IJournalObjectStore>());
        Assert.Same(store, provider.GetRequiredService<MySqlJournalObjectStore>().Bytes);
        Assert.Null(provider.GetService<S3ObjectStore>());

        // Another assembly cannot name the store, so it cannot build a second one by hand.
        Assert.False(typeof(S3ObjectStore).IsVisible);
    }

    /// <summary>Asked for on an install without media, it says which setting is missing.</summary>
    [Fact]
    public void Without_an_endpoint_there_is_no_store_to_resolve()
    {
        using var provider = Provider(_ => { });

        var refusal = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IJournalObjectStore>());

        Assert.StartsWith("Comms__Media__Endpoint is not configured", refusal.Message);
    }

    [Fact]
    public void Every_setting_reaches_the_store()
    {
        var media = new MediaOptions
        {
            Endpoint = "http://store.example.test:9000",
            Bucket = "example-bucket",
            AccessKey = "synthetic-access",
            SecretKey = "synthetic-secret",
            Region = "example-region",
        };

        Assert.Equal(
            new JournalMediaOptions
            {
                Endpoint = "http://store.example.test:9000",
                Bucket = "example-bucket",
                AccessKey = "synthetic-access",
                SecretKey = "synthetic-secret",
                Region = "example-region",
                RequestTimeout = TimeSpan.FromSeconds(30),
            },
            media.ToObjectStoreOptions());
    }
}
