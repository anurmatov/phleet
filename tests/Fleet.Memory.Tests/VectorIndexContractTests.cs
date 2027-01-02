using Fleet.Memory.Data;
using Fleet.Memory.Models;
using Fleet.Memory.Services;

namespace Fleet.Memory.Tests;

/// <summary>
/// What every <see cref="IVectorIndex"/> has to do, with vectors made by hand: what is written, what
/// each side of a search returns under each filter, what a listing shows, and what is removed. An
/// implementation is held to it by a class that derives from this one and gives it an empty index:
/// <see cref="InMemoryVectorIndexTests"/>, <see cref="SqliteVectorIndexTests"/> and
/// <see cref="QdrantVectorStoreTests"/>. Invented memories only.
/// </summary>
public abstract class VectorIndexContractTests : IAsyncLifetime
{
    protected const int Dimensions = 8;
    private static readonly long March1 = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();

    /// <summary>The index under test, empty, for vectors of <see cref="Dimensions"/>.</summary>
    protected abstract IVectorIndex Store { get; }

    /// <summary>How many points the index holds, not asked through <see cref="IVectorIndex"/>.</summary>
    protected abstract Task<int> CountAsync();

    public Task InitializeAsync() => Store.EnsureCollectionAsync();
    public virtual Task DisposeAsync() => Task.CompletedTask;

    /// <summary>A unit vector along one axis, leaning a little towards the next: axis 0 and 0.5 are near, 0 and 1 are not.</summary>
    private static float[] Axis(double axis)
    {
        var vector = new float[Dimensions];
        var whole = (int)Math.Floor(axis);
        var part = (float)(axis - whole);
        vector[whole % Dimensions] = 1 - part;
        vector[(whole + 1) % Dimensions] += part;
        return vector;
    }

    private static IndexPoint Section(
        string path, int index, int count, float[] dense, string sparse, string hash = "hash-1",
        string project = "alpha", string type = "learning", string agent = "dev", string[]? tags = null, long? updatedTs = null) =>
        new(path, index, dense, sparse, new Dictionary<string, object>
        {
            [IndexPayload.FilePath] = path,
            [IndexPayload.MemoryId] = "id-of-" + path,
            [IndexPayload.MemoryType] = type,
            [IndexPayload.AgentName] = agent,
            [IndexPayload.Project] = project,
            [IndexPayload.Title] = "Title of " + path,
            [IndexPayload.Tags] = new List<string>(tags ?? []),
            [IndexPayload.Created] = "2026-03-01T00:00:00.0000000+00:00",
            [IndexPayload.Updated] = "2026-03-01T00:00:00.0000000+00:00",
            [IndexPayload.UpdatedTs] = updatedTs ?? March1,
            [IndexPayload.SectionIndex] = index,
            [IndexPayload.SectionCount] = count,
            [IndexPayload.SectionStart] = index * 100,
            [IndexPayload.SectionLength] = 100,
            [IndexPayload.IndexHash] = hash,
            [IndexPayload.IndexFormat] = MemoryIndexPlan.Format,
        });

    /// <summary>A point as the service wrote it before memories were indexed in sections.</summary>
    private static IndexPoint Legacy(string path, float[] dense, string sparse, string project = "alpha", string[]? tags = null) =>
        new(path, 0, dense, sparse, new Dictionary<string, object>
        {
            ["file_path"] = path,
            ["memory_id"] = "id-of-" + path,
            ["memory_type"] = "learning",
            ["agent_name"] = "dev",
            ["project"] = project,
            ["title"] = "Title of " + path,
            ["tags"] = new List<string>(tags ?? []),
            ["created"] = "2026-01-01T00:00:00.0000000+00:00",
        });

    private static List<IndexPoint> Sections(string path, int count, string sparse = "ledger", string hash = "hash-1", double axis = 0) =>
        Enumerable.Range(0, count).Select(i => Section(path, i, count, Axis(axis), $"{sparse} part{i}", hash)).ToList();

