using System.Runtime.Versioning;
using System.Security.Cryptography;
using Fleet.Comms.Configuration;
using Fleet.Conversations.Contracts;
using Fleet.Conversations.Journal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleet.Conversations.Tests;

/// <summary>
/// The store on a local disk: the whole shared contract, and below it what is particular to files.
/// It needs no bucket.
/// </summary>
[UnsupportedOSPlatform("windows")] // It reads and sets file modes.
public sealed class LocalFileJournalObjectStoreTests : JournalObjectStoreContractTests
{
    private const string Key = "j1/01JABCDEFGHJKMNPQRSTVWXYZ0";

    /// <summary>Everything a test makes is below this, the root of the store and what is outside of it.</summary>
    private readonly DirectoryInfo _scratch = Directory.CreateTempSubdirectory("journal-local-");
    private readonly Captured _log = new();

    private string Root => Path.Combine(_scratch.FullName, "root");

    protected override IJournalObjectStore Open() => OpenAt(Root);

    /// <summary>A volume that was there at the start and is not mounted any more.</summary>
    protected override IJournalObjectStore OpenDown()
    {
        var gone = Path.Combine(_scratch.FullName, "gone");
        var store = OpenAt(gone);
        Directory.Delete(gone);
        return store;
    }

    public override async Task DisposeAsync()
    {
        // The tests that take the root away or put a link in it have nothing of the contract's left.
        if (Directory.Exists(Root) && new DirectoryInfo(Path.Combine(Root, "j1")).LinkTarget is null)
            await base.DisposeAsync();
        _scratch.Delete(recursive: true);
    }

