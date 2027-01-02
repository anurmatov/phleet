using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using System.Text.Json;
using Fleet.Memory.Configuration;
using Fleet.Memory.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using SQLitePCL;

namespace Fleet.Memory.Data;

/// <summary>
/// The search index inside this process: every point is a row of one SQLite file below the memory
/// files, and all of them are held in memory, where every search looks at each one. A search is
/// answered as <see cref="VectorStore"/> has Qdrant answer it.
///
/// A write goes to the file first, in one transaction, and then replaces the array of points as a
/// whole. So a search takes no lock and sees all of a write or none of it, and a write that fails
/// leaves both as they were. The Markdown files are the source of truth: this file can always be
/// deleted, and the next start embeds every memory again.
/// </summary>
public sealed class SqliteVectorIndex(
    IOptions<StorageOptions> storageOptions, IOptions<EmbeddingOptions> embeddingOptions, ILogger<SqliteVectorIndex> logger) : IVectorIndex, IDisposable
{
    /// <summary>The directory below <c>Storage:Path</c> that holds the index. Nothing in it is a memory.</summary>
    public const string DirectoryName = ".index";
    public const string FileName = "memory-index.db";

    private readonly string _file = Path.Combine(storageOptions.Value.Path, DirectoryName, FileName);
    private readonly int _dimensions = embeddingOptions.Value.Dimensions;

    // Held by a write, and by the first call of all, which opens the file and reads it.
    private readonly Lock _writing = new();
    private SqliteConnection? _connection;
    private Dictionary<(string FilePath, int SectionIndex), Point> _byKey = [];
    private volatile Point[]? _points;

    /// <summary>One row, never changed once made. The terms are in ascending order.</summary>
    private sealed record Point(
        string FilePath, int SectionIndex, float[] Dense, uint[] Terms, float[] Frequencies, Dictionary<string, object> Payload)
    {
        public float FrequencyOf(uint term) => Array.BinarySearch(Terms, term) is >= 0 and var at ? Frequencies[at] : 0;
        public int Integer(string key, int missing) => Payload.TryGetValue(key, out var value) && value is long number ? (int)number : missing;
    }

    public Task EnsureCollectionAsync(CancellationToken ct = default)
    {
        Points();
        return Task.CompletedTask;
    }

    /// <summary>The points as they are now. A request can come before the start has opened the index, and then opens it.</summary>
    private Point[] Points()
    {
        if (_points is { } points) return points;
        lock (_writing)
        {
            if (_points is not null) return _points;
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            try
            {
                Open();
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is raw.SQLITE_CORRUPT or raw.SQLITE_NOTADB)
            {
                logger.LogWarning("The search index {File} is damaged ({Error}): it is made anew, and every memory is embedded again", _file, ex.Message);
                foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(_file + suffix);
                Open();
            }
            logger.LogInformation("Search index {File}: {Count} point(s)", _file, _byKey.Count);
            return _points = [.. _byKey.Values];
        }
    }

    private void Open()
    {
        // Not pooled: a closed connection is to let go of the file.
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _file, Pooling = false }.ToString());
        try
        {
            connection.Open();
            // NORMAL: a power cut can lose the last writes, which the next start finds and makes again, but not damage the file.
            Execute(connection, """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                CREATE TABLE IF NOT EXISTS points (
                    file_path TEXT NOT NULL, section_index INTEGER NOT NULL,
                    dense BLOB NOT NULL, terms BLOB NOT NULL, frequencies BLOB NOT NULL, payload TEXT NOT NULL,
                    PRIMARY KEY (file_path, section_index));
                """);

            var mismatched = Execute(connection, "DELETE FROM points WHERE length(dense) <> $bytes", ("$bytes", _dimensions * sizeof(float)));
            if (mismatched > 0)
                logger.LogWarning("Dropped {Count} point(s) that are not {Dimensions}d, as now configured; their memories are embedded again", mismatched, _dimensions);

            var read = new Dictionary<(string, int), Point>();
            using var select = connection.CreateCommand();
            select.CommandText = "SELECT file_path, section_index, dense, terms, frequencies, payload FROM points";
            using var row = select.ExecuteReader();
            while (row.Read())
            {
                var point = new Point(row.GetString(0), row.GetInt32(1), FromBlob<float>(row, 2), FromBlob<uint>(row, 3), FromBlob<float>(row, 4),
                    ReadPayload(row.GetString(5)));
                read[(point.FilePath, point.SectionIndex)] = point;
            }
            (_connection, _byKey) = (connection, read);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public Task UpsertAsync(IReadOnlyList<IndexPoint> points, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var rows = points.Select(p =>
        {
            if (p.Dense.Length != _dimensions)
                throw new ArgumentException($"The index holds vectors of {_dimensions} dimensions, and was given one of {p.Dense.Length}.", nameof(points));
            var (terms, frequencies) = Bm25Tokenizer.Tokenize(p.SparseText);
            Array.Sort(terms, frequencies);
            // The payload held is the one read back, so that it is the same before and after a restart.
            var payload = JsonSerializer.Serialize(p.Payload);
            return (Point: new Point(p.FilePathKey, p.SectionIndex, p.Dense, terms, frequencies, ReadPayload(payload)), Payload: payload);
        }).ToList();

        Write(connection =>
        {
            foreach (var (p, payload) in rows)
                Execute(connection, "INSERT OR REPLACE INTO points VALUES ($path, $section, $dense, $terms, $frequencies, $payload)",
                    ("$path", p.FilePath), ("$section", p.SectionIndex), ("$dense", ToBlob(p.Dense)),
                    ("$terms", ToBlob(p.Terms)), ("$frequencies", ToBlob(p.Frequencies)), ("$payload", payload));
        }, () =>
        {
            foreach (var (p, _) in rows) _byKey[(p.FilePath, p.SectionIndex)] = p;
        });
        return Task.CompletedTask;
    }

    public Task DeleteStaleAsync(string filePathKey, string keepHash, CancellationToken ct = default) =>
        RemoveAsync(p => p.FilePath == filePathKey && p.Payload.GetValueOrDefault(IndexPayload.IndexHash) as string != keepHash, ct);

    public Task DeleteAsync(string filePathKey, CancellationToken ct = default) =>
        RemoveAsync(p => p.FilePath == filePathKey, ct);

    private Task RemoveAsync(Func<Point, bool> which, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_writing)
        {
            var gone = Points().Where(which).ToList();
            if (gone.Count == 0) return Task.CompletedTask;
            Write(connection =>
            {
                foreach (var p in gone)
                    Execute(connection, "DELETE FROM points WHERE file_path = $path AND section_index = $section", ("$path", p.FilePath), ("$section", p.SectionIndex));
            }, () =>
            {
                foreach (var p in gone) _byKey.Remove((p.FilePath, p.SectionIndex));
            });
        }
        return Task.CompletedTask;
    }

    /// <summary>To the file, and only when that is committed to what searches see.</summary>
    private void Write(Action<SqliteConnection> toFile, Action toMemory)
    {
        lock (_writing)
        {
            Points();
            using (var transaction = _connection!.BeginTransaction())
            {
                toFile(_connection);
                transaction.Commit();
            }
            toMemory();
            _points = [.. _byKey.Values];
        }
    }

    public Task<List<IndexMatch>> SearchDenseAsync(float[] queryEmbedding, int limit, IndexFilter? filter = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Best(Points().Where(p => Passes(p, filter)).Select(p =>
        {
            var score = TensorPrimitives.CosineSimilarity(queryEmbedding, p.Dense);
            return (p, float.IsNaN(score) ? 0 : score);   // a vector of zeros is like nothing
        }), limit));
    }

    /// <summary>
    /// A point's score is the sum, over the words of the query, of how often it has the word times
    /// the word's weight: the fewer points hold it, the more. The weight is Qdrant's (its IDF
    /// modifier, over all points whatever the filter).
    /// </summary>
    public Task<List<IndexMatch>> SearchSparseAsync(string queryText, int limit, IndexFilter? filter = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var (terms, frequencies) = Bm25Tokenizer.Tokenize(queryText);
        if (terms.Length == 0) return Task.FromResult(new List<IndexMatch>());

        var points = Points();
        var weights = terms.Zip(frequencies, (term, frequency) =>
        {
            var holding = points.Count(p => p.FrequencyOf(term) > 0);
            return (Term: term, Weight: frequency * MathF.Log(1 + (points.Length - holding + 0.5f) / (holding + 0.5f)));
        }).ToArray();

        return Task.FromResult(Best(points.Where(p => Passes(p, filter))
            .Select(p => (Point: p, Score: weights.Sum(w => w.Weight * p.FrequencyOf(w.Term))))
            .Where(x => x.Score > 0), limit));
    }

    /// <summary>The best section of each memory, best first.</summary>
    private static List<IndexMatch> Best(IEnumerable<(Point Point, float Score)> scored, int limit) => scored
        .OrderByDescending(x => x.Score).ThenBy(x => x.Point.FilePath, StringComparer.Ordinal).ThenBy(x => x.Point.SectionIndex)
        .DistinctBy(x => x.Point.FilePath)
        .Take(limit)
        .Select(x => new IndexMatch(x.Point.FilePath, x.Score,
            x.Point.Integer(IndexPayload.SectionStart, 0), x.Point.Integer(IndexPayload.SectionLength, -1)))
        .ToList();

    private static bool Passes(Point point, IndexFilter? filter) =>
        filter is null
        || (filter.Keywords.All(k => HasKeyword(point, k.Key, k.Value))
            && (filter.UpdatedSince is not { } since || (point.Payload.TryGetValue(IndexPayload.UpdatedTs, out var at) && at is long updated && updated >= since)));

    private static bool HasKeyword(Point point, string key, string value) => point.Payload.GetValueOrDefault(key) switch
    {
        string held => held == value,
        string[] held => held.Contains(value),
        _ => false,
    };

    public Task<List<Dictionary<string, string>>> ScrollFilteredAsync(Dictionary<string, string>? filters = null, CancellationToken ct = default) =>
        Task.FromResult(Points()
            .Where(p => p.SectionIndex == 0 && (filters ?? []).All(f => HasKeyword(p, f.Key, f.Value)))
            .OrderBy(p => p.FilePath, StringComparer.Ordinal)
            .Select(p => p.Payload.ToDictionary(field => field.Key, field => field.Value switch
            {
                string text => text,
                string[] list => string.Join(", ", list),
                _ => "",   // as VectorStore lists a number
            }))
            .ToList());

    public Task<List<IndexPointInfo>> ScrollIndexInfoAsync(CancellationToken ct = default) =>
        Task.FromResult(Points().Select(p => new IndexPointInfo(
            p.FilePath,
            p.Payload.GetValueOrDefault(IndexPayload.IndexHash) as string ?? "",
            p.Integer(IndexPayload.IndexFormat, 0),
            p.Integer(IndexPayload.SectionIndex, 0),
            p.Integer(IndexPayload.SectionCount, 1))).ToList());

    public void Dispose()
    {
        lock (_writing) _connection?.Dispose();
    }

    private static int Execute(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return command.ExecuteNonQuery();
    }

    /// <summary>A payload is strings, lists of strings and whole numbers (<see cref="MemoryIndexPlan.Payload"/>).</summary>
    private static Dictionary<string, object> ReadPayload(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!.ToDictionary(field => field.Key, field => field.Value.ValueKind switch
        {
            JsonValueKind.Array => field.Value.EnumerateArray().Select(item => item.GetString()!).ToArray(),
            JsonValueKind.Number => (object)field.Value.GetInt64(),
            _ => field.Value.GetString()!,
        });

    private static byte[] ToBlob<T>(T[] values) where T : struct => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static T[] FromBlob<T>(SqliteDataReader row, int column) where T : struct => MemoryMarshal.Cast<byte, T>(row.GetFieldValue<byte[]>(column)).ToArray();
}
