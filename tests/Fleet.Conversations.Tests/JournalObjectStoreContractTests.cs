using System.Net;
using System.Security.Cryptography;
using Fleet.Conversations.Contracts;
using Fleet.Conversations.Journal;
using Fleet.Protocol;

namespace Fleet.Conversations.Tests;

/// <summary>
/// What every <see cref="IJournalObjectStore"/> must do, whatever is behind it. A store joins by
/// deriving from this class: <see cref="InMemoryJournalObjectStoreTests"/> holds the fake the rest of
/// the suite relies on to the same rules, <see cref="LocalFileJournalObjectStoreTests"/> runs them
/// against a directory, and <see cref="JournalS3RoundTripTests"/> against a real bucket.
/// </summary>
/// <remarks>
/// ⚠️ CI picks the real-bucket tests by the words <c>JournalS3</c> in the full name, and runs
/// everything else without a bucket. A derived class belongs to one job or the other by its name.
/// </remarks>
public abstract class JournalObjectStoreContractTests : IAsyncLifetime
{
    private readonly List<string> _keys = [];

    /// <summary>The store under test, working.</summary>
    protected IJournalObjectStore Store { get; private set; } = null!;

    /// <summary>The same kind of store, configured and not answering.</summary>
    protected IJournalObjectStore Down { get; private set; } = null!;

    protected abstract IJournalObjectStore Open();

    protected abstract IJournalObjectStore OpenDown();

    public virtual Task InitializeAsync()
    {
        Store = Open();
        Down = OpenDown();
        return Task.CompletedTask;
    }

    public virtual async Task DisposeAsync()
    {
        // The bucket can be shared, and other tests count what is under the journal prefix.
        foreach (var key in _keys) await Store.DeleteAsync(key);
        (Store as IDisposable)?.Dispose();
        (Down as IDisposable)?.Dispose();
    }

    [Fact]
    public async Task A_put_streams_the_declared_length_and_reports_the_digest_the_bytes_make()
    {
        var bytes = RandomBytes(4096);

        await using var body = new MemoryStream(bytes);
        var result = await Store.PutAsync(NewKey(), body, bytes.LongLength, "image/jpeg");

        Assert.True(result.Succeeded, $"the store reported {nameof(result.StoreFailure)}");
        Assert.False(result.Overflow);
        Assert.Equal(bytes.LongLength, result.ByteSize);

        // The digest the store computed, not the one the caller claimed. This is the assertion the
        // dedup rule rests on: a committed object's digest is what the bucket holds.
        Assert.Equal(Digest(bytes), result.Sha256);
    }

    /// <summary>
    /// Larger than one read of any store, from both shapes of body: one that knows its length, and
    /// an HTTP request body, which does not and has to be told through <c>contentLength</c>.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_object_written_through_the_store_reads_back_byte_identical(bool seekable)
    {
        var bytes = RandomBytes(300_007);
        var key = NewKey();

        await using (Stream body = seekable ? new MemoryStream(bytes) : new RequestBody(bytes))
        {
            var written = await Store.PutAsync(
                key, body, bytes.LongLength, "application/octet-stream",
                contentLength: seekable ? null : bytes.LongLength);
            Assert.True(written.Succeeded);
            Assert.Equal(Digest(bytes), written.Sha256);
        }

        Assert.True(await Store.ExistsAsync(key));
        Assert.Equal(bytes, await ReadAsync(key));
    }

    [Fact]
    public async Task A_body_longer_than_the_declared_size_overflows_rather_than_truncating()
    {
        var key = NewKey();

        // Declared 10 bytes, offered 5_000. A store that read the whole stream would write an
        // object nothing's row describes; one that truncated would write an object whose digest
        // matches nothing.
        await using var body = new MemoryStream(new byte[5_000]);
        var result = await Store.PutAsync(key, body, 10, "image/png");

        Assert.False(result.Succeeded);
        Assert.True(result.Overflow);

        // The caller's contract is that it deletes an overflowed object. Leaving it is acceptable
        // for the store, so assert the ANSWER rather than the bucket, then clean up.
        await Store.DeleteAsync(key);
        Assert.False(await Store.ExistsAsync(key));
    }

