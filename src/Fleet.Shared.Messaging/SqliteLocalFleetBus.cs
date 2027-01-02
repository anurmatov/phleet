using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Fleet.Shared;

/// <summary>Single host, same OS user and PID namespace. Handlers never run inside a transaction.</summary>
public sealed class SqliteLocalFleetBus : IFleetBus
{
    private readonly SqliteConnection _db;
    private readonly HashSet<Subscription> _subscriptions = [];
    private static event Action<string>? Published;
    private volatile bool _disposed;
    private volatile bool _faulted;
    private long _nextReap;
    // A reused PID must not inherit an earlier process's exclusive queues or claims.
    private static readonly string Owner = $"{Environment.ProcessId}:{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";

    // A process can outlive a subscription that stopped while the database was locked.
    private static readonly ConcurrentDictionary<string, byte> LiveConsumers = new();

    public bool IsConnected => !_disposed && !_faulted && _db.State == System.Data.ConnectionState.Open;

    public SqliteLocalFleetBus(string path)
    {
        var file = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            // Create privately before SQLite opens it: new WAL and SHM inherit the database mode.
            if (!File.Exists(file))
            {
                try
                {
                    using var created = new FileStream(file, new FileStreamOptions
                    {
                        Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = mode
                    });
                }
                catch (IOException) when (File.Exists(file)) { }
            }
            foreach (var name in new[] { file, file + "-wal", file + "-shm" })
            {
                if (new FileInfo(name).LinkTarget != null)
                    throw new IOException("Local bus database files cannot be symbolic links.");
                try { File.SetUnixFileMode(name, mode); }
                catch (FileNotFoundException) when (name != file) { }
            }
        }

