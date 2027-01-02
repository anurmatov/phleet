using Fleet.Memory.Configuration;
using Fleet.Memory.Data;
using Fleet.Memory.Models;
using Fleet.Memory.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Qdrant.Client;

namespace Fleet.Memory.Tests;

/// <summary>
/// For the tests that talk to a real Qdrant. Everything else in this project uses
/// <see cref="FakeVectorIndex"/>, which answers the way Qdrant is expected to; these tests are where
/// that expectation is checked: the real <see cref="VectorStore"/>, the real requests, a real server.
///
/// They run when <see cref="Variable"/> names a Qdrant's gRPC address and are skipped, with this
/// reason, when it does not. <c>bash tests/memory-qdrant/run.sh</c> starts a Qdrant of the release the
/// compose file pins (or <c>QDRANT_VERSION</c>), runs them and refuses a run that skipped any; CI
/// runs that script for the pinned release and the one before it.
/// </summary>
internal static class RealQdrant
{
    public const string Variable = "FLEET_MEMORY_TEST_QDRANT_URL";

    public const string Reason =
        "needs a real Qdrant: set " + Variable + " to its gRPC address (http://127.0.0.1:6334), "
        + "or run it with one: bash tests/memory-qdrant/run.sh";

    public static string? Url => Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } url ? url : null;
}

public sealed class QdrantFactAttribute : FactAttribute
{
    public QdrantFactAttribute() { if (RealQdrant.Url is null) Skip = RealQdrant.Reason; }
}

/// <summary>A collection of its own in the Qdrant under test, removed when the test is done.</summary>
internal sealed class QdrantCollection : IAsyncDisposable
{
    private readonly QdrantClient _client;

    public string Name { get; } = $"fleet_memtest_{Guid.NewGuid():N}";
    public VectorStore Store { get; }

    public QdrantCollection(int dimensions)
    {
        var url = new Uri(RealQdrant.Url ?? throw new InvalidOperationException(RealQdrant.Reason));
        _client = new QdrantClient(url.Host, url.Port, https: url.Scheme == "https");
        Store = new VectorStore(
            Options.Create(new QdrantOptions { Url = url.ToString(), Collection = Name }),
            Options.Create(new EmbeddingOptions { Dimensions = dimensions }),
            NullLogger<VectorStore>.Instance);
    }

    public async Task<int> CountAsync() => (int)await _client.CountAsync(Name);

    public async ValueTask DisposeAsync()
    {
        try { await _client.DeleteCollectionAsync(Name); } catch { /* best effort */ }
        _client.Dispose();
    }
}

/// <summary>
/// The contract of every index, <see cref="VectorIndexContractTests"/>, on the real
/// <see cref="VectorStore"/> and a real Qdrant. Each test is named again here because only an
/// attribute can skip it where there is no Qdrant; one that is not fails there with that reason.
/// </summary>
public sealed class QdrantVectorStoreTests : VectorIndexContractTests
{
    private readonly QdrantCollection _qdrant = new(Dimensions);

    protected override IVectorIndex Store => _qdrant.Store;
    protected override Task<int> CountAsync() => _qdrant.CountAsync();
    public override async Task DisposeAsync() => await _qdrant.DisposeAsync();