    [Fact]
    public async Task A_missing_object_is_absent_rather_than_an_error()
    {
        var key = NewKey();

        Assert.False(await Store.ExistsAsync(key));
        Assert.Null(await Store.GetAsync(key));

        // Deleting a missing object is success: the sweeper must converge on repeat runs.
        await Store.DeleteAsync(key);
    }

    [Fact]
    public async Task A_deleted_object_is_gone_and_deleting_it_again_succeeds()
    {
        var key = NewKey();
        await PutAsync(key, RandomBytes(64));

        await Store.DeleteAsync(key);
        await Store.DeleteAsync(key);

        Assert.False(await Store.ExistsAsync(key));
        Assert.Null(await Store.GetAsync(key));
        Assert.DoesNotContain(await Store.ListAsync(JournalObjectKeys.Prefix), o => o.Key == key);
    }

    /// <summary>A retried upload writes its key again. The last write wins whole, and only there.</summary>
    [Fact]
    public async Task A_second_put_replaces_the_object_and_touches_no_other_key()
    {
        var (key, neighbour) = (NewKey(), NewKey());
        var (first, second, other) = (RandomBytes(5_000), RandomBytes(700), RandomBytes(900));
        await PutAsync(key, first);
        await PutAsync(neighbour, other);

        await PutAsync(key, second);

        Assert.Equal(second, await ReadAsync(key));
        Assert.Equal(other, await ReadAsync(neighbour));
        Assert.Single(await Store.ListAsync(JournalObjectKeys.Prefix), o => o.Key == key);

        await Store.DeleteAsync(key);
        Assert.Equal(other, await ReadAsync(neighbour));
    }

    [Fact]
    public async Task The_listing_sees_journal_keys_and_is_not_truncated_at_the_first_page()
    {
        // Enough objects to cross a page boundary on a store that defaults to 1000 would need 1000
        // keys, which is not worth a CI minute. What IS worth one: the listing follows the
        // continuation token rather than returning page 1, which is asserted by writing more than
        // any smaller internal page size and counting what comes back.
        var written = new List<string>();
        for (var i = 0; i < 12; i++)
        {
            written.Add(NewKey());
            await PutAsync(written[^1], new byte[32]);
        }

        var listed = await Store.ListAsync(JournalObjectKeys.Prefix);
        var mine = listed.Select(k => k.Key).Intersect(written).ToArray();

        Assert.Equal(written.Count, mine.Length);

        // Every listed key carries a modification time, because the orphan sweep ages on it. A
        // server that omitted it would make every object look brand new and never be swept.
        Assert.All(listed.Where(k => written.Contains(k.Key)),
            k => Assert.True(k.LastModified > DateTimeOffset.UtcNow.AddDays(-1),
                $"{nameof(JournalObjectListing.LastModified)} is not populated by this store"));

        // Only what the prefix names, and nothing is an empty listing rather than an error.
        Assert.Equal(written[0], Assert.Single(await Store.ListAsync(written[0])).Key);
        Assert.Empty(await Store.ListAsync(NewKey()));
    }

    /// <summary>
    /// A write reports the failure in its result, without a digest or a size anyone could record.
    /// Everything else throws the one exception callers know, so that "the store is down" is never
    /// read as "the object is not there".
    /// </summary>
    [Fact]
    public async Task A_store_that_is_not_answering_is_unavailable_not_broken()
    {
        Assert.True(await Store.ProbeAsync());
        Assert.True(await Store.ProbeAnonymousAsync());
        Assert.False(await Down.ProbeAsync());
        Assert.False(await Down.ProbeAnonymousAsync());

        var key = NewKey();
        await using var body = new MemoryStream(new byte[16]);
        Assert.Equal(JournalObjectWriteResult.Failed(), await Down.PutAsync(key, body, 16, "image/jpeg"));

        await Assert.ThrowsAsync<JournalObjectStoreUnavailableException>(() => Down.GetAsync(key));
        await Assert.ThrowsAsync<JournalObjectStoreUnavailableException>(() => Down.ExistsAsync(key));
        await Assert.ThrowsAsync<JournalObjectStoreUnavailableException>(() => Down.DeleteAsync(key));
        await Assert.ThrowsAsync<JournalObjectStoreUnavailableException>(() => Down.ListAsync(JournalObjectKeys.Prefix));
    }

