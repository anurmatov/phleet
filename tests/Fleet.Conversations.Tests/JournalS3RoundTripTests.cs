using Fleet.Conversations.Contracts;
using Fleet.Conversations.Journal;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleet.Conversations.Tests;

/// <summary>
/// The journal object store against a REAL S3-compatible bucket (#388).
/// </summary>
/// <remarks>
/// <para>
/// <see cref="JournalUploadTests"/> and <see cref="JournalObjectSweeperTests"/> run against a fake
/// bucket, which is right for them: they assert which keys exist and in what order. What no fake can
/// assert is that the three configuration choices in <see cref="S3ObjectStore"/> — path-style
/// addressing, a known-length stream, and <c>WHEN_REQUIRED</c> checksums — actually produce a byte
/// for byte object on a server that is not ours. Every one of those three has a failure mode that
/// looks like success in a fake: a fake bucket accepts the request whatever the addressing style,
/// reads as many bytes as it is handed, and never rejects a checksum trailer.
/// </para>
/// <para>
/// So the whole of <see cref="JournalObjectStoreContractTests"/> runs here on such a server, and only
/// what is particular to a bucket is written out below.
/// </para>
/// <para>
/// ⚠️ See <see cref="S3Fixture"/> for what the SeaweedFS substitution does NOT establish. These
/// tests do not cover the start-up credential classes.
/// </para>
/// </remarks>
[Collection("s3")]
public sealed class JournalS3RoundTripTests(S3Fixture fixture) : JournalObjectStoreContractTests
{
    // The bucket that authenticates, because that store builds its own client, as it does in Comms,
    // and because only there is a caller without credentials turned away.
    protected override IJournalObjectStore Open() => fixture.SignedStore();

    // Port 1 is never listening. The store must report a store failure — the state that leaves
    // the row `uploading` and answers the agent 503 — rather than throwing an unclassified
    // exception out of the route.
    protected override IJournalObjectStore OpenDown() => new S3ObjectStore(new JournalMediaOptions
    {
        Endpoint = "http://127.0.0.1:1",
        Bucket = "whatever",
        AccessKey = "any",
        SecretKey = "any",
        Region = "us-east-1",
        RequestTimeout = TimeSpan.FromSeconds(5),
    }, NullLogger.Instance);

    [Fact]
    public async Task The_probe_answers_for_the_configured_bucket_and_calls_a_missing_one_a_failure()
    {
        using var store = fixture.Store();
        Assert.True(await store.ProbeAsync());

        // A bucket that does not exist is a configuration the operator can fix, and Comms exits 1
        // on it rather than starting degraded. That distinction is `ProbeFailure`, not false —
        // the difference between "retry every 30 s" and "the deployment is wrong".
        using var missing = fixture.Store("journal-no-such-" + Guid.NewGuid().ToString("N")[..8]);
        await Assert.ThrowsAsync<JournalProbeFailureException>(() => missing.ProbeAsync());
    }
}