    [Fact]
    public virtual async Task Each_side_limits_distinct_memories_not_sections_and_keeps_the_best_section()
    {
        await Store.UpsertAsync(Sections("/m/many.md", 150, "needle", axis: 0));
        await Store.UpsertAsync([Section("/m/other.md", 0, 1, Axis(0.5), "needle other")]);
        foreach (var hits in new[]
        {
            await Store.SearchDenseAsync(Axis(0), 2),
            await Store.SearchSparseAsync("needle", 2),
        })
        {
            Assert.Equal(2, hits.Count);
            Assert.Equal(2, hits.Select(h => h.FilePathKey).Distinct().Count());
            Assert.Contains(hits, h => h.FilePathKey == "/m/other.md");
        }
    }

    // ── Writing, and reading back at start ──────────────────────────────────

    [Fact]
    public virtual async Task The_collection_is_made_once_and_kept()
    {
        await Store.UpsertAsync([Section("/m/a.md", 0, 1, Axis(0), "kept")]);

        await Store.EnsureCollectionAsync();   // every start

        Assert.Equal(1, await CountAsync());
    }

    [Fact]
    public virtual async Task An_empty_index_finds_lists_and_removes_nothing()
    {
        Assert.Empty(await Store.SearchDenseAsync(Axis(0), limit: 10));
        Assert.Empty(await Store.SearchSparseAsync("ledger", limit: 10));
        Assert.Empty(await Store.ScrollFilteredAsync());
        Assert.Empty(await Store.ScrollFilteredAsync(new Dictionary<string, string> { [IndexPayload.Project] = "alpha" }));
        Assert.Empty(await Store.ScrollIndexInfoAsync());

        await Store.DeleteAsync("/m/never-there.md");
        await Store.DeleteStaleAsync("/m/never-there.md", "hash-1");

        Assert.Equal(0, await CountAsync());
    }

    [Fact]
    public virtual async Task A_section_written_again_is_replaced_whole_its_vector_its_words_and_its_payload()
    {
        await Store.UpsertAsync([Section("/m/a.md", 0, 1, Axis(0), "harbour", hash: "hash-old", project: "alpha", tags: ["old"])]);

        await Store.UpsertAsync([Section("/m/a.md", 0, 1, Axis(4), "ledger", hash: "hash-new", project: "beta", type: "decision", agent: "ops", tags: ["new"])]);

        Assert.Equal(1, await CountAsync());
        Assert.Equal(0f, Assert.Single(await Store.SearchDenseAsync(Axis(0), limit: 10)).Score, 3);
        Assert.Equal(1f, Assert.Single(await Store.SearchDenseAsync(Axis(4), limit: 10)).Score, 3);
        Assert.Empty(await Store.SearchSparseAsync("harbour", limit: 10));
        Assert.Single(await Store.SearchSparseAsync("ledger", limit: 10));
        var entry = Assert.Single(await Store.ScrollFilteredAsync());
        Assert.Equal(("beta", "decision", "ops", "new"), (entry["project"], entry["memory_type"], entry["agent_name"], entry["tags"]));
        Assert.Empty(await Store.ScrollFilteredAsync(new Dictionary<string, string> { [IndexPayload.Project] = "alpha" }));
        Assert.Equal("hash-new", Assert.Single(await Store.ScrollIndexInfoAsync()).Hash);
    }

    [Fact]
    public virtual async Task A_memory_of_more_sections_than_one_batch_is_written_whole_and_read_back_as_one_current_memory()
    {
        // The real plan of a real long memory: 130 paragraphs, 130 sections, three upsert batches.
        var doc = new MemoryDocument
        {
            Id = Guid.NewGuid().ToString(), Type = "learning", Title = "Ledger notes", Tags = ["finance"], Project = "alpha",
            Content = string.Join("\n\n", Enumerable.Range(0, 130).Select(i => $"part{i} " + string.Join(" ", Enumerable.Repeat("ledger", 20)))),
        };
        var plan = MemoryIndexPlan.Build(doc, "/m/long.md", new MemoryIndexSettings { SectionChars = 200 });
        Assert.Equal(130, plan.Sections.Count);

        await Store.UpsertAsync(plan.Sections.Select(s => new IndexPoint("/m/long.md", s.Index, Axis(s.Index), plan.SparseText(s), plan.Payload(s))).ToList());

        Assert.Equal(130, await CountAsync());
        var rows = await Store.ScrollIndexInfoAsync();
        Assert.Equal(130, rows.Count);
        Assert.Equal(Enumerable.Range(0, 130), rows.Select(r => r.SectionIndex).Order());
        Assert.All(rows, r => Assert.Equal(("/m/long.md", plan.Hash, MemoryIndexPlan.Format, 130), (r.FilePathKey, r.Hash, r.Format, r.SectionCount)));
        // What the start makes of it: one memory, whole, with a hash to trust.
        Assert.Equal(plan.Hash, Assert.Single(MemoryIndexPlan.IndexedHashes(rows)).Value);

        // Written again, it is the same 130 points: the ids are the same every time.
        await Store.UpsertAsync(plan.Sections.Select(s => new IndexPoint("/m/long.md", s.Index, Axis(s.Index), plan.SparseText(s), plan.Payload(s))).ToList());
        Assert.Equal(130, await CountAsync());
    }

