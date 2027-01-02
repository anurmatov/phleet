using Fleet.Comms;
using Fleet.Comms.Configuration;
using Fleet.Conversations.Contracts;
using Fleet.Conversations.Journal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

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

    /// <summary>Unset, empty or spelled out: the bucket is what an install has without choosing.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("s3")]
    [InlineData(" S3 ")]
    public void The_bucket_is_the_default(string? backend)
    {
        using var provider = Provider(media =>
        {
            media.Endpoint = "http://store.example.test:9000";
            media.AccessKey = "synthetic-access";
            media.SecretKey = "synthetic-secret";
            // Set where a mistake would show: this directory is none.
            media.RootPath = "not-a-directory";
            if (backend is not null) media.Backend = backend;
        });

        Assert.IsType<S3ObjectStore>(provider.GetRequiredService<IJournalObjectStore>());
    }

    /// <summary>No endpoint, bucket or credential is asked for, and the store is the one everything shares.</summary>
    [Theory]
    [InlineData("local")]
    [InlineData(" Local ")]
    public void A_local_directory_is_chosen_by_name(string backend)
    {
        using var provider = Provider(media =>
        {
            media.Backend = backend;
            media.RootPath = Path.GetTempPath();
        });

        var store = Assert.IsType<LocalFileJournalObjectStore>(provider.GetRequiredService<IJournalObjectStore>());

        Assert.Same(store, provider.GetRequiredService<MySqlJournalObjectStore>().Bytes);
        Assert.Null(provider.GetService<LocalFileJournalObjectStore>());
        Assert.False(typeof(LocalFileJournalObjectStore).IsVisible);
    }

    /// <summary>A backend there is none of, or a directory that cannot be used, opens no store at all.</summary>
    [Theory]
    [InlineData("synthetic-typo", "/", "media_backend_invalid")]
    [InlineData("s3,local", "/", "media_backend_invalid")]
    [InlineData("local", "", "media_root_invalid")]
    [InlineData("local", ".", "media_root_invalid")]
    [InlineData("local", "/no/such/synthetic-root", "media_root_invalid")]
    [InlineData("local", "/dev/null", "media_root_invalid")]
    public void Settings_that_cannot_work_are_refused_without_repeating_them(string backend, string root, string code)
    {
        var options = new MediaOptions
        {
            Backend = backend,
            RootPath = root,
            Endpoint = "http://store.example.test:9000",
            AccessKey = "synthetic-access",
            SecretKey = "synthetic-secret",
        }.ToObjectStoreOptions();

        var refusal = Assert.Throws<ArgumentException>(
            () => JournalObjectStoreRegistration.Open(options, NullLoggerFactory.Instance));

        Assert.StartsWith(code + ":", refusal.Message);
        Assert.DoesNotContain("synthetic", refusal.Message);
        Assert.DoesNotContain("/dev/null", refusal.Message);
    }

    [Fact]
    public void Every_setting_reaches_the_store()
    {
        var media = new MediaOptions
        {
            Backend = "local",
            RootPath = "/example/root",
            Endpoint = "http://store.example.test:9000",
            Bucket = "example-bucket",
            AccessKey = "synthetic-access",
            SecretKey = "synthetic-secret",
            Region = "example-region",
        };

        Assert.Equal(
            new JournalMediaOptions
            {
                Backend = "local",
                RootPath = "/example/root",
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
