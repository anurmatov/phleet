using Fleet.Memory.Configuration;
using Fleet.Memory.Data;
using Fleet.Memory.Models;
using Fleet.Memory.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Fleet.Memory.Tests;

/// <summary>
/// The contract of every index on <see cref="SqliteVectorIndex"/>, and then what is its own: what a
/// restart finds, what a failed write leaves, and searches while it is written. The points are
/// counted in the file, by a connection of the test's own. Needs nothing, so it always runs.
/// </summary>
public sealed class SqliteVectorIndexTests : VectorIndexContractTests
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fleet-memory-sqlite-tests-").FullName;
    private readonly CapturingLogger<SqliteVectorIndex> _log = new();
    private SqliteVectorIndex _index;

    public SqliteVectorIndexTests() => _index = NewIndex();

    protected override IVectorIndex Store => _index;
    protected override Task<int> CountAsync() => Task.FromResult((int)(long)Sql("SELECT COUNT(*) FROM points")!);

    public override Task DisposeAsync()
    {
        _index.Dispose();
        Directory.Delete(_dir, recursive: true);
        return Task.CompletedTask;
    }

    private string IndexFile => Path.Combine(_dir, ".index", "memory-index.db");

    private SqliteVectorIndex NewIndex(int dimensions = Dimensions) => new(
        Options.Create(new StorageOptions { Path = _dir }), Options.Create(new EmbeddingOptions { Dimensions = dimensions }), _log);

    private object? Sql(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={IndexFile};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static IndexPoint Point(string path, int section, int count, string words, string hash = "hash-1", float[]? dense = null) =>
        new(path, section, dense ?? [1, section, 0, 0, 0, 0, 0, 0.5f], words, new Dictionary<string, object>
        {
            [IndexPayload.FilePath] = path, [IndexPayload.Title] = "Заметка «" + path + "»", [IndexPayload.Tags] = new List<string> { "keep", "ops" },
            [IndexPayload.UpdatedTs] = 1_772_323_200L, [IndexPayload.SectionIndex] = section, [IndexPayload.SectionCount] = count,
            [IndexPayload.SectionStart] = section * 100, [IndexPayload.SectionLength] = 100,
            [IndexPayload.IndexHash] = hash, [IndexPayload.IndexFormat] = MemoryIndexPlan.Format,
        });

    /// <summary>Everything the index can be asked, as text.</summary>
    private static async Task<string> AnswersAsync(IVectorIndex index)
    {
        var filter = new IndexFilter(new Dictionary<string, string> { [IndexPayload.Tags] = "keep" }, 1_772_323_200L);
        return string.Join("\n",
            (await index.ScrollIndexInfoAsync()).Select(p => p.ToString()).Order()
            .Concat((await index.SearchDenseAsync([1, 0.2f, 0, 0, 0, 0, 0, 0.1f], 10, filter)).Select(m => m.ToString()))
            .Concat((await index.SearchSparseAsync("ledger harbour", 10, filter)).Select(m => m.ToString()))
            .Concat((await index.ScrollFilteredAsync()).SelectMany(e => e.Select(f => $"{f.Key}={f.Value}"))));
    }

    // ── A restart ───────────────────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]   // the process was killed: nothing was closed
    public async Task A_restart_answers_everything_as_before(bool closed)
    {
        await _index.UpsertAsync([Point("/m/a.md", 0, 3, "ledger ledger"), Point("/m/a.md", 1, 3, "ledger"), Point("/m/a.md", 2, 3, "the of")]);
        await _index.UpsertAsync([Point("/m/b.md", 0, 1, "harbour", hash: "hash-old")]);
        await _index.UpsertAsync([Point("/m/b.md", 0, 1, "harbour ledger", hash: "hash-new")]);
        await _index.UpsertAsync([Point("/m/gone.md", 0, 1, "ledger")]);
        await _index.DeleteAsync("/m/gone.md");
        var before = await AnswersAsync(_index);
        if (closed) _index.Dispose();

        using var restarted = NewIndex();
        await restarted.EnsureCollectionAsync();

        Assert.Equal(before, await AnswersAsync(restarted));
        Assert.Equal(4, (await restarted.ScrollIndexInfoAsync()).Count);
        Assert.Equal("wal", Sql("PRAGMA journal_mode"));
        Assert.EndsWith("memory-index.db: 4 point(s)", _log.Entries.Last().Message);
    }

    [Fact]
    public async Task A_search_that_comes_before_the_start_has_opened_the_index_is_answered()
    {
        await _index.UpsertAsync([Point("/m/a.md", 0, 1, "ledger")]);

        using var restarted = NewIndex();

        Assert.Single(await restarted.SearchSparseAsync("ledger", 10));
    }

    [Fact]
    public async Task Points_of_other_dimensions_are_dropped_at_the_start_and_refused_afterwards()
    {
        await _index.UpsertAsync([Point("/m/a.md", 0, 1, "ledger")]);
        _index.Dispose();

        using var restarted = NewIndex(dimensions: 4);
        await restarted.EnsureCollectionAsync();

        Assert.Empty(await restarted.ScrollIndexInfoAsync());   // so the scan embeds them again
        Assert.Equal(0, await CountAsync());
        await Assert.ThrowsAsync<ArgumentException>(() => restarted.UpsertAsync([Point("/m/a.md", 0, 1, "ledger")]));
        await restarted.UpsertAsync([Point("/m/a.md", 0, 1, "ledger", dense: [1, 0, 0, 0])]);
        Assert.Single(await restarted.SearchDenseAsync([1, 0, 0, 0], 10));
    }

    [Theory]
    [InlineData(0)]      // not a database any more
    [InlineData(4096)]   // a database whose pages are damaged
    public async Task A_damaged_index_is_made_anew_instead_of_keeping_the_service_from_starting(int from)
    {
        await _index.UpsertAsync(Enumerable.Range(0, 200).Select(i => Point("/m/a.md", i, 200, "ledger")).ToList());
        _index.Dispose();
        var bytes = await File.ReadAllBytesAsync(IndexFile);
        Array.Fill(bytes, (byte)0xA5, from, bytes.Length - from);
        await File.WriteAllBytesAsync(IndexFile, bytes);

        using var restarted = NewIndex();
        await restarted.EnsureCollectionAsync();

        Assert.Empty(await restarted.ScrollIndexInfoAsync());
        Assert.Single(_log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("is damaged"));
        await restarted.UpsertAsync([Point("/m/a.md", 0, 1, "ledger")]);
        Assert.Equal(1, await CountAsync());
    }

    // ── A write ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_write_that_fails_half_way_changes_neither_the_file_nor_what_is_found()
    {
        await _index.UpsertAsync([Point("/m/a.md", 0, 2, "ledger"), Point("/m/a.md", 1, 2, "ledger")]);
        var before = await AnswersAsync(_index);
        Sql("CREATE TRIGGER full_insert BEFORE INSERT ON points WHEN NEW.section_index = 1 BEGIN SELECT RAISE(ABORT, 'synthetic: disk full'); END");
        Sql("CREATE TRIGGER full_delete BEFORE DELETE ON points WHEN OLD.section_index = 1 BEGIN SELECT RAISE(ABORT, 'synthetic: disk full'); END");

        await Assert.ThrowsAsync<SqliteException>(() => _index.UpsertAsync([Point("/m/a.md", 0, 2, "harbour", "hash-2"), Point("/m/a.md", 1, 2, "harbour", "hash-2")]));
        await Assert.ThrowsAsync<SqliteException>(() => _index.DeleteAsync("/m/a.md"));

        Assert.Equal(before, await AnswersAsync(_index));
        using var restarted = NewIndex();
        Assert.Equal(before, await AnswersAsync(restarted));
    }

    [Fact]
    public async Task A_vector_of_zeros_is_found_last_with_a_score_that_is_a_number()
    {
        await _index.UpsertAsync([Point("/m/zeros.md", 0, 1, "x", dense: new float[Dimensions]), Point("/m/a.md", 0, 1, "x")]);

        var matches = await _index.SearchDenseAsync([1, 0, 0, 0, 0, 0, 0, 0], 10);

        Assert.Equal(["/m/a.md", "/m/zeros.md"], matches.Select(m => m.FilePathKey));
        Assert.Equal(0f, matches[1].Score);
    }

    /// <summary>
    /// Four writers, each replacing its memory with a longer or a shorter version again and again,
    /// while readers search: a reader never sees a memory of two versions or with a section missing.
    /// </summary>
    [Fact]
    public async Task Searches_during_writes_see_every_memory_whole()
    {
        const int Writers = 4, Versions = 60;
        string Path(int writer) => $"/m/{writer}.md";
        for (var w = 0; w < Writers; w++) await WriteVersionAsync(w, 0);
        async Task WriteVersionAsync(int writer, int version)
        {
            await _index.DeleteAsync(Path(writer) + ".other");
            await _index.UpsertAsync(Enumerable.Range(0, 5).Select(i => Point(Path(writer), i, 5, $"ledger v{version}", $"hash-{version}")).ToList());
            await _index.UpsertAsync([Point(Path(writer) + ".other", 0, 1, "harbour")]);
        }

        using var done = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            await writing.Task.WaitAsync(done.Token);
            while (!done.IsCancellationRequested)
            {
                var hashes = MemoryIndexPlan.IndexedHashes(await _index.ScrollIndexInfoAsync());
                for (var w = 0; w < Writers; w++) Assert.NotNull(hashes[Path(w)]);
                Assert.Equal(Writers, (await _index.SearchSparseAsync("ledger", 10)).Count);
                Assert.InRange((await _index.SearchDenseAsync([1, 0, 0, 0, 0, 0, 0, 0], 20)).Count, Writers, 2 * Writers);
                Interlocked.Increment(ref reads);
                await Task.Yield();
            }
        })).ToList();
        try
        {
            await Task.WhenAll(Enumerable.Range(0, Writers).Select(w => Task.Run(async () =>
            {
                // Keep replacing versions until a reader finishes, then leave the expected final hash.
                for (var v = 1; v < Versions || Volatile.Read(ref reads) == 0; v++)
                {
                    done.Token.ThrowIfCancellationRequested();
                    await WriteVersionAsync(w, v);
                    writing.TrySetResult();
                    await Task.Yield();
                }
                await WriteVersionAsync(w, Versions);
            })));
        }
        finally
        {
            done.Cancel();
            await Task.WhenAll(readers);
        }

        Assert.True(reads > 0);
        var after = await _index.ScrollIndexInfoAsync();
        Assert.Equal(Writers * 6, after.Count);
        Assert.All(after.Where(p => p.SectionCount == 5), p => Assert.Equal($"hash-{Versions}", p.Hash));
        using var restarted = NewIndex();
        Assert.Equal(await AnswersAsync(_index), await AnswersAsync(restarted));
    }
}