    [Fact]
    public virtual async Task A_point_from_before_sections_reads_back_as_such_and_is_overwritten_by_the_first_section()
    {
        await Store.UpsertAsync([Legacy("/m/old.md", Axis(0), "old words")]);

        var row = Assert.Single(await Store.ScrollIndexInfoAsync());
        Assert.Equal(("/m/old.md", "", 0, 0, 1), (row.FilePathKey, row.Hash, row.Format, row.SectionIndex, row.SectionCount));
        Assert.Null(MemoryIndexPlan.IndexedHashes([row])["/m/old.md"]);

        await Store.UpsertAsync(Sections("/m/old.md", 3));

        Assert.Equal(3, await CountAsync());   // not four: section 0 took the old point's place
        Assert.All(await Store.ScrollIndexInfoAsync(), r => Assert.Equal("hash-1", r.Hash));
    }

    // ── The meaning side ────────────────────────────────────────────────────

    [Fact]
    public virtual async Task The_meaning_side_returns_the_nearest_points_first_with_their_section_range()
    {
        await Store.UpsertAsync(
        [
            Section("/m/far.md", 0, 1, Axis(4), "x"),
            Section("/m/long.md", 0, 2, Axis(2), "x"),
            Section("/m/long.md", 1, 2, Axis(0.2), "x"),
            Section("/m/near.md", 0, 1, Axis(0), "x"),
            Legacy("/m/old.md", Axis(0.5), "x"),
        ]);

        var matches = await Store.SearchDenseAsync(Axis(0), limit: 3);

        Assert.Equal(["/m/near.md", "/m/long.md", "/m/old.md"], matches.Select(m => m.FilePathKey));
        Assert.Equal(1f, matches[0].Score, 3);
        Assert.True(matches[0].Score > matches[1].Score && matches[1].Score > matches[2].Score);
        // The second section of the long memory, and its range; the old point has none.
        Assert.Equal((100, 100), (matches[1].SectionStart, matches[1].SectionLength));
        Assert.Equal((0, -1), (matches[2].SectionStart, matches[2].SectionLength));
    }

    [Fact]
    public virtual async Task Every_dimension_of_a_vector_counts()
    {
        await Store.UpsertAsync(Enumerable.Range(0, Dimensions).Select(i => Section($"/m/{i}.md", 0, 1, Axis(i), "x")).ToList());

        for (var i = 0; i < Dimensions; i++)
        {
            var nearest = Assert.Single(await Store.SearchDenseAsync(Axis(i), limit: 1));
            Assert.Equal($"/m/{i}.md", nearest.FilePathKey);
            Assert.Equal(1f, nearest.Score, 3);
        }
    }

    // ── The keyword side ────────────────────────────────────────────────────