        _db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = file, Pooling = false, DefaultTimeout = 5, ForeignKeys = true
        }.ToString());
        try
        {
            _db.Open();
            Execute("PRAGMA busy_timeout=5000");
            using var wal = Command("PRAGMA journal_mode=WAL");
            if (wal.ExecuteScalar() as string != "wal") throw new IOException("Local bus requires WAL.");
            Execute("""
                CREATE TABLE IF NOT EXISTS exchanges(name TEXT PRIMARY KEY, kind INTEGER, durable INTEGER);
                CREATE TABLE IF NOT EXISTS queues(name TEXT PRIMARY KEY, durable INTEGER, owner TEXT);
                CREATE TABLE IF NOT EXISTS bindings(
                    queue TEXT REFERENCES queues ON DELETE CASCADE, exchange TEXT REFERENCES exchanges,
                    pattern TEXT, PRIMARY KEY(exchange,queue,pattern));
                CREATE TABLE IF NOT EXISTS messages(
                    id INTEGER PRIMARY KEY AUTOINCREMENT, queue TEXT REFERENCES queues ON DELETE CASCADE,
                    routing TEXT, body BLOB, headers TEXT, expires INTEGER, claimed TEXT);
                CREATE INDEX IF NOT EXISTS pending ON messages(queue,id);
                CREATE INDEX IF NOT EXISTS claims ON messages(claimed) WHERE claimed IS NOT NULL;
                CREATE INDEX IF NOT EXISTS expiry ON messages(queue,expires) WHERE expires IS NOT NULL;
                """);
            Reap();
        }
        catch { _db.Dispose(); throw; }
    }

    private SqliteCommand Command(string sql, params object?[] values)
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        for (int i = 0; i < values.Length; i++)
            cmd.Parameters.AddWithValue($"@p{i}", values[i] ?? DBNull.Value);
        return cmd;
    }

    private void Execute(string sql, params object?[] values)
    {
        using var cmd = Command(sql, values);
        cmd.ExecuteNonQuery();
    }

    // BEGIN IMMEDIATE serializes claims across connections, not across handler execution.
    private void Write(Action action)
    {
        lock (_db)
        {
            using var tx = _db.BeginTransaction();
            action();
            tx.Commit();
        }
    }

    private void Reap()
    {
        _nextReap = Environment.TickCount64 + 1000;
        using var cmd = Command("SELECT owner FROM queues WHERE owner IS NOT NULL UNION SELECT claimed FROM messages WHERE claimed IS NOT NULL");
        var dead = new List<string>();
        using (var rows = cmd.ExecuteReader())
        {
            while (rows.Read())
            {
                var token = rows.GetString(0);
                if (token == Owner) continue;
                if (token.StartsWith(Owner + ":", StringComparison.Ordinal))
                {
                    if (!LiveConsumers.ContainsKey(token)) dead.Add(token);
                    continue;
                }
                var parts = token.Split(':');
                try
                {
                    using var process = Process.GetProcessById(int.Parse(parts[0]));
                    if (!process.HasExited && new DateTimeOffset(process.StartTime).ToUnixTimeSeconds() <= long.Parse(parts[1]))
                        continue;
                }
                catch (ArgumentException) { /* no such process */ }
                dead.Add(token);
            }
        }
        foreach (var token in dead)
            Write(() =>
            {
                Execute("DELETE FROM queues WHERE owner=@p0", token);
                Execute("UPDATE messages SET claimed=NULL WHERE claimed=@p0", token);
            });
    }

    public Task DeclareExchangeAsync(string name, ExchangeKind kind, bool durable, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        Write(() =>
        {
            Execute("INSERT OR IGNORE INTO exchanges VALUES(@p0,@p1,@p2)", name, (int)kind, durable);
            using var check = Command("SELECT 1 FROM exchanges WHERE name=@p0 AND kind=@p1 AND durable=@p2", name, (int)kind, durable);
            if (check.ExecuteScalar() is null) throw new InvalidOperationException("Exchange declaration mismatch.");
        });
        return Task.CompletedTask;
    }

    public Task PublishAsync(string exchange, string routingKey, ReadOnlyMemory<byte> body,
        IReadOnlyDictionary<string, string>? headers = null, long? expirationMs = null, CancellationToken ct = default, bool mandatory = false)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (expirationMs < 0) throw new ArgumentOutOfRangeException(nameof(expirationMs));
        lock (_db)
        {
            if (Environment.TickCount64 >= _nextReap) Reap();
        }
        Write(() =>
        {
            using var lookup = Command("SELECT kind FROM exchanges WHERE name=@p0", exchange);
            var kind = (ExchangeKind)Convert.ToInt32(lookup.ExecuteScalar() ??
                throw new InvalidOperationException("Undeclared exchange."));
            using var bindings = Command("SELECT queue,pattern FROM bindings WHERE exchange=@p0", exchange);
            var targets = new HashSet<string>();
            using (var rows = bindings.ExecuteReader())
            {
                while (rows.Read())
                {
                    var pattern = rows.GetString(1);
                    if (kind == ExchangeKind.Fanout || pattern == routingKey ||
                        (kind == ExchangeKind.Topic && Matches(pattern, routingKey)))
                        targets.Add(rows.GetString(0));
                }
            }
            if (mandatory && targets.Count == 0) throw new InvalidOperationException("No matching queue.");
            var expiry = checked(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + expirationMs);
            foreach (var queue in targets)
                Execute("INSERT INTO messages(queue,routing,body,headers,expires) VALUES(@p0,@p1,@p2,@p3,@p4)",
                    queue, routingKey, body.ToArray(), headers is null ? null : JsonSerializer.Serialize(headers), expiry);
        });
        Published?.Invoke(_db.DataSource);
        return Task.CompletedTask;
    }

    private static bool Matches(string pattern, string key)
    {
        var words = key.Length == 0 ? [] : key.Split('.');
        var matched = new bool[words.Length + 1];
        matched[0] = true;
        foreach (string part in pattern.Split('.'))
        {
            if (part == "#")
            {
                for (int i = 1; i <= words.Length; i++) matched[i] |= matched[i - 1];
            }
            else
            {
                for (int i = words.Length; i > 0; i--)
                    matched[i] = matched[i - 1] && (part == "*" || part == words[i - 1]);
                matched[0] = false;
            }
        }
        return matched[^1];
    }

    public Task SetBindingAsync(SubscriptionOptions options, bool bound, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_db) SetBinding(options, bound);
        return Task.CompletedTask;
    }

    private void SetBinding(SubscriptionOptions options, bool bound)
    {
        var queue = options.Queue;
        ObjectDisposedException.ThrowIf(_disposed, this);
        Reap();
        if (!bound)
        {
            Execute("DELETE FROM bindings WHERE queue=@p0 AND exchange=@p1 AND pattern=@p2",
                queue, options.Exchange, options.RoutingKey);
            return;
        }
        Write(() =>
        {
            using var exchange = Command("SELECT 1 FROM exchanges WHERE name=@p0 AND kind=@p1",
                options.Exchange, (int)options.ExchangeKind);
            if (exchange.ExecuteScalar() is null) throw new InvalidOperationException("Missing or mismatched exchange.");
            using var existing = Command("SELECT owner IS NULL AND durable=@p1 FROM queues WHERE name=@p0", queue, options.Durable);
            if (existing.ExecuteScalar() is long ok && (ok == 0 || options.ExclusiveAutoDelete))
                throw new InvalidOperationException("Exclusive or mismatched queue.");
            Execute("INSERT OR IGNORE INTO queues VALUES(@p0,@p1,@p2)", queue, options.Durable,
                options.ExclusiveAutoDelete ? Owner : null);
            Execute("INSERT OR IGNORE INTO bindings VALUES(@p0,@p1,@p2)", queue, options.Exchange, options.RoutingKey);
        });
    }

    public Task<IAsyncDisposable> SubscribeAsync(SubscriptionOptions options,
        Func<BusDelivery, Task<DeliveryDisposition>> handler, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var queue = options.Queue.Length == 0 ? Guid.NewGuid().ToString("N") : options.Queue;
        lock (_db)
        {
            SetBinding(options with { Queue = queue }, true);
            var sub = new Subscription(this, queue, options, handler);
            _subscriptions.Add(sub);
            return Task.FromResult<IAsyncDisposable>(sub);
        }
    }

    private (long Id, BusDelivery Delivery)? Claim(string queue, bool autoAck, string consumer)
    {
        lock (_db)
        {
            if (Environment.TickCount64 >= _nextReap) Reap();
            // Avoid taking the WAL writer lock on every idle poll.
            using var peek = Command("SELECT 1 FROM messages WHERE queue=@p0 AND claimed IS NULL LIMIT 1", queue);
            if (peek.ExecuteScalar() is null) return null;
            (long, BusDelivery)? result = null;
            Write(() =>
            {
                Execute("DELETE FROM messages WHERE queue=@p0 AND claimed IS NULL AND expires<=@p1",
                    queue, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                using var cmd = Command("SELECT id,routing,body,headers FROM messages WHERE queue=@p0 AND claimed IS NULL ORDER BY id LIMIT 1", queue);
                using var row = cmd.ExecuteReader();
                if (!row.Read()) return;
                var id = row.GetInt64(0);
                result = (id, new BusDelivery(row.GetString(1), (byte[])row[2],
                    row.IsDBNull(3) ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(row.GetString(3))));
                row.Close();
                if (autoAck) Execute("DELETE FROM messages WHERE id=@p0", id);
                else Execute("UPDATE messages SET claimed=@p1 WHERE id=@p0", id, consumer);
            });
            return result;
        }
    }

    private sealed class Subscription : IAsyncDisposable
    {
        private readonly string _file;
        private readonly SemaphoreSlim _wake = new(0, 1);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _pump;

        public Subscription(SqliteLocalFleetBus bus, string queue, SubscriptionOptions options,
            Func<BusDelivery, Task<DeliveryDisposition>> handler)
        {
            _file = bus._db.DataSource;
            var consumer = $"{Owner}:{Guid.NewGuid():N}";
            LiveConsumers.TryAdd(consumer, 0);
            Published += Wake;
            async Task DeliverAsync((long Id, BusDelivery Delivery) item)
            {
                DeliveryDisposition result;
                try { result = await handler(item.Delivery); }
                catch { result = DeliveryDisposition.NackRequeue; }
                if (!options.AutoAck)
                {
                    // A busy disposition must not replay the handler's side effects.
                    await RetryBusyAsync(() =>
                    {
                        lock (bus._db)
                            bus.Execute(result == DeliveryDisposition.NackRequeue
                                ? "UPDATE messages SET claimed=NULL WHERE id=@p0"
                                : "DELETE FROM messages WHERE id=@p0", item.Id);
                        return true;
                    });
                }
            }

            _pump = Task.Run(async () =>
            {
                var inFlight = new List<Task>();
                int delay = 10;
                try
                {
                    while (!_stop.IsCancellationRequested)
                    {
                        // South keeps a delivery pending until terminal commit. Continue intake
                        // in claim order while earlier handlers await those acknowledgements.
                        if (inFlight.Count >= options.Prefetch && inFlight.Count > 0)
                            await Task.WhenAny(inFlight);
                        for (int i = inFlight.Count - 1; i >= 0; i--)
                            if (inFlight[i].IsCompleted)
                            {
                                await inFlight[i];
                                inFlight.RemoveAt(i);
                            }
                        if (await RetryBusyAsync(() => bus.Claim(queue, options.AutoAck, consumer)) is not { } item)
                        {
                            await _wake.WaitAsync(delay, _stop.Token);
                            delay = Math.Min(250, delay * 2);
                            continue;
                        }
                        delay = 10;
                        var delivery = DeliverAsync(item);
                        if (options.Prefetch <= 1) await delivery;
                        else inFlight.Add(delivery);
                    }
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
                catch
                {
                    bus._faulted = true;
                    throw;
                }
                finally
                {
                    await Task.WhenAll(inFlight).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    LiveConsumers.TryRemove(consumer, out _);
                    Published -= Wake;
                    lock (bus._db)
                    {
                        if (options.ExclusiveAutoDelete) bus.Execute("DELETE FROM queues WHERE name=@p0", queue);
                        bus._subscriptions.Remove(this);
                    }
                }
            });
        }

        private async Task<T> RetryBusyAsync<T>(Func<T> operation)
        {
            while (true)
            {
                try { return operation(); }
                catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6) // SQLITE_BUSY / SQLITE_LOCKED
                {
                    await Task.Delay(50, _stop.Token);
                }
            }
        }

        private void Wake(string file)
        {
            if (file != _file) return;
            lock (_wake) { if (_wake.CurrentCount == 0) _wake.Release(); }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            await _pump;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Subscription[] subscriptions;
        lock (_db)
        {
            if (_disposed) return;
            _disposed = true;
            subscriptions = _subscriptions.ToArray();
        }
        try { await Task.WhenAll(subscriptions.Select(s => s.DisposeAsync().AsTask())); }
        finally { _db.Dispose(); }
    }
}