    [QdrantFact] public override Task Each_side_limits_distinct_memories_not_sections_and_keeps_the_best_section() => base.Each_side_limits_distinct_memories_not_sections_and_keeps_the_best_section();
    [QdrantFact] public override Task The_collection_is_made_once_and_kept() => base.The_collection_is_made_once_and_kept();
    [QdrantFact] public override Task An_empty_index_finds_lists_and_removes_nothing() => base.An_empty_index_finds_lists_and_removes_nothing();
    [QdrantFact] public override Task A_section_written_again_is_replaced_whole_its_vector_its_words_and_its_payload() => base.A_section_written_again_is_replaced_whole_its_vector_its_words_and_its_payload();
    [QdrantFact] public override Task A_memory_of_more_sections_than_one_batch_is_written_whole_and_read_back_as_one_current_memory() => base.A_memory_of_more_sections_than_one_batch_is_written_whole_and_read_back_as_one_current_memory();
    [QdrantFact] public override Task A_point_from_before_sections_reads_back_as_such_and_is_overwritten_by_the_first_section() => base.A_point_from_before_sections_reads_back_as_such_and_is_overwritten_by_the_first_section();
    [QdrantFact] public override Task The_meaning_side_returns_the_nearest_points_first_with_their_section_range() => base.The_meaning_side_returns_the_nearest_points_first_with_their_section_range();
    [QdrantFact] public override Task Every_dimension_of_a_vector_counts() => base.Every_dimension_of_a_vector_counts();
    [QdrantFact] public override Task The_keyword_side_returns_only_points_that_share_a_word_with_the_query_best_first() => base.The_keyword_side_returns_only_points_that_share_a_word_with_the_query_best_first();
    [QdrantFact] public override Task A_rare_word_of_the_query_outweighs_a_common_one() => base.A_rare_word_of_the_query_outweighs_a_common_one();
    [QdrantFact] public override Task A_memory_both_sides_return_ranks_above_one_that_only_one_side_returns() => base.A_memory_both_sides_return_ranks_above_one_that_only_one_side_returns();
    [QdrantFact] public override Task Each_filter_narrows_both_sides_and_a_point_without_the_updated_time_is_outside_a_since() => base.Each_filter_narrows_both_sides_and_a_point_without_the_updated_time_is_outside_a_since();
    [QdrantFact] public override Task A_listing_is_one_entry_per_memory_whatever_its_sections_and_whatever_the_filter() => base.A_listing_is_one_entry_per_memory_whatever_its_sections_and_whatever_the_filter();
    [QdrantFact] public override Task After_a_memory_shrinks_the_points_of_its_longer_version_are_removed_and_no_other_memorys() => base.After_a_memory_shrinks_the_points_of_its_longer_version_are_removed_and_no_other_memorys();
    [QdrantFact] public override Task A_point_without_a_hash_is_stale_too() => base.A_point_without_a_hash_is_stale_too();
    [QdrantFact] public override Task Removing_a_file_removes_every_one_of_its_points_and_no_other() => base.Removing_a_file_removes_every_one_of_its_points_and_no_other();
}