    [Fact]
    public virtual async Task The_keyword_side_returns_only_points_that_share_a_word_with_the_query_best_first()
    {
        await Store.UpsertAsync(
        [
            Section("/m/once.md", 0, 1, Axis(0), "The ledger is reconciled nightly."),
            Section("/m/thrice.md", 0, 1, Axis(1), "Ledger, ledger, ledger: reconciled."),
            Section("/m/cyrillic.md", 0, 1, Axis(2), "Очередь задач переполнена после сбоя."),
            Section("/m/greek.md", 0, 1, Axis(3), "Η ουρά εργασιών γέμισε."),
            Section("/m/cjk.md", 0, 1, Axis(4), "再試行のキューが満杯になった。"),
            Section("/m/other.md", 0, 1, Axis(5), "Nothing to do with any of it."),
        ]);

        async Task<List<string>> Found(string query) => (await Store.SearchSparseAsync(query, limit: 10)).Select(m => m.FilePathKey).ToList();

        Assert.Equal(["/m/thrice.md", "/m/once.md"], await Found("ledger"));
        Assert.Equal(["/m/cyrillic.md"], await Found("ОЧЕРЕДЬ"));
        Assert.Equal(["/m/greek.md"], await Found("ουρά"));
        Assert.Equal(["/m/cjk.md"], await Found("満杯"));
        Assert.Empty(await Found("harbour"));
        // No keyword in the query at all: nothing is asked and nothing is found.
        Assert.Empty(await Found("the of and"));

        Assert.All(await Store.SearchSparseAsync("ledger reconciled", limit: 10), m => Assert.True(m.Score > 0));
        Assert.Single(await Store.SearchSparseAsync("ledger", limit: 1));
    }

    [Fact]
    public virtual async Task A_rare_word_of_the_query_outweighs_a_common_one()
    {
        await Store.UpsertAsync(Enumerable.Range(0, 5).Select(i => Section($"/m/common-{i}.md", 0, 1, Axis(i), "ledger ledger")).ToList());
        await Store.UpsertAsync([Section("/m/rare.md", 0, 1, Axis(5), "harbour")]);

        var matches = await Store.SearchSparseAsync("ledger harbour", limit: 10);

        Assert.Equal(6, matches.Count);
        Assert.Equal("/m/rare.md", matches[0].FilePathKey);
    }

    // ── Both sides, as a search brings them together ────────────────────────

    [Fact]
    public virtual async Task A_memory_both_sides_return_ranks_above_one_that_only_one_side_returns()
    {
        await Store.UpsertAsync(
        [
            Section("/m/meaning.md", 0, 1, Axis(0.1), "other"),
            Section("/m/both.md", 0, 1, Axis(0), "needle"),
            Section("/m/word.md", 0, 1, Axis(4), "needle needle"),
        ]);

        var hits = SearchFusion.Fuse(await Store.SearchDenseAsync(Axis(0), limit: 2), await Store.SearchSparseAsync("needle", limit: 2));

        Assert.Equal([("/m/both.md", true), ("/m/word.md", true), ("/m/meaning.md", false)], hits.Select(h => (h.FilePathKey, h.Keyword)));
    }

    // ── Filters, on both sides ──────────────────────────────────────────────