    [Theory]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("/etc/passwd")]
    [InlineData("j1/")]
    [InlineData("j1//a")]
    [InlineData("..")]
    [InlineData("../outside")]
    [InlineData("j1/../../outside")]
    [InlineData("j1/./a")]
    [InlineData("j1/a\0b")]
    [InlineData("j1/a\nb")]
    [InlineData("C:/outside")]
    [InlineData("C:\\outside")]
    [InlineData("j1\\..\\..\\outside")]
    [InlineData(".tmp/a")]
    public async Task An_unsafe_key_is_refused_and_touches_nothing(string key)
    {
        var outside = Path.Combine(_scratch.FullName, "outside");
        await File.WriteAllTextAsync(outside, "not ours");
        var before = Everything();

        foreach (var call in new Func<Task>[]
        {
            () => Store.PutAsync(key, new MemoryStream([1]), 1, "image/jpeg"),
            () => Store.GetAsync(key),
            () => Store.ExistsAsync(key),
            () => Store.DeleteAsync(key),
        })
        {
            var refusal = await Assert.ThrowsAsync<ArgumentException>(call);
            Assert.Equal("not a usable object key (Parameter 'objectKey')", refusal.Message);
        }

        Assert.Equal(before, Everything());
        Assert.Equal("not ours", await File.ReadAllTextAsync(outside));
    }

    /// <summary>A listing reads a directory too, so the part of its prefix that names one is held to the same rule.</summary>
    [Fact]
    public async Task A_listing_cannot_leave_the_root()
    {
        await File.WriteAllTextAsync(Path.Combine(_scratch.FullName, "outside"), "not ours");

        await Assert.ThrowsAsync<ArgumentException>(() => Store.ListAsync("../"));
        await Assert.ThrowsAsync<ArgumentException>(() => Store.ListAsync(_scratch.FullName + "/"));
    }

    /// <summary>
    /// A link below the root leads wherever it says. It is a fault of the disk and not of the key, so
    /// it is the failure every caller already handles: one in the way must not end a sweep.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_link_below_the_root_is_never_followed(bool directory)
    {
        var outside = _scratch.CreateSubdirectory("outside").FullName;
        var target = Path.Combine(outside, Path.GetFileName(Key));
        await File.WriteAllTextAsync(target, "not ours");

        if (directory) Directory.CreateSymbolicLink(Path.Combine(Root, "j1"), outside);
        else
        {
            Directory.CreateDirectory(Path.Combine(Root, "j1"));
            File.CreateSymbolicLink(Path.Combine(Root, Key), target);
        }

        Assert.Equal(JournalObjectWriteResult.Failed(),
            await Store.PutAsync(Key, new MemoryStream([1]), 1, "image/jpeg"));
        await Assert.ThrowsAsync<JournalObjectStoreUnavailableException>(() => Store.GetAsync(Key));
        await Assert.ThrowsAsync<JournalObjectStoreUnavailableException>(() => Store.ExistsAsync(Key));
        await Assert.ThrowsAsync<JournalObjectStoreUnavailableException>(() => Store.DeleteAsync(Key));

        if (directory)
            await Assert.ThrowsAsync<JournalObjectStoreUnavailableException>(() => Store.ListAsync("j1/"));
        else
            Assert.Empty(await Store.ListAsync("j1/"));

        Assert.Equal("not ours", await File.ReadAllTextAsync(target));
        Assert.Equal([target], Directory.GetFiles(outside));
    }

    /// <summary>
    /// While bytes arrive, nobody sees them: the key is absent, or is still the object it was. That
    /// stays so when the upload ends in any way but a complete one, and no temporary file is left.
    /// </summary>
    [Theory]
    [InlineData("cancelled", false)]
    [InlineData("cancelled", true)]
    [InlineData("cancelled at the end", false)]
    [InlineData("cancelled at the end", true)]
    [InlineData("too short", false)]
    [InlineData("too short", true)]
    [InlineData("shorter than its stated length", false)]
    [InlineData("shorter than its stated length", true)]
    [InlineData("broken", false)]
    [InlineData("broken", true)]
    [InlineData("too long", false)]
    [InlineData("too long", true)]
    public async Task An_unfinished_write_is_never_visible_and_leaves_nothing(string end, bool replaces)
    {
        byte[] old = [7, 7, 7];
        if (replaces) await Store.PutAsync(Key, new MemoryStream(old), old.Length, "image/jpeg");

        using var cancel = new CancellationTokenSource();
        var body = new PausedBody(new byte[1_000], end switch
        {
            "broken" => () => throw new IOException("the client went away"),
            "too long" => () => new byte[10_000],
            // The last read answers "no more bytes", and the sender is gone by then.
            "cancelled at the end" => () => { cancel.Cancel(); return []; },
            _ => () => [],
        });
        // Cancelled at the end, all of the declared bytes have arrived: only the cancellation is wrong.
        var declared = end == "cancelled at the end" ? 1_000 : 2_000;
        var put = Store.PutAsync(Key, body, declared, "image/jpeg", cancel.Token,
            contentLength: end is "cancelled at the end" or "shorter than its stated length" ? declared : null);
        await body.Paused;

        Assert.Single(PendingFiles());
        await AssertIsAsync(replaces ? old : null);

        if (end == "cancelled") await cancel.CancelAsync();
        else body.Continue();

        Assert.Equal(end == "too long" ? JournalObjectWriteResult.Overflowed() : JournalObjectWriteResult.Failed(), await put);
        await AssertIsAsync(replaces ? old : null);
        Assert.Empty(PendingFiles());
    }

    /// <summary>
    /// While bytes arrive, a directory of the store is replaced by a link to one that is not ours and
    /// has a file of the very name the upload uses there. That file is not overwritten, not published
    /// as the object and not deleted.
    /// </summary>
    [Theory]
    [InlineData("j1")]
    [InlineData(".tmp")]
    public async Task A_link_that_appears_during_an_upload_is_not_followed(string directory)
    {
        byte[] old = [7, 7, 7], notOurs = [8, 8, 8];
        await Store.PutAsync(Key, new MemoryStream(old), old.Length, "image/jpeg");
        var body = new PausedBody([1, 2, 3], () => []);
        var put = Store.PutAsync(Key, body, 3, "image/jpeg");
        await body.Paused;

        var name = Path.GetFileName(directory == "j1" ? Key : Assert.Single(PendingFiles()));
        var outside = Path.Combine(_scratch.CreateSubdirectory("outside").FullName, name);
        await File.WriteAllBytesAsync(outside, notOurs);
        var moved = Path.Combine(_scratch.FullName, "moved");
        Directory.Move(Path.Combine(Root, directory), moved);
        Directory.CreateSymbolicLink(Path.Combine(Root, directory), Path.GetDirectoryName(outside)!);
        body.Continue();

        Assert.Equal(JournalObjectWriteResult.Failed(), await put);
        Assert.Equal(outside, Assert.Single(Directory.GetFiles(Path.GetDirectoryName(outside)!)));
        Assert.Equal(notOurs, await File.ReadAllBytesAsync(outside));
        Assert.Equal(old, await File.ReadAllBytesAsync(directory == "j1" ? Path.Combine(moved, name) : Path.Combine(Root, Key)));
    }

    [Fact]
    public async Task Objects_outlive_the_process_and_what_it_left_unfinished_does_not()
    {
        var bytes = RandomNumberGenerator.GetBytes(200_000);
        await Store.PutAsync(Key, new MemoryStream(bytes), bytes.Length, "image/jpeg");

        // What two processes that were killed would leave: one just now, which could also be another
        // process still writing, and one a while ago.
        var young = Path.Combine(Root, ".tmp", "young");
        var old = Path.Combine(Root, ".tmp", "old");
        await File.WriteAllBytesAsync(young, bytes);
        await File.WriteAllBytesAsync(old, bytes);
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-2));

        var restarted = Open();

        Assert.True(await restarted.ProbeAsync());
        Assert.Equal([young], PendingFiles());
        Assert.Equal(Key, Assert.Single(await restarted.ListAsync("")).Key);

        var read = await restarted.GetAsync(Key);
        await using var content = read!.Content;
        Assert.Equal(SHA256.HashData(bytes), await SHA256.HashDataAsync(content));
    }

    /// <summary>
    /// Several uploads, reads and deletes of one key at once. Each read is one whole version or none,
    /// and nothing fails because another call was there first.
    /// </summary>
    [Fact]
    public async Task Calls_on_one_key_do_not_disturb_each_other()
    {
        var versions = Enumerable.Range(0, 4).Select(_ => RandomNumberGenerator.GetBytes(150_000)).ToArray();
        var digests = versions.Select(v => Convert.ToHexStringLower(SHA256.HashData(v))).ToHashSet();
        var reads = 0;

        // Until enough was read meanwhile, which on a busy machine can take longer than the writes.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var writers = versions.Select(version => Task.Run(async () =>
        {
            for (var i = 0; i < 25 || Volatile.Read(ref reads) < 20; i++)
                Assert.True((await Store.PutAsync(
                    Key, new MemoryStream(version), version.Length, "image/jpeg", deadline.Token)).Succeeded);
        })).ToArray();
        var written = Task.WhenAll(writers);

        var others = Enumerable.Range(0, 4).Select(n => Task.Run(async () =>
        {
            while (!written.IsCompleted)
            {
                if (n == 0) await Store.DeleteAsync(Key);
                await Store.ExistsAsync(Key);
                Assert.All(await Store.ListAsync("j1/"), listed => Assert.Equal(Key, listed.Key));
                if (await Store.GetAsync(Key) is not { } read) continue;

                await using var content = read.Content;
                Assert.Equal(150_000, read.ByteSize);
                Assert.Contains(Convert.ToHexStringLower(await SHA256.HashDataAsync(content)), digests);
                Interlocked.Increment(ref reads);
            }
        })).ToArray();

        await Task.WhenAll([written, .. others]);
        Assert.Empty(PendingFiles());
    }

    [Fact]
    public async Task A_reader_keeps_the_bytes_it_opened()
    {
        byte[] first = [1, 2, 3], second = [4, 5];
        await Store.PutAsync(Key, new MemoryStream(first), first.Length, "image/jpeg");
        await using var opened = (await Store.GetAsync(Key))!.Content;

        await Store.PutAsync(Key, new MemoryStream(second), second.Length, "image/jpeg");
        await AssertIsAsync(second);
        await Store.DeleteAsync(Key);

        using var copy = new MemoryStream();
        await opened.CopyToAsync(copy);
        Assert.Equal(first, copy.ToArray());
    }

    /// <summary>
    /// The sweeper deletes what the listing names, by that name. A file somebody else put there has
    /// none the store would take back, and one such file must not end every sweep.
    /// </summary>
    [Fact]
    public async Task Files_that_are_not_objects_are_not_listed()
    {
        await Store.PutAsync(Key, new MemoryStream([1]), 1, "image/jpeg");
        await File.WriteAllTextAsync(Path.Combine(Root, "j1", ".DS_Store"), "");
        await File.WriteAllTextAsync(Path.Combine(Root, "j1", "a:b"), "");

        foreach (var prefix in new[] { "", "j1/", "j1/0" })
            Assert.Equal(Key, Assert.Single(await Store.ListAsync(prefix)).Key);
    }

    /// <summary>A bucket is private by its credentials. A file is by its mode.</summary>
    [Fact]
    public async Task An_object_is_readable_by_its_owner_only()
    {
        await Store.PutAsync(Key, new MemoryStream([1]), 1, "image/jpeg");

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(Root, Key)));
    }

    /// <summary>The path in a file system's message is the key, which must reach no log and no caller.</summary>
    [Fact]
    public async Task A_failure_names_neither_the_key_nor_the_directory()
    {
        await Down.PutAsync(Key, new MemoryStream([1]), 1, "image/jpeg");
        await Down.ProbeAsync();

        // A directory in the place of the object: here the system itself refuses, and says where.
        Directory.CreateDirectory(Path.Combine(Root, Key));
        await Store.PutAsync(Key, new MemoryStream([1]), 1, "image/jpeg");

        foreach (var call in new Func<Task>[]
        {
            () => Down.GetAsync(Key), () => Down.ExistsAsync(Key), () => Down.DeleteAsync(Key), () => Down.ListAsync(Key),
            () => Store.GetAsync(Key), () => Store.DeleteAsync(Key),
        })
        {
            var thrown = await Assert.ThrowsAsync<JournalObjectStoreUnavailableException>(call);
            Assert.DoesNotContain(Path.GetFileName(Key), thrown.ToString());
            Assert.DoesNotContain(_scratch.Name, thrown.ToString());
        }

        Assert.Equal(9, _log.Lines.Count);
        Assert.All(_log.Lines, line =>
        {
            Assert.StartsWith("journal object store directory failed a ", line);
            Assert.DoesNotContain(Path.GetFileName(Key), line);
            Assert.DoesNotContain(_scratch.Name, line);
        });
    }

    // ── readiness ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Media_follow_the_directory_going_away_and_coming_back()
    {
        using var gate = new JournalMediaHealth(Store, NullLogger.Instance);
        Assert.True(await gate.ProbeOnceAsync(default));
        Assert.Equal("enabled", gate.MediaState);

        var away = Root + "-away";
        Directory.Move(Root, away);
        Assert.False(await gate.ProbeOnceAsync(default));
        Assert.Equal("degraded", gate.MediaState);
        Assert.False(Directory.Exists(Root), "an unmounted directory must not be made again");

        Directory.Move(away, Root);
        Assert.True(await gate.ProbeOnceAsync(default));
        Assert.Empty(PendingFiles());
    }

    /// <summary>
    /// <c>/sys</c> is a directory nobody can make a file in, root included, which a mode on a
    /// directory of our own is not. Waiting does not repair it, so it is not a store that is down.
    /// </summary>
    [Fact]
    public async Task A_directory_that_cannot_be_written_to_is_for_the_operator_to_fix()
    {
        var store = OpenAt("/sys");

        var failure = await Assert.ThrowsAsync<JournalProbeFailureException>(() => store.ProbeAsync());
        Assert.Equal("root_not_writable", failure.Code);

        using var gate = new JournalMediaHealth(store, _log);
        Assert.False(await gate.ProbeOnceAsync(default));
        Assert.Contains("journal media root_not_writable", _log.Lines);
    }

    /// <summary>
    /// The same for each directory an upload writes to, once it is there and the root is not asked
    /// any more. Root is not bound by a mode, so for root the directory is still a good one.
    /// </summary>
    [Theory]
    [InlineData(".tmp")]
    [InlineData("j1")]
    public async Task A_directory_that_became_read_only_closes_media_until_it_is_writable_again(string directory)
    {
        using var gate = new JournalMediaHealth(Store, NullLogger.Instance);
        Assert.True(await gate.ProbeOnceAsync(default));

        var path = Path.Combine(Root, directory);
        var writable = File.GetUnixFileMode(path);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            if (Environment.IsPrivilegedProcess) Assert.True(await gate.ProbeOnceAsync(default));
            else
            {
                await Assert.ThrowsAsync<JournalProbeFailureException>(() => Store.ProbeAsync());
                Assert.False(await gate.ProbeOnceAsync(default));
                Assert.False((await Store.PutAsync(Key, new MemoryStream([1]), 1, "image/jpeg")).Succeeded);
            }
        }
        finally
        {
            File.SetUnixFileMode(path, writable);
        }

        Assert.True(await gate.ProbeOnceAsync(default));
        Assert.Empty(Directory.GetFiles(Root, "*", SearchOption.AllDirectories));
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    /// <summary>The way Comms opens it, settings included.</summary>
    private IJournalObjectStore OpenAt(string root)
    {
        if (!Directory.Exists(root)) Directory.CreateDirectory(root);
        return JournalObjectStoreRegistration.Open(
            new MediaOptions { Backend = "local", RootPath = root }.ToObjectStoreOptions(), _log);
    }

    private string[] PendingFiles()
    {
        var pending = Path.Combine(Root, ".tmp");
        return Directory.Exists(pending) ? Directory.GetFiles(pending) : [];
    }

    private string[] Everything() =>
        [.. Directory.GetFileSystemEntries(_scratch.FullName, "*", SearchOption.AllDirectories).Order()];

    private async Task AssertIsAsync(byte[]? expected)
    {
        Assert.Equal(expected is not null, await Store.ExistsAsync(Key));
        Assert.Equal(expected is null ? 0 : 1, (await Store.ListAsync("")).Count);

        var read = await Store.GetAsync(Key);
        if (read is null)
        {
            Assert.Null(expected);
            return;
        }

        using var copy = new MemoryStream();
        await using (read.Content) await read.Content.CopyToAsync(copy);
        Assert.Equal(expected, copy.ToArray());
    }

    /// <summary>A body that hands over its first bytes, waits to be told how it goes on, and ends.</summary>
    private sealed class PausedBody(byte[] first, Func<byte[]> rest) : MemoryStream
    {
        private readonly TaskCompletionSource _paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _continue = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reads;

        public Task Paused => _paused.Task.WaitAsync(TimeSpan.FromSeconds(10));

        public void Continue() => _continue.SetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var next = first;
            if (_reads++ > 0)
            {
                _paused.TrySetResult();
                await _continue.Task.WaitAsync(cancellationToken);
                next = _reads == 2 ? rest() : [];
            }

            next.CopyTo(buffer);
            return next.Length;
        }
    }

    private sealed class Captured : ILogger, ILoggerFactory
    {
        public List<string> Lines { get; } = [];

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception,
            Func<TState, Exception?, string> format)
        {
            lock (Lines) Lines.Add(format(state, exception) + exception);
        }

        public bool IsEnabled(LogLevel level) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public ILogger CreateLogger(string category) => this;
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
    }
}
