using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace Fleet.Orchestrator.Services;

/// <summary>
/// Generic config service: reads .env as an opaque bag, enforces a server-side denylist,
/// expands agent-derived key templates, and broadcasts <c>config.changed</c> on reload/write.
///
/// Replaces the registry-driven CredentialsService propagation model (issue #69).
/// </summary>
public sealed class ConfigService : IConfigWriter, IAclChangeNotifier
{
    // ── Denylist ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Keys that may never be returned or written via the config API, regardless of auth.
    /// These are database credentials or the general orchestrator auth token (mounted into
    /// every agent container — exposing it via the config API would let any agent read all
    /// peer bot tokens).
    ///
    /// <c>FLEET_COMMS_JOURNAL_</c> holds the conversation journal's token-signing key, and the
    /// whole prefix is denied: the non-secret journal keys are operator-edited in <c>.env</c>,
    /// never through this API.
    ///
    /// <c>FLEET_COMMS_MEDIA_</c> and <c>FLEET_COMMS_MINIO_</c> are the journal object store's
    /// bucket credentials and root password (#388), and they need their OWN prefixes. The matcher
    /// below is <see cref="string.StartsWith"/> on the whole key, so the existing <c>MINIO_</c>
    /// entry — which catches <c>MINIO_ACCESS_KEY</c> — does NOT cover
    /// <c>FLEET_COMMS_MINIO_ROOT_PASSWORD</c>: the prefix is not a substring of it. A deployment
    /// that turned on journal media and could read its own bucket secret back out of
    /// <c>/api/config/all</c> is the failure this line exists to prevent.
    ///
    /// <c>FLEET_SHARE_</c> holds the share store's SeaweedFS signing key (#399); its access keys are
    /// the <c>MINIO_</c> ones.
    ///
    /// <c>FLEET_SECRET_INTAKE_</c> keys are written only by a secret intake redemption (#751) and read
    /// only as bound secrets: never listed, resolved or written here.
    /// </summary>
    private static readonly string[] DenylistPrefixes =
        ["MYSQL_", "DB_", "FLEET_MYSQL_", "MINIO_", "CLAUDE_CREDENTIALS_", "CODEX_CREDENTIALS_",
         "FLEET_COMMS_JOURNAL_", "FLEET_COMMS_MEDIA_", "FLEET_COMMS_MINIO_", "FLEET_COMMS_SEAWEEDFS_",
         "FLEET_SHARE_", SecretIntakeRules.Prefix];

    private static readonly HashSet<string> DenylistExact =
        new([
            "ORCHESTRATOR_AUTH_TOKEN",
            "ORCHESTRATOR_CONFIG_TOKEN",
            "JWT_SECRET",
            "TOTP_SECRET",
            "GITHUB_APP_PEM",
            "POLYMARKET_PRIVATE_KEY",
            // Signs every agent's identity token: whoever reads it can be any agent.
            ContainerSpecBuilder.AgentIdentityKeyName,
            // What fleet-memory and the Temporal clients present to their servers
            // (docs/datastore-client-auth.md): whoever reads one goes around the service that holds it.
            "FLEET_QDRANT_API_KEY",
            "FLEET_TEMPORAL_BEARER_TOKEN",
        ], StringComparer.OrdinalIgnoreCase);