    [Fact]
    public virtual async Task Each_filter_narrows_both_sides_and_a_point_without_the_updated_time_is_outside_a_since()
    {
        await Store.UpsertAsync(
        [
            Section("/m/base.md", 0, 1, Axis(0), "backoff", project: "alpha", type: "decision", agent: "dev", tags: ["keep", "queues"], updatedTs: March1 + 10),
            Section("/m/project.md", 0, 1, Axis(0.1), "backoff", project: "beta", type: "decision", agent: "dev", tags: ["keep"], updatedTs: March1 + 10),
            Section("/m/type.md", 0, 1, Axis(0.2), "backoff", project: "alpha", type: "learning", agent: "dev", tags: ["keep"], updatedTs: March1 + 10),
            Section("/m/agent.md", 0, 1, Axis(0.3), "backoff", project: "alpha", type: "decision", agent: "ops", tags: ["keep"], updatedTs: March1 + 10),
            Section("/m/tag.md", 0, 1, Axis(0.4), "backoff", project: "alpha", type: "decision", agent: "dev", tags: ["keeper", "other"], updatedTs: March1 + 10),
            Section("/m/date.md", 0, 1, Axis(0.5), "backoff", project: "alpha", type: "decision", agent: "dev", tags: ["keep"], updatedTs: March1 - 1),
            Section("/m/on-the-day.md", 0, 1, Axis(0.6), "backoff", project: "alpha", type: "decision", agent: "dev", tags: ["keep"], updatedTs: March1),
            Legacy("/m/old.md", Axis(0.7), "backoff", project: "alpha", tags: ["keep"]),
        ]);

        async Task Check(IndexFilter? filter, params string[] expected)
        {
            var dense = await Store.SearchDenseAsync(Axis(0), limit: 20, filter);
            var sparse = await Store.SearchSparseAsync("backoff", limit: 20, filter);
            Assert.Equal(expected.Order(), dense.Select(m => m.FilePathKey).Order());
            Assert.Equal(expected.Order(), sparse.Select(m => m.FilePathKey).Order());
        }

        static IndexFilter Keywords(params (string Key, string Value)[] pairs) => new(pairs.ToDictionary(p => p.Key, p => p.Value));
        string[] all = ["/m/base.md", "/m/project.md", "/m/type.md", "/m/agent.md", "/m/tag.md", "/m/date.md", "/m/on-the-day.md", "/m/old.md"];

        await Check(null, all);
        await Check(new IndexFilter(new Dictionary<string, string>()), all);
        await Check(Keywords((IndexPayload.Project, "beta")), "/m/project.md");
        await Check(Keywords((IndexPayload.MemoryType, "learning")), "/m/type.md", "/m/old.md");
        await Check(Keywords((IndexPayload.AgentName, "ops")), "/m/agent.md");
        // A tag is one of the memory's tags, exactly: "keep" is not "keeper".
        await Check(Keywords((IndexPayload.Tags, "keep")), all.Except(["/m/tag.md"]).ToArray());
        await Check(Keywords((IndexPayload.Tags, "queues")), "/m/base.md");
        // On or after the day; the old point has no updated time and is outside until it is indexed again.
        await Check(new IndexFilter(new Dictionary<string, string>(), March1), all.Except(["/m/date.md", "/m/old.md"]).ToArray());
        await Check(new IndexFilter(new Dictionary<string, string>(), March1 + 1), all.Except(["/m/date.md", "/m/on-the-day.md", "/m/old.md"]).ToArray());
        // All of them together.
        await Check(
            new IndexFilter(new Dictionary<string, string>
            {
                [IndexPayload.Project] = "alpha", [IndexPayload.MemoryType] = "decision", [IndexPayload.AgentName] = "dev", [IndexPayload.Tags] = "keep",
            }, March1),
            "/m/base.md", "/m/on-the-day.md");
        await Check(Keywords((IndexPayload.Project, "nowhere")));
    }

    // ── Listing ─────────────────────────────────────────────────────────────

    [Fact]
    public virtual async Task A_listing_is_one_entry_per_memory_whatever_its_sections_and_whatever_the_filter()
    {
        // More points than one scroll page (500), so the pages are joined too.
        var longPoints = Enumerable.Range(0, 520)
            .Select(i => Section("/m/long.md", i, 520, Axis(i), "ledger", project: "alpha", type: "decision", tags: ["finance", "ops"]))
            .ToList();
        await Store.UpsertAsync(longPoints);
        await Store.UpsertAsync(Sections("/m/medium.md", 5));
        await Store.UpsertAsync([Section("/m/short.md", 0, 1, Axis(1), "short", project: "beta", tags: ["finance"])]);
        await Store.UpsertAsync([Legacy("/m/old.md", Axis(2), "old", project: "alpha", tags: ["finance"])]);
        Assert.Equal(520 + 5 + 1 + 1, await CountAsync());

        var listed = await Store.ScrollFilteredAsync();

        Assert.Equal(["/m/long.md", "/m/medium.md", "/m/old.md", "/m/short.md"], listed.Select(e => e["file_path"]).Order());
        var entry = listed.Single(e => e["file_path"] == "/m/long.md");
        Assert.Equal(("id-of-/m/long.md", "Title of /m/long.md", "alpha", "decision", "finance, ops"),
            (entry["memory_id"], entry["title"], entry["project"], entry["memory_type"], entry["tags"]));
        Assert.Equal("2026-03-01T00:00:00.0000000+00:00", entry["updated"]);

        async Task<IEnumerable<string>> Listed(string key, string value) =>
            (await Store.ScrollFilteredAsync(new Dictionary<string, string> { [key] = value })).Select(e => e["file_path"]).Order();

        Assert.Equal(["/m/long.md", "/m/old.md", "/m/short.md"], await Listed("tags", "finance"));
        Assert.Equal(["/m/long.md"], await Listed("tags", "ops"));
        Assert.Equal(["/m/short.md"], await Listed("project", "beta"));
        Assert.Equal(["/m/long.md"], await Listed("memory_type", "decision"));
        Assert.Empty(await Listed("project", "nowhere"));
    }