    /// <summary>
    /// The row is written before the bytes, so it is what an outage must not damage: a PUT that
    /// fails leaves it <c>uploading</c> and the same upload completes later, and a sweep that cannot
    /// delete the bytes keeps the row that names them.
    /// </summary>
    [Fact]
    public async Task An_outage_leaves_the_row_as_it_was_and_the_next_attempt_finishes()
    {
        var mysql = new MySqlFixture();
        await mysql.InitializeAsync();
        try
        {
            await using var down = await S3UploadHost.StartAsync(mysql.ConnectionString, Down);
            await using var up = await S3UploadHost.StartAsync(mysql.ConnectionString, Store);
            var bytes = RandomBytes(2048);
            var upload = await down.DeclareAsync("agent1", Digest(bytes), bytes.LongLength, "image/jpeg");
            var key = Track(Assert.Single(await down.ObjectKeysAsync()));

            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await down.PutAsync("agent1", upload, bytes)).StatusCode);
            Assert.Equal("uploading", await down.ScalarAsync("SELECT state FROM journal_objects"));
            Assert.False(await Store.ExistsAsync(key));

            Assert.Equal(HttpStatusCode.OK, (await up.PutAsync("agent1", upload, bytes)).StatusCode);
            Assert.Equal("uploaded", await up.ScalarAsync("SELECT state FROM journal_objects"));
            Assert.Equal(bytes, await ReadAsync(key));

            // Nobody commits it, so a day later it is the sweeper's.
            var deferred = await down.SweepAsync(hours: 24);
            Assert.Equal((0, true), (deferred.Abandoned, deferred.Failures > 0));
            Assert.Equal("uploaded", await down.ScalarAsync("SELECT state FROM journal_objects"));

            var swept = await up.SweepAsync(hours: 24);
            Assert.Equal((1, 0), (swept.Abandoned, swept.Failures));
            Assert.Empty(await up.ObjectKeysAsync());
            Assert.False(await Store.ExistsAsync(key));
        }
        finally
        {
            await mysql.DisposeAsync();
        }
    }

    private string NewKey() => Track(JournalObjectKeys.For(Ulid.NewUlid()));

    private string Track(string key)
    {
        _keys.Add(key);
        return key;
    }

    private async Task PutAsync(string key, byte[] bytes)
    {
        await using var body = new MemoryStream(bytes);
        Assert.True((await Store.PutAsync(key, body, bytes.LongLength, "image/jpeg")).Succeeded);
    }

    private async Task<byte[]> ReadAsync(string key)
    {
        var read = await Store.GetAsync(key);
        Assert.NotNull(read);

        using var copy = new MemoryStream();
        await using (read.Content) await read.Content.CopyToAsync(copy);
        Assert.Equal(copy.Length, read.ByteSize);
        return copy.ToArray();
    }

    private static byte[] RandomBytes(int length)
    {
        var bytes = new byte[length];
        Random.Shared.NextBytes(bytes);
        return bytes;
    }

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>
    /// A body the way a web server hands it over: no length, no seeking, no synchronous reads, and
    /// fewer bytes per read than were asked for.
    /// </summary>
    private sealed class RequestBody(byte[] bytes) : Stream
    {
        private int _at;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = Math.Min(Math.Min(buffer.Length, 1_000), bytes.Length - _at);
            bytes.AsMemory(_at, count).CopyTo(buffer);
            _at += count;
            return ValueTask.FromResult(count);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new InvalidOperationException("Synchronous operations are disallowed.");

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>The contract on the fake the upload and sweeper suites use, so the two cannot drift.</summary>
public sealed class InMemoryJournalObjectStoreTests : JournalObjectStoreContractTests
{
    protected override IJournalObjectStore Open() => new FakeBucket { ListingAge = DateTimeOffset.UtcNow };

    protected override IJournalObjectStore OpenDown() => new FakeBucket { Reachable = false };
}