    public static bool IsDenylisted(string key) =>
        DenylistExact.Contains(key) ||
        DenylistPrefixes.Any(p => key.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    // ── Agent-derived template ────────────────────────────────────────────────

    private const string ShortnamePlaceholder = "{SHORTNAME}";

    public static bool IsAgentDerivedTemplate(string keyTemplate) =>
        keyTemplate.Contains(ShortnamePlaceholder, StringComparison.OrdinalIgnoreCase);

    public static Regex TemplateToRegex(string keyTemplate)
    {
        var escaped = Regex.Escape(keyTemplate).Replace(
            Regex.Escape(ShortnamePlaceholder), @"[^_]+", StringComparison.OrdinalIgnoreCase);
        return new Regex($"^{escaped}$", RegexOptions.IgnoreCase);
    }

    // ── Mask ──────────────────────────────────────────────────────────────────

    private static readonly string[] SensitivePatterns =
        ["_TOKEN", "_KEY", "_SECRET", "_PASSWORD", "_PEM", "_PRIVATE", "_CREDENTIAL"];

    internal static bool IsSensitiveKey(string key) =>
        SensitivePatterns.Any(p => key.Contains(p, StringComparison.OrdinalIgnoreCase));

    internal static string MaskValue(string key, string value)
    {
        if (!IsSensitiveKey(key)) return value;
        if (value.Length <= 4) return new string('•', 3);
        return "•••" + value[^4..];
    }

    // ── Fields ────────────────────────────────────────────────────────────────

    private readonly string _envFilePath;
    private readonly string _rabbitHost;
    private readonly string _rabbitExchange;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ConfigService> _logger;

    private Dictionary<string, string>? _cache;
    private DateTime _cacheExpiry = DateTime.MinValue;
    private readonly object _cacheLock = new();

    // Persistent RabbitMQ connection+channel for config.changed publishes (L1).
    // Recreated on failure; null means not yet initialized or last publish failed.
    private IConnection? _publishConn;
    private IChannel? _publishChannel;
    private readonly SemaphoreSlim _publishLock = new(1, 1);

    public ConfigService(
        IConfiguration config,
        IOptions<RabbitMqOptions> rabbitOptions,
        IServiceScopeFactory scopeFactory,
        ILogger<ConfigService> logger)
    {
        _envFilePath = ProvisioningOptions.From(config).EnvFilePath;
        _rabbitHost = rabbitOptions.Value.Host;
        _rabbitExchange = rabbitOptions.Value.Exchange;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    // ── Cache ─────────────────────────────────────────────────────────────────

    private Dictionary<string, string> LoadCache()
    {
        lock (_cacheLock)
        {
            if (_cache is not null && DateTime.UtcNow < _cacheExpiry)
                return _cache;
            _cache = EnvFile.Read(_envFilePath);
            _cacheExpiry = DateTime.UtcNow.AddSeconds(30);
            return _cache;
        }
    }

    private void InvalidateCache()
    {
        lock (_cacheLock) { _cache = null; _cacheExpiry = DateTime.MinValue; }
    }

    // ── API ────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Returns the set of keys from <paramref name="keys"/> that currently exist in .env.
    /// Used by <see cref="Fleet.Orchestrator.Tools.SetConfigValuesTool"/> to classify
    /// written keys as "created" vs "updated" in the response.
    /// </summary>
    public HashSet<string> GetExistingKeys(IEnumerable<string> keys)
    {
        var env = LoadCache();
        return keys.Where(k => env.ContainsKey(k)).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Returns the full .env map minus denylisted keys, with sensitive values masked.
    /// Used by GET /api/config/all (dashboard Credentials table).
    /// </summary>
    public Dictionary<string, string> GetAll()
    {
        var env = LoadCache();
        return env
            .Where(kv => !IsDenylisted(kv.Key))
            .ToDictionary(kv => kv.Key, kv => MaskValue(kv.Key, kv.Value), StringComparer.Ordinal);
    }

    /// <summary>
    /// Resolves the requested keys, splitting into literal and agent-derived.
    /// Denylisted keys are silently omitted. Unknown literal keys are silently omitted.
    /// Agent-derived templates are expanded by joining the agents table.
    /// On MySQL failure the agentDerived map is empty (logged as warning).
    /// </summary>
    public async Task<ConfigValuesResult> GetValuesAsync(
        IEnumerable<string> keys, CancellationToken ct = default)
    {
        var env = LoadCache();
        var literals = new Dictionary<string, string>(StringComparer.Ordinal);
        var templates = new List<string>();

        foreach (var key in keys)
        {
            if (IsDenylisted(key)) continue;
            if (IsAgentDerivedTemplate(key))
                templates.Add(key);
            else if (env.TryGetValue(key, out var val))
                literals[key] = val;
            // unknown literal keys are silently omitted
        }

        var agentDerived = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);

        if (templates.Count > 0)
        {
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetService<OrchestratorDbContext>();
                if (db is not null)
                {
                    var agents = await db.Agents
                        .AsNoTracking()
                        .Include(a => a.EnvRefs)
                        .ToListAsync(ct);

                    foreach (var template in templates)
                    {
                        var rx = TemplateToRegex(template);
                        var perAgent = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                        foreach (var agent in agents)
                        {
                            // A template is not denylisted, but what it resolves to can be: a
                            // denylisted Env Ref is left out before one is picked, never read.
                            var matches = agent.EnvRefs
                                .Where(r => rx.IsMatch(r.EnvKeyName) && !IsDenylisted(r.EnvKeyName))
                                .OrderBy(r => r.EnvKeyName)
                                .ToList();

                            if (matches.Count > 1)
                                _logger.LogWarning(
                                    "Agent '{Agent}' has {Count} env_refs matching template '{Template}' " +
                                    "— using '{Selected}'. Remove duplicates to suppress this warning.",
                                    agent.Name, matches.Count, template, matches[0].EnvKeyName);

                            var envRef = matches.FirstOrDefault();
                            if (envRef is null) continue;

                            if (env.TryGetValue(envRef.EnvKeyName, out var tokenVal) &&
                                !string.IsNullOrEmpty(tokenVal))
                                perAgent[agent.Name] = tokenVal;
                        }
                        agentDerived[template] = perAgent;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "MySQL unavailable during agent-derived key expansion — agentDerived will be empty");
            }
        }

        return new ConfigValuesResult(literals, agentDerived);
    }

    /// <summary>
    /// Re-reads .env from disk, diffs against in-memory cache, and publishes a single
    /// <c>config.changed</c> event with the changed key names (denylisted keys excluded).
    /// Returns the list of changed non-denylisted keys.
    /// RabbitMQ publish failure is logged but does not fail the reload (returns changed keys anyway).
    /// </summary>
    public async Task<List<string>> ReloadAsync(CancellationToken ct = default)
    {
        var before = LoadCache();
        return await ReloadCoreAsync(before, ct);
    }

    /// <summary>
    /// Core reload that diffs <paramref name="before"/> against a fresh read of the .env file.
    /// Used by <see cref="ReloadAsync"/> (captures before from cache) and by
    /// <see cref="PutValuesAsync"/> (captures before before the write so the diff is non-empty).
    /// </summary>
    internal async Task<List<string>> ReloadCoreAsync(Dictionary<string, string> before, CancellationToken ct)
    {
        InvalidateCache();
        var after = EnvFile.Read(_envFilePath);

        lock (_cacheLock)
        {
            _cache = after;
            _cacheExpiry = DateTime.UtcNow.AddSeconds(30);
        }

        // Diff: keys that were added, changed, or removed
        var changedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (k, v) in after)
        {
            if (!before.TryGetValue(k, out var prev) || prev != v)
                changedKeys.Add(k);
        }
        foreach (var k in before.Keys)
        {
            if (!after.ContainsKey(k))
                changedKeys.Add(k);
        }

        // Filter out denylisted keys before broadcasting
        var publicChanged = changedKeys.Where(k => !IsDenylisted(k)).ToList();

        if (publicChanged.Count > 0)
            await PublishConfigChangedAsync(publicChanged, ct);

        return publicChanged;
    }

    /// <summary>
    /// Atomically writes the given key-value pairs to .env (mutex + bak + tmp rename),
    /// then triggers a reload (diff + publish config.changed).
    /// Denylisted keys in the payload are rejected with an exception.
    /// Returns the list of changed non-denylisted keys.
    /// </summary>
    public async Task<List<string>> PutValuesAsync(
        Dictionary<string, string> kvs, CancellationToken ct = default)
    {
        foreach (var key in kvs.Keys)
        {
            // Checked as written: .env trims names when it reads them, so " KEY" or "KEY\n" would
            // pass the denylist below and then replace KEY itself.
            if (!Fleet.Shared.SecretBindingRules.IsEnvKey(key))
                throw new InvalidConfigKeyException("A config key is letters, digits and underscores, starting with a letter or underscore.");
            if (IsDenylisted(key))
                throw new DenylistedException($"Key '{key}' is not writable via the config API.");
        }

        // The one .env write lock (EnvFile), shared with setup's writes.
        Dictionary<string, string> before;
        using (await EnvFile.LockAsync(ct))
        {
            // Capture the pre-write snapshot while holding the lock so the diff in
            // ReloadCoreAsync sees the actual delta, not an empty diff (B2/M2 fix).
            before = LoadCache();
            await AtomicWriteAsync(kvs, ct);
        }

        return await ReloadCoreAsync(before, ct);
    }

    // ── Atomic write ──────────────────────────────────────────────────────────

    /// <summary>
    /// Writes multiple key-value pairs atomically to .env.
    /// Must be called with <see cref="EnvFile.LockAsync"/> held.
    /// </summary>
    internal async Task AtomicWriteAsync(Dictionary<string, string> kvs, CancellationToken ct)
    {
        foreach (var (k, v) in kvs)
        {
            if (v.Contains('\n') || v.Contains('\r'))
                throw new ArgumentException($"Value for '{k}' contains a newline — not allowed in .env files");
        }

        await EnvFile.EditWhileLockedAsync(
            _envFilePath, lines => EnvFile.Upsert(lines, kvs), ct,
            backup: true, backupFailed: ex => _logger.LogWarning(ex, "Could not write .env.bak"));

        InvalidateCache();
    }

    // ── RabbitMQ publish ──────────────────────────────────────────────────────

    /// <summary>
    /// The synthetic <c>config.changed</c> key published when <c>agent_project_access</c> rows are
    /// written or removed. No peer subscribes to it by name: fleet-memory refreshes its ACL cache
    /// on <em>any</em> config.changed event, and every <see cref="Fleet.Shared.PeerConfigClient"/>
    /// peer filters on its own declared keys and ignores this one.
    /// </summary>
    public const string AclChangedKey = "AGENT_PROJECT_ACCESS";
    internal Task NotifyConsultationTokensAsync(CancellationToken ct) =>
        PublishConfigChangedAsync([ConsultationToken.ChangeKey], ct);

    /// <summary>
    /// Broadcasts <c>config.changed</c> unconditionally so fleet-memory invalidates its ACL cache
    /// immediately.
    ///
    /// This is deliberately NOT <see cref="ReloadAsync"/>: that diffs the .env file and publishes
    /// nothing when the file is unchanged, which is exactly the case for an ACL write. Callers that
    /// used it were relying on a broadcast that never fired, leaving fleet-memory's five-minute
    /// timer as the only path to visibility.
    /// </summary>
    public Task PublishAclChangedAsync(CancellationToken ct = default)
        => TryPublishAclChangedAsync(ct);

    /// <summary>
    /// <see cref="PublishAclChangedAsync"/>, with whether the broadcast went out. False means the
    /// rows are committed and fleet-memory was not told: it keeps the previous access until its own
    /// five-minute refresh, and the caller must say so (<see cref="LiveDelivery"/>).
    /// </summary>
    public Task<bool> TryPublishAclChangedAsync(CancellationToken ct = default)
        => PublishConfigChangedAsync([AclChangedKey], ct);

    /// <summary>Publishes <c>config.changed</c>. Replaced in tests; null means the RabbitMQ channel.</summary>
    internal Func<List<string>, CancellationToken, Task>? Publish { get; init; }

    /// <summary>
    /// Publishes config.changed using a persistent channel (L1). On any error the channel is
    /// torn down and set to null so the next call re-initializes it — failure is always logged
    /// and never thrown.
    /// </summary>
    /// <returns>
    /// False when the event could not be published. True when it was, and when RabbitMQ is not
    /// configured at all, where no peer is listening either.
    /// </returns>
    private async Task<bool> PublishConfigChangedAsync(List<string> changedKeys, CancellationToken ct)
    {
        if (Publish is not null)
        {
            try
            {
                await Publish(changedKeys, ct);
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to publish config.changed event");
                return false;
            }
        }

        if (string.IsNullOrEmpty(_rabbitHost))
        {
            _logger.LogDebug("RabbitMQ not configured — skipping config.changed publish");
            return true;
        }

        await _publishLock.WaitAsync(ct);
        try
        {
            var channel = await EnsurePublishChannelAsync(ct);
            if (channel is null) return false;

            var payload = JsonSerializer.SerializeToUtf8Bytes(new ConfigChangedEvent(changedKeys));
            var props = new BasicProperties { ContentType = "application/json", DeliveryMode = DeliveryModes.Persistent };

            await channel.BasicPublishAsync(
                exchange: _rabbitExchange,
                routingKey: OrchestratorBroker.ConfigChanged,
                mandatory: false,
                basicProperties: props,
                body: payload,
                cancellationToken: ct);

            _logger.LogInformation("config.changed published: {Keys}", string.Join(", ", changedKeys));
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Failed to publish config.changed event — tearing down channel, peers will update on next reload");
            await TearDownPublishChannelAsync();
            return false;
        }
        finally
        {
            _publishLock.Release();
        }
    }

    private async Task<IChannel?> EnsurePublishChannelAsync(CancellationToken ct)
    {
        if (_publishChannel is { IsOpen: true })
            return _publishChannel;

        try
        {
            if (_publishConn is not { IsOpen: true })
            {
                _publishConn = await new ConnectionFactory
                {
                    HostName = _rabbitHost,
                    ClientProvidedName = "fleet-orchestrator-config",
                    AutomaticRecoveryEnabled = true,
                    RequestedHeartbeat = TimeSpan.FromSeconds(30),
                    NetworkRecoveryInterval = TimeSpan.FromSeconds(5),
                }.CreateConnectionAsync(ct);
            }

            _publishChannel = await _publishConn.CreateChannelAsync(cancellationToken: ct);
            await _publishChannel.ExchangeDeclareAsync(
                _rabbitExchange,
                ExchangeType.Topic,
                durable: true,
                autoDelete: false,
                cancellationToken: ct);

            return _publishChannel;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to (re-)initialize RabbitMQ publish channel for config.changed");
            await TearDownPublishChannelAsync();
            return null;
        }
    }

    private async Task TearDownPublishChannelAsync()
    {
        try { if (_publishChannel is not null) await _publishChannel.DisposeAsync(); } catch { /* best effort */ }
        try { if (_publishConn is not null) await _publishConn.DisposeAsync(); } catch { /* best effort */ }
        _publishChannel = null;
        _publishConn = null;
    }
}

// ── DTOs ──────────────────────────────────────────────────────────────────────

public sealed record ConfigValuesResult(
    Dictionary<string, string> Literals,
    Dictionary<string, Dictionary<string, string>> AgentDerived);

public sealed class DenylistedException(string message) : Exception(message);

/// <summary>A key name that is not one plain environment variable name. Nothing was written.</summary>
public sealed class InvalidConfigKeyException(string message) : Exception(message);

// ── Abstraction for testability ───────────────────────────────────────────────

/// <summary>
/// Write-side subset of <see cref="ConfigService"/> used by <see cref="Fleet.Orchestrator.Tools.SetConfigValuesTool"/>.
/// Extracted as an interface so the tool can be unit-tested without a real .env file or RabbitMQ connection.
/// </summary>
public interface IConfigWriter
{
    HashSet<string> GetExistingKeys(IEnumerable<string> keys);
    Task<List<string>> PutValuesAsync(Dictionary<string, string> kvs, CancellationToken ct = default);
}

/// <summary>
/// The one thing <see cref="AgentProjectAccessSync"/> needs from <see cref="ConfigService"/>.
/// Narrow on purpose: it makes "the broadcast fired on this write" something a test can assert
/// rather than something a reviewer has to read for, and the broadcast is what the five-second
/// visibility requirement rests on.
/// </summary>
public interface IAclChangeNotifier
{
    Task PublishAclChangedAsync(CancellationToken ct = default);
}