    // ── Removing ────────────────────────────────────────────────────────────

    [Fact]
    public virtual async Task After_a_memory_shrinks_the_points_of_its_longer_version_are_removed_and_no_other_memorys()
    {
        await Store.UpsertAsync(Sections("/m/shrinks.md", 7, hash: "hash-old"));
        await Store.UpsertAsync(Sections("/m/other.md", 4, hash: "hash-old"));
        await Store.UpsertAsync([Legacy("/m/older.md", Axis(3), "old")]);

        // The new version: two sections. They overwrite the first two points; five are left over.
        await Store.UpsertAsync(Sections("/m/shrinks.md", 2, hash: "hash-new"));
        Assert.Equal(7 + 4 + 1, await CountAsync());

        await Store.DeleteStaleAsync("/m/shrinks.md", "hash-new");

        var rows = await Store.ScrollIndexInfoAsync();
        Assert.Equal([0, 1], rows.Where(r => r.FilePathKey == "/m/shrinks.md").Select(r => r.SectionIndex).Order());
        Assert.All(rows.Where(r => r.FilePathKey == "/m/shrinks.md"), r => Assert.Equal(("hash-new", 2), (r.Hash, r.SectionCount)));
        Assert.Equal(4, rows.Count(r => r.FilePathKey == "/m/other.md"));
        Assert.Single(rows, r => r.FilePathKey == "/m/older.md");
        Assert.Equal("hash-new", MemoryIndexPlan.IndexedHashes(rows)["/m/shrinks.md"]);

        // Nothing is stale now: asking again removes nothing.
        await Store.DeleteStaleAsync("/m/shrinks.md", "hash-new");
        Assert.Equal(2 + 4 + 1, await CountAsync());
    }

    [Fact]
    public virtual async Task A_point_without_a_hash_is_stale_too()
    {
        // A file whose old point was not overwritten, were that ever to happen: it has no hash to keep.
        await Store.UpsertAsync([Legacy("/m/a.md", Axis(0), "old")]);
        await Store.UpsertAsync(Sections("/m/a.md", 3).Skip(1).ToList());
        Assert.Equal(3, await CountAsync());

        await Store.DeleteStaleAsync("/m/a.md", "hash-1");

        Assert.Equal([1, 2], (await Store.ScrollIndexInfoAsync()).Select(r => r.SectionIndex).Order());
    }

    [Fact]
    public virtual async Task Removing_a_file_removes_every_one_of_its_points_and_no_other()
    {
        await Store.UpsertAsync(Sections("/m/gone.md", 60));
        await Store.UpsertAsync(Sections("/m/gone.md.bak", 3));   // a path that begins the same
        await Store.UpsertAsync([Legacy("/m/old-gone.md", Axis(1), "old")]);
        await Store.UpsertAsync(Sections("/m/kept.md", 2));

        await Store.DeleteAsync("/m/gone.md");
        await Store.DeleteAsync("/m/old-gone.md");
        await Store.DeleteAsync("/m/never-there.md");

        var rows = await Store.ScrollIndexInfoAsync();
        Assert.Equal(["/m/gone.md.bak", "/m/kept.md"], rows.Select(r => r.FilePathKey).Distinct().Order());
        Assert.Equal(5, rows.Count);
        Assert.DoesNotContain(await Store.SearchSparseAsync("ledger", 100), m => m.FilePathKey == "/m/gone.md");
        Assert.DoesNotContain(await Store.SearchDenseAsync(Axis(0), 100), m => m.FilePathKey == "/m/gone.md");
    }
}

/// <summary>
/// The in-memory index the other tests search with, held to the same contract as the real one: what
/// they show with it is worth what this shows about it. Needs nothing, so it always runs.
/// </summary>
public sealed class InMemoryVectorIndexTests : VectorIndexContractTests
{
    private readonly FakeVectorIndex _index = new();

    protected override IVectorIndex Store => _index;
    protected override Task<int> CountAsync() => Task.FromResult(_index.Points.Count);
}