/// <summary>
/// The memory service over real files and a real Qdrant, with the model-free embedder: the whole
/// path a search, an update, a removal and a start take, where <see cref="MemorySearchTests"/> and
/// <see cref="MemoryStartupIndexTests"/> take it over the in-memory index. Invented memories only.
/// </summary>
public sealed class QdrantMemoryServiceTests : IAsyncLifetime
{
    private static readonly MemoryIndexSettings Small = new() { SectionChars = 200, MaxSections = 200, EmbedderId = "fake/a/512" };

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"fleet-memory-qdrant-tests-{Guid.NewGuid():N}");
    private readonly FakeEmbedder _embedder = new();
    private readonly CapturingLogger<FileWatcherService> _watcherLog = new();
    private QdrantCollection _qdrant = null!;
    private MemoryFileStore _files = null!;
    private MemoryService _service = null!;

    public async Task InitializeAsync()
    {
        if (RealQdrant.Url is null) return;
        Directory.CreateDirectory(_dir);
        _files = new MemoryFileStore(Options.Create(new StorageOptions { Path = _dir }), NullLogger<MemoryFileStore>.Instance);
        _files.EnsureDirectories();
        _qdrant = new QdrantCollection(dimensions: 512);
        await _qdrant.Store.EnsureCollectionAsync();
        Restart();
    }

    public async Task DisposeAsync()
    {
        if (_qdrant is not null) await _qdrant.DisposeAsync();
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    /// <summary>A service as after a restart: the same files and index, nothing remembered.</summary>
    private void Restart() =>
        _service = new MemoryService(_files, _qdrant.Store, _embedder,
            Options.Create(new DuplicateHintOptions { SimilarityThreshold = 0.85f }),
            new MemorySizeGuidance(0, NullLogger.Instance), NullLogger<MemoryService>.Instance, new MemoryCatalogue(), Small);

    /// <summary>The process starts: nothing remembered, then the scan of the files. Returns how many texts were embedded.</summary>
    private async Task<int> StartAsync()
    {
        Restart();
        var watcher = new FileWatcherService(_service, _files, _qdrant.Store, new MemorySizeGuidance(0, NullLogger.Instance),
            Options.Create(new StorageOptions { Path = _dir }), _watcherLog);
        var before = _embedder.Calls;
        await watcher.FullIndexAsync(CancellationToken.None);
        return _embedder.Calls - before;
    }

    private string LastSummary() => _watcherLog.Entries.Last(e => e.Message.StartsWith("Full index complete:")).Message;

    private static string Words(string word, int count) => string.Join(" ", Enumerable.Repeat(word, count));

    private static string LongContent(string word = "ledger") =>
        string.Join("\n\n", Enumerable.Range(0, 5).Select(i => $"part{i} " + Words(word, 16)));

    private Task<MemoryDocument> WriteAsync(string title, string content, string? id = null, string[]? tags = null,
        string project = "", string type = "learning", DateTimeOffset? updated = null)
    {
        var at = updated ?? new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
        return _files.SaveAsync(new MemoryDocument
        {
            Id = id ?? Guid.NewGuid().ToString(), Type = type, Title = title, Content = content,
            Tags = [.. tags ?? []], Project = project, Created = at, Updated = at,
        });
    }

    private async Task<MemoryDocument> AddAsync(string title, string content, string? id = null, string[]? tags = null,
        string project = "", string type = "learning", DateTimeOffset? updated = null)
    {
        var doc = await WriteAsync(title, content, id, tags, project, type, updated);
        await _service.IndexFileAsync(doc.FilePath);
        return doc;
    }

    private async Task<int> PointsOf(MemoryDocument doc) =>
        (await _qdrant.Store.ScrollIndexInfoAsync()).Count(r => r.FilePathKey == doc.FilePath);

    [QdrantFact]
    public async Task Every_kind_of_hit_comes_back_from_the_real_index_in_order_with_the_filters_applied()
    {
        _embedder.Same["postponement"] = "backoff";
        var day = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
        var titled = await AddAsync("Backoff rules", "Short.", id: "5e1f9a3c-0000-4000-8000-000000000001", project: "alpha", updated: day.AddDays(2));
        var tagged = await AddAsync("Timers", "Nothing about the word here.", tags: ["backoff"], project: "alpha", updated: day.AddDays(2));
        var keyword = await AddAsync("Queue notes", $"{LongContent("filler")}\n\nUse backoff between attempts. {Words("after", 20)}", project: "alpha", tags: ["keep"], updated: day.AddDays(2));
        var meaning = await AddAsync("Scheduling", "Postponement grows with every failure.", project: "alpha", updated: day.AddDays(-2));
        var cyrillic = await AddAsync("Очередь", "Очередь задач переполнена после сбоя.", project: "beta", updated: day.AddDays(2));

        var hits = await _service.SearchAsync("backoff", limit: 4);
        Assert.Equal(
            [(titled.Id, MemoryMatch.Title), (tagged.Id, MemoryMatch.Tag), (keyword.Id, MemoryMatch.Keyword), (meaning.Id, MemoryMatch.Meaning)],
            hits.Select(h => (h.Document.Id, h.Match)));
        Assert.InRange(hits[3].Score!.Value, 0.2f, 1.001f);
        // The long memory is one hit, shown from the section the word is in.
        Assert.True(await PointsOf(keyword) > 3);
        Assert.Contains("Use backoff between attempts.", hits[2].Snippet.Text);
        Assert.Equal("backoff", hits[2].Snippet.Text.Substring(hits[2].Snippet.Highlights[0].Start, hits[2].Snippet.Highlights[0].Length));

        Assert.Equal((titled.Id, MemoryMatch.Id), (await _service.SearchAsync("5e1f9a")).Select(h => (h.Document.Id, h.Match)).Single());
        var first = (await _service.SearchAsync("переполнена")).First();
        Assert.Equal((cyrillic.Id, MemoryMatch.Keyword), (first.Document.Id, first.Match));

        // tag and since reach the index as filters: the keyword hit has the tag, the meaning hit is too old.
        Assert.Equal([keyword.Id], (await _service.SearchAsync("backoff", tag: "keep")).Select(h => h.Document.Id));
        Assert.DoesNotContain(await _service.SearchAsync("backoff", since: day), h => h.Document.Id == meaning.Id);
        Assert.Contains(await _service.SearchAsync("backoff", since: day.AddDays(-5)), h => h.Document.Id == meaning.Id);
        Assert.All(await _service.SearchAsync("backoff", project: "beta"), h => Assert.Equal("beta", h.Document.Project));
    }

    [QdrantFact]
    public async Task An_update_a_delete_and_the_duplicate_hint_treat_a_memory_of_many_sections_as_one()
    {
        var doc = await AddAsync("Ledger notes", string.Join("\n\n", Enumerable.Repeat(Words("ledger", 16), 5)));
        var other = await AddAsync("Kept", LongContent("keeper"));
        Assert.Equal(5, await PointsOf(doc));

        // Five sections as near as can be to the new memory: named once.
        var (stored, similar, warning, _) = await _service.StoreAsync(new MemoryDocument
        {
            Id = Guid.NewGuid().ToString(), Type = "learning", Title = "Ledger notes", Content = Words("ledger", 16),
        });
        Assert.Null(warning);
        Assert.Equal(doc.Id, Assert.Single(similar).Id);

        await _service.UpdateAsync(doc.Id, content: $"{Words("short", 20)}\n\n{Words("second", 20)}");
        Assert.Equal(2, await PointsOf(doc));

        Assert.Equal(new[] { doc.Id, other.Id, stored.Id }.Order(), (await _service.ListAsync()).Select(e => e["memory_id"]).Order());

        await _service.DeleteAsync(doc.Id);
        Assert.Equal(0, await PointsOf(doc));
        Assert.Equal(5, await PointsOf(other));
    }

    [QdrantFact]
    public async Task A_start_replaces_old_points_removes_orphans_and_the_next_start_embeds_nothing()
    {
        var shortDoc = await WriteAsync("Retry budget", "Three attempts, then the task is parked.", tags: ["queues"]);
        var longDoc = await WriteAsync("Ledger notes", LongContent());
        var gone = await WriteAsync("Gone", LongContent("vanished"));
        // The index as an earlier version left it, and a memory of this version whose file is gone.
        await _qdrant.Store.UpsertAsync(new[] { shortDoc, longDoc }.Select(d => new IndexPoint(d.FilePath, 0, _embedder.Embed("old"), "old",
            new Dictionary<string, object>
            {
                ["file_path"] = d.FilePath, ["memory_id"] = d.Id, ["memory_type"] = d.Type, ["agent_name"] = "", ["project"] = "",
                ["title"] = d.Title, ["tags"] = d.Tags, ["created"] = d.Created.ToString("o"),
            })).ToList());
        await _service.IndexFileAsync(gone.FilePath);
        File.Delete(gone.FilePath);
        Assert.Equal(1 + 1 + 5, await _qdrant.CountAsync());

        Assert.Equal(1 + 5, await StartAsync());

        Assert.Equal("Full index complete: 2 indexed (2 embedded in 6 sections, 0 unchanged and not embedded), 1 orphans removed", LastSummary());
        var rows = await _qdrant.Store.ScrollIndexInfoAsync();
        Assert.Equal(6, rows.Count);
        Assert.All(rows, r => Assert.Equal(MemoryIndexPlan.Format, r.Format));
        Assert.DoesNotContain(rows, r => r.FilePathKey == gone.FilePath);
        Assert.Equal(new[] { shortDoc.Id, longDoc.Id }.Order(), (await _service.ListAsync()).Select(e => e["memory_id"]).Order());

        // The second start reads the payloads and embeds nothing.
        Assert.Equal(0, await StartAsync());
        Assert.Equal("Full index complete: 2 indexed (0 embedded in 0 sections, 2 unchanged and not embedded), 0 orphans removed", LastSummary());

        // One file edited while stopped: that one only.
        await _files.UpdateAsync(shortDoc.FilePath, d => d.Content = "Five attempts now.");
        Assert.Equal(1, await StartAsync());
        Assert.Equal(6, await _qdrant.CountAsync());
    }
}