/// <summary>
/// The memory service and its file watcher over real files and a <see cref="SqliteVectorIndex"/> in
/// the same directory, as they run with <c>Index:Backend=sqlite</c>. Invented memories only.
/// </summary>
public sealed class SqliteMemoryServiceTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fleet-memory-sqlite-tests-").FullName;
    private readonly FakeEmbedder _embedder = new();
    private readonly CapturingLogger<FileWatcherService> _log = new();
    private readonly IOptions<StorageOptions> _storage;
    private readonly MemoryFileStore _files;
    private SqliteVectorIndex _index = null!;
    private MemoryService _service = null!;
    private FileWatcherService _watcher = null!;

    public SqliteMemoryServiceTests()
    {
        _storage = Options.Create(new StorageOptions { Path = _dir, PollingIntervalSeconds = 1 });
        _files = new MemoryFileStore(_storage, NullLogger<MemoryFileStore>.Instance);
        _files.EnsureDirectories();
        Restart();
    }

    public void Dispose()
    {
        _index.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    /// <summary>A new process: the same directory, nothing remembered.</summary>
    private void Restart()
    {
        _index?.Dispose();
        _index = new SqliteVectorIndex(_storage, Options.Create(new EmbeddingOptions { Dimensions = 512 }), NullLogger<SqliteVectorIndex>.Instance);
        _service = new MemoryService(_files, _index, _embedder, Options.Create(new DuplicateHintOptions { SimilarityThreshold = 0.85f }),
            new MemorySizeGuidance(0, NullLogger.Instance), NullLogger<MemoryService>.Instance, new MemoryCatalogue(), new MemoryIndexSettings());
        _watcher = new FileWatcherService(_service, _files, _index, new MemorySizeGuidance(0, NullLogger.Instance), _storage, _log);
    }

    private static MemoryDocument Memory(string title, string content) => new()
    {
        Id = Guid.NewGuid().ToString(), Type = "learning", Title = title, Content = content, Tags = ["queues"], Project = "alpha",
    };

    [Fact]
    public async Task A_first_start_fills_the_index_from_the_files_and_the_next_embeds_nothing()
    {
        var kept = await _files.SaveAsync(Memory("Retry budget", "Three attempts, then the task is parked."));
        var removed = await _files.SaveAsync(Memory("Ledger", "Reconciled nightly."));
        await _watcher.FullIndexAsync(CancellationToken.None);
        Assert.Equal(2, _embedder.Calls);

        File.Delete(removed.FilePath);
        Restart();
        await _watcher.FullIndexAsync(CancellationToken.None);

        Assert.Equal(2, _embedder.Calls);
        Assert.Equal("Full index complete: 1 indexed (0 embedded in 0 sections, 1 unchanged and not embedded), 1 orphans removed",
            _log.Entries.Last(e => e.Message.StartsWith("Full index complete:")).Message);
        var hit = Assert.Single(await _service.SearchAsync("parked", project: "alpha", tag: "queues"));
        Assert.Equal((kept.Id, MemoryMatch.Keyword), (hit.Document.Id, hit.Match));
        Assert.Equal("queues", Assert.Single(await _service.ListAsync())["tags"]);
    }

    [Fact]
    public async Task What_is_in_the_index_directory_is_no_memory_and_no_change()
    {
        // A memory in every way but where it is.
        var stray = Path.Combine(_dir, SqliteVectorIndex.DirectoryName, "stray.md");
        var saved = await _files.SaveAsync(Memory("Stray", "Nobody is to find this."));
        Directory.CreateDirectory(Path.GetDirectoryName(stray)!);
        File.Move(saved.FilePath, stray);

        await _watcher.StartAsync(CancellationToken.None);
        try
        {
            await WaitForAsync("Polling loop started");
            File.SetLastWriteTimeUtc(stray, DateTime.UtcNow.AddMinutes(1));   // an event for the watcher, and a change for the poll
            // Written after it, and noticed only by the same watcher and poll.
            var memory = await _files.SaveAsync(Memory("Parked tasks", "Written by hand."));
            for (var i = 0; i < 100 && (await _index.ScrollIndexInfoAsync()).Count == 0; i++) await Task.Delay(100);
            await Task.Delay(2500);   // two more polls

            Assert.Equal(memory.FilePath, Assert.Single(await _index.ScrollIndexInfoAsync()).FilePathKey);
            Assert.DoesNotContain(_log.Entries, e => e.Message.Contains(SqliteVectorIndex.DirectoryName));
            Assert.Equal(1, _service.Catalogue.Count);
        }
        finally
        {
            await _watcher.StopAsync(CancellationToken.None);
        }

        Assert.Equal(1, (await _files.ListAllAsync()).Documents.Count);
        Assert.Equal(1, _files.GetStats().Values.Sum());
        _files.CleanStaleTempFiles();
        Assert.Contains(Path.Combine(_dir, ".index", "memory-index.db"), Directory.GetFiles(Path.GetDirectoryName(stray)!));
    }

    private async Task WaitForAsync(string message)
    {
        for (var i = 0; i < 100 && !_log.Entries.Any(e => e.Message.StartsWith(message)); i++) await Task.Delay(100);
        Assert.Contains(_log.Entries, e => e.Message.StartsWith(message));
    }
}
