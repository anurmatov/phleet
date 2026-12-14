using System.Buffers.Binary;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Endpoints;
using Fleet.Shared;
using Microsoft.EntityFrameworkCore;

namespace Fleet.Orchestrator.Services;

/// <summary>
/// What an agent proposes for a new bound secret (#751): a new <c>.env</c> key and where its value
/// may go. Frozen at mint, normalized by the binding rules; the operator approves exactly this.
/// </summary>
public sealed record SecretIntakeProposal(
    string EnvKeyName, string Kind, IReadOnlyList<string> Hosts, string HeaderName,
    IReadOnlyList<string> KnownHosts, bool AgentAttachable);

/// <summary>The fixed rules of secret intake (docs/secret-placeholders.md, "Secret intake").</summary>
public static class SecretIntakeRules
{
    /// <summary>Every intake key starts with this. Nothing else writes such a key, and the config API never reads one.</summary>
    public const string Prefix = "FLEET_SECRET_INTAKE_";

    public const int MaxValueBytes = 16 * 1024;

    public const string PublicOriginKey = "SecretIntake:PublicOrigin";

    public static bool IsIntakeKey(string? name) =>
        name is not null && name.Trim().StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The configured dashboard origin (<c>https://host[:port]</c>) links point at, or null when it is
    /// not one. Never inferred from a request.
    /// </summary>
    public static string? PublicOrigin(IConfiguration config)
    {
        var raw = config[PublicOriginKey]?.Trim();
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            return null;
        return uri.GetLeftPart(UriPartial.Authority);
    }

    /// <summary>The proposal under the binding rules a binding PUT applies, or the first fault.</summary>
    public static (SecretIntakeProposal? Proposal, string? Fault) Normalize(
        string? envKeyName, string? kind, IEnumerable<string?>? hosts, string? headerName,
        IEnumerable<string?>? knownHosts, bool agentAttachable)
    {
        var key = (envKeyName ?? "").Trim();
        if (key.Length <= Prefix.Length || !key.StartsWith(Prefix, StringComparison.Ordinal)
            || !string.Equals(key, key.ToUpperInvariant(), StringComparison.Ordinal))
            return (null, $"secret_intake_key_invalid: name a new uppercase key starting with {Prefix}");

        var k = (kind ?? "").Trim();
        if (k is not (SecretBindingRules.KindStatic or SecretBindingRules.KindSshKey))
            return (null, $"secret_intake_kind_invalid: use '{SecretBindingRules.KindStatic}' or '{SecretBindingRules.KindSshKey}'");

        var hostList = (hosts ?? []).Select(h => (h ?? "").Trim()).ToArray();
        var header = k == SecretBindingRules.KindSshKey || string.IsNullOrWhiteSpace(headerName)
            ? SecretBindingRules.DefaultHeader : headerName.Trim();
        var lines = SecretBindingEndpoints.NormalizeKnownHosts(knownHosts);
        if (SecretGrantPlanner.DescribeBindingFault(key, k, hostList, header, [], null, lines) is { } fault)
            return (null, fault);
        return (new SecretIntakeProposal(key, k, hostList, header, lines, agentAttachable), null);
    }

    /// <summary>
    /// The value as it is written to <c>.env</c>, or a fault. A static value must read back unchanged
    /// as one unquoted <c>.env</c> line; an SSH key is stored as base64 of its text.
    /// </summary>
    public static (string? Stored, string? Fault) Encode(string kind, string? value)
    {
        if (string.IsNullOrEmpty(value))
            return (null, "secret_intake_value_missing: paste the value");
        if (Encoding.UTF8.GetByteCount(value) > MaxValueBytes)
            return (null, $"secret_intake_value_too_large: at most {MaxValueBytes} bytes");

        if (kind == SecretBindingRules.KindStatic)
            return value.All(c => c is > ' ' and <= '~' and not ('"' or '\'' or '$' or '#' or '\\' or '`'))
                ? (value, null)
                : (null, "secret_intake_value_invalid: a static value is one line of printable ASCII with no spaces, "
                    + "quotes, $, #, backslash or backtick");

        var text = value.ReplaceLineEndings("\n").Trim();
        return IsUnencryptedPrivateKey(text)
            ? (Convert.ToBase64String(Encoding.UTF8.GetBytes(text + "\n")), null)
            : (null, "secret_intake_value_invalid: paste an unencrypted OpenSSH or PEM private key");
    }

    /// <summary>
    /// A private key <c>ssh-add</c> can load without a passphrase: an OpenSSH key with no cipher and
    /// no KDF, read field by field, or a PEM RSA or EC (P-256, P-384, P-521) key that .NET imports.
    /// Exactly one key and nothing else.
    /// </summary>
    internal static bool IsUnencryptedPrivateKey(string text)
    {
        if (!PemEncoding.TryFind(text, out var fields) || fields.Location.Start.Value != 0 || fields.Location.End.Value != text.Length)
            return false;
        var label = text[fields.Label];
        if (label == "OPENSSH PRIVATE KEY")
            return IsOpenSshKey(Convert.FromBase64String(text[fields.Base64Data]));
        if (label is not ("PRIVATE KEY" or "RSA PRIVATE KEY" or "EC PRIVATE KEY"))
            return false;

        try
        {
            using var rsa = RSA.Create();
            rsa.ImportFromPem(text);
            return rsa.KeySize >= 1024;
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException) { }
        try
        {
            using var ec = ECDsa.Create();
            ec.ImportFromPem(text);
            return ec.ExportParameters(false).Curve.Oid.Value is "1.2.840.10045.3.1.7" or "1.3.132.0.34" or "1.3.132.0.35";
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException) { return false; }
    }

    // PROTOCOL.key in OpenSSH: magic, cipher, KDF, KDF options, key count, public key, then the
    // private section (two equal check words, the key, a comment, padding 1, 2, 3… to 8 bytes).
    private static bool IsOpenSshKey(byte[] blob)
    {
        try
        {
            var magic = "openssh-key-v1\0"u8;
            if (blob.Length < magic.Length || !blob.AsSpan(0, magic.Length).SequenceEqual(magic))
                return false;
            var outer = new SshReader(blob, magic.Length);
            if (outer.Text() != "none" || outer.Text() != "none" || outer.Bytes().Length != 0 || outer.UInt32() != 1)
                return false;
            var publicKey = new SshReader(outer.Bytes(), 0);
            var section = outer.Bytes();
            if (!outer.AtEnd || section.Length % 8 != 0)
                return false;

            var key = new SshReader(section, 0);
            if (key.UInt32() != key.UInt32())
                return false;
            var type = key.Text();
            if (type != publicKey.Text())
                return false;
            // The outer public key must be the private section's own: OpenSSH refuses a key whose two
            // copies disagree.
            switch (type)
            {
                case "ssh-ed25519":
                    var pub = key.Bytes();
                    var secret = key.Bytes();
                    if (pub.Length != 32 || secret.Length != 64 || !secret.AsSpan(32).SequenceEqual(pub)
                        || !publicKey.Bytes().AsSpan().SequenceEqual(pub))
                        return false;
                    break;
                case "ssh-rsa":
                    var n = key.Bytes();
                    var e = key.Bytes();
                    for (var i = 0; i < 4; i++) // d, iqmp, p, q
                        if (key.Bytes().Length == 0) return false;
                    // The public key lists e before n.
                    if (n.Length == 0 || e.Length == 0
                        || !publicKey.Bytes().AsSpan().SequenceEqual(e) || !publicKey.Bytes().AsSpan().SequenceEqual(n))
                        return false;
                    break;
                case "ecdsa-sha2-nistp256" or "ecdsa-sha2-nistp384" or "ecdsa-sha2-nistp521":
                    var curve = key.Text();
                    var q = key.Bytes();
                    if (curve != type["ecdsa-sha2-".Length..] || q.Length == 0 || key.Bytes().Length == 0
                        || publicKey.Text() != curve || !publicKey.Bytes().AsSpan().SequenceEqual(q))
                        return false;
                    break;
                default:
                    return false;
            }
            if (!publicKey.AtEnd)
                return false;
            key.Bytes(); // comment
            var padding = key.Rest();
            for (var i = 0; i < padding.Length; i++)
                if (padding[i] != i + 1) return false;
            return padding.Length < 8;
        }
        catch (FormatException) { return false; }
    }

    private sealed class SshReader(byte[] data, int start)
    {
        private int _at = start;
        public bool AtEnd => _at == data.Length;

        public uint UInt32()
        {
            if (data.Length - _at < 4) throw new FormatException();
            var value = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(_at));
            _at += 4;
            return value;
        }

        public byte[] Bytes()
        {
            var length = UInt32();
            if (length > data.Length - _at) throw new FormatException();
            var value = data.AsSpan(_at, (int)length).ToArray();
            _at += (int)length;
            return value;
        }

        public string Text() => Encoding.ASCII.GetString(Bytes());

        public byte[] Rest()
        {
            var value = data.AsSpan(_at).ToArray();
            _at = data.Length;
            return value;
        }
    }
}

/// <summary>
/// Pending intake links, in memory only: a restart clears them. A link is 32 random bytes; only its
/// SHA-256 is kept, compared in fixed time. It redeems once, within ten minutes on the monotonic
/// clock. At most <see cref="Capacity"/> records exist; minting beyond that is refused.
/// </summary>
public sealed class SecretIntakeStore(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    public const int Capacity = 32;

    public enum IntakeState { Pending, Claimed, Completed, Failed }

    public sealed class Record
    {
        public required string RequestId { get; init; }
        public required string Issuer { get; init; }
        public required SecretIntakeProposal Proposal { get; init; }
        public required byte[] Digest { get; init; }
        public required long ExpiresAt { get; init; }
        public required DateTimeOffset ExpiresAtUtc { get; init; }
        public IntakeState State { get; set; }
        public byte[]? CodeDigest { get; set; }
        public long CodeExpiresAt { get; set; }
        public bool CodeSendReserved { get; set; }
        public int FailedCodes { get; set; }
    }

    private readonly Lock _gate = new();
    private readonly List<Record> _records = [];

    /// <summary>A new link, or null when <see cref="Capacity"/> records are held.</summary>
    public (string RequestId, string Token, DateTimeOffset ExpiresAt)? Mint(string issuer, SecretIntakeProposal proposal)
    {
        var token = Base64Url(RandomNumberGenerator.GetBytes(32));
        var record = new Record
        {
            RequestId = Base64Url(RandomNumberGenerator.GetBytes(16)),
            Issuer = issuer,
            Proposal = proposal,
            Digest = SHA256.HashData(Encoding.ASCII.GetBytes(token)),
            ExpiresAt = time.GetTimestamp() + (long)(Lifetime.TotalSeconds * time.TimestampFrequency),
            ExpiresAtUtc = time.GetUtcNow() + Lifetime,
        };
        lock (_gate)
        {
            Purge();
            if (_records.Count >= Capacity)
                return null;
            _records.Add(record);
        }
        return (record.RequestId, token, record.ExpiresAtUtc);
    }

    /// <summary>The pending, unexpired record a token names, or null. Nothing changes.</summary>
    public Record? FindPending(string? token)
    {
        lock (_gate) return Find(token);
    }

    /// <summary>Takes the record a token names out of pending, once: the caller that gets it is the only one.</summary>
    public Record? TryClaim(string? token)
    {
        lock (_gate)
        {
            if (Find(token) is not { } record)
                return null;
            record.State = IntakeState.Claimed;
            return record;
        }
    }

    public void Finish(Record record, bool succeeded)
    {
        lock (_gate) record.State = succeeded ? IntakeState.Completed : IntakeState.Failed;
    }

    /// <summary><c>pending</c>, <c>completed</c>, <c>failed</c> or <c>expired</c>; null for an unknown id and for another issuer's.</summary>
    public string? StatusOf(string issuer, string? requestId)
    {
        lock (_gate)
        {
            Purge();
            var record = _records.FirstOrDefault(r =>
                string.Equals(r.RequestId, requestId, StringComparison.Ordinal) && string.Equals(r.Issuer, issuer, StringComparison.Ordinal));
            return record?.State switch
            {
                null => null,
                IntakeState.Completed => "completed",
                IntakeState.Failed => "failed",
                IntakeState.Pending when time.GetTimestamp() >= record.ExpiresAt => "expired",
                _ => "pending",
            };
        }
    }

    // ── Telegram confirmation codes (#758) ───────────────────────────────────

    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(3);
    public static readonly TimeSpan SendWindow = TimeSpan.FromMinutes(10);
    public const int MaxSendsPerWindow = 5;
    public const int MaxFailedCodes = 5;

    // Keys the code digests; never leaves this process, and a restart forgets every code with it.
    private readonly byte[] _codeKey = RandomNumberGenerator.GetBytes(32);
    private readonly List<long> _sends = [];

    /// <summary>
    /// Reserves the one send a link gets, charged against <see cref="MaxSendsPerWindow"/> before any
    /// I/O, failed sends included. 404 for an unknown, used or expired link; 429 when this link already
    /// had its send or the window is full; 0 with the record otherwise.
    /// </summary>
    public (Record? Record, int Refusal) ReserveSend(string? token)
    {
        lock (_gate)
        {
            if (Find(token) is not { } record)
                return (null, StatusCodes.Status404NotFound);
            var now = time.GetTimestamp();
            _sends.RemoveAll(at => now - at >= Ticks(SendWindow));
            if (record.CodeSendReserved || _sends.Count >= MaxSendsPerWindow)
                return (null, StatusCodes.Status429TooManyRequests);
            record.CodeSendReserved = true;
            _sends.Add(now);
            return (record, 0);
        }
    }

    /// <summary>Makes <paramref name="code"/> the link's code, after Telegram confirmed it was sent.</summary>
    public void ActivateCode(Record record, string code)
    {
        lock (_gate)
        {
            record.CodeDigest = CodeDigest(record, code);
            record.CodeExpiresAt = Math.Min(time.GetTimestamp() + Ticks(CodeLifetime), record.ExpiresAt);
        }
    }

    /// <summary>
    /// The pending record a token names when <paramref name="code"/> is its active code, and with
    /// <paramref name="claim"/> takes it out of pending in the same step. 404 for an unknown, used or
    /// expired link; 403 for a missing, wrong, expired or locked code. A wrong code counts toward
    /// <see cref="MaxFailedCodes"/>, shared by every route; the last locks the code, not the link.
    /// </summary>
    public (Record? Record, int Refusal) CheckCode(string? token, string? code, bool claim)
    {
        lock (_gate)
        {
            if (Find(token) is not { } record)
                return (null, StatusCodes.Status404NotFound);
            if (record.CodeDigest is null || record.FailedCodes >= MaxFailedCodes
                || time.GetTimestamp() >= record.CodeExpiresAt || string.IsNullOrEmpty(code))
                return (null, StatusCodes.Status403Forbidden);
            if (!CryptographicOperations.FixedTimeEquals(record.CodeDigest, CodeDigest(record, code)))
            {
                record.FailedCodes++;
                return (null, StatusCodes.Status403Forbidden);
            }
            if (claim)
                record.State = IntakeState.Claimed;
            return (record, 0);
        }
    }

    private byte[] CodeDigest(Record record, string code) =>
        HMACSHA256.HashData(_codeKey, Encoding.UTF8.GetBytes($"{record.RequestId}:{code}"));

    private long Ticks(TimeSpan span) => (long)(span.TotalSeconds * time.TimestampFrequency);

    private Record? Find(string? token)
    {
        if (token is not { Length: 43 })
            return null;
        var digest = SHA256.HashData(Encoding.ASCII.GetBytes(token));
        var now = time.GetTimestamp();
        Record? found = null;
        foreach (var record in _records)
        {
            // Every record is compared, matching or not.
            if (CryptographicOperations.FixedTimeEquals(record.Digest, digest)
                && record.State == IntakeState.Pending && now < record.ExpiresAt)
                found = record;
        }
        return found;
    }

    // A record stays one more lifetime after it expires, so its issuer can read how it ended.
    private void Purge()
    {
        var cutoff = time.GetTimestamp() - (long)(Lifetime.TotalSeconds * time.TimestampFrequency);
        _records.RemoveAll(r => r.ExpiresAt <= cutoff && r.State != IntakeState.Claimed);
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>How a redemption ended. <see cref="Status"/> is the HTTP status the endpoint returns.</summary>
public sealed record SecretIntakeRedemption(int Status, string? Error = null, string? EnvKeyName = null,
    bool BindingSaved = false, bool ValueSaved = false);

/// <summary>
/// Mints intake links for agents and redeems them for the signed-in owner. The value is written
/// create-only: the binding first, then the value, then the forwarder state, each after the last
/// committed. Nothing here logs or returns a value.
/// </summary>
public sealed class SecretIntakeService(
    SecretIntakeStore store, IServiceScopeFactory scopes, IConfiguration config,
    SecretProxyStateWriter state, ISecretIntakeCodeSender sender, ILogger<SecretIntakeService> logger)
{
    /// <summary>Called at <c>before-binding-insert</c> and <c>after-binding-commit</c>. Tests pause there.</summary>
    internal Func<string, Task>? PauseForTests { get; set; }

    private string EnvPath => ProvisioningOptions.From(config).EnvFilePath;

    /// <summary>A link for <paramref name="issuer"/>, or the fault that refused it.</summary>
    public async Task<(string? RequestId, string? Url, DateTimeOffset ExpiresAt, string? Fault)> MintAsync(
        string issuer, SecretIntakeProposal proposal, CancellationToken ct)
    {
        if (SecretIntakeRules.PublicOrigin(config) is not { } origin)
            return (null, null, default, $"secret_intake_unavailable: {SecretIntakeRules.PublicOriginKey} is not an https origin");

        string? collision;
        try { collision = await DescribeCollisionAsync(proposal.EnvKeyName, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Secret intake collision check failed ({Error})", ex.GetType().Name);
            return (null, null, default, "secret_intake_check_failed: .env or the database could not be read; nothing was created");
        }
        if (collision is not null)
            return (null, null, default, collision);

        if (store.Mint(issuer, proposal) is not { } minted)
            return (null, null, default, $"secret_intake_full: {SecretIntakeStore.Capacity} intake links are open; try again later");
        return (minted.RequestId, $"{origin}/secret-intake#intake={minted.Token}", minted.ExpiresAt, null);
    }

    /// <summary>
    /// Redeems a link with the owner's value. 404 for an unknown, used or expired link; 400 for a
    /// value the binding cannot take; 409 for a key that exists in any letter case; 503 when it could
    /// not be checked or a write failed after the link was claimed.
    /// </summary>
    /// <param name="byCode">
    /// Redeemed with the link's Telegram code instead of the owner's session (#758): the code is
    /// checked first, and again in the same step that claims the link.
    /// </param>
    public async Task<SecretIntakeRedemption> RedeemAsync(
        string? token, string? value, CancellationToken ct, bool byCode = false, string? code = null)
    {
        if (byCode && store.CheckCode(token, code, claim: false).Refusal is var refusal and not 0)
            return new(refusal, refusal == StatusCodes.Status404NotFound ? "secret_intake_not_found" : "secret_intake_code_invalid");
        if (store.FindPending(token) is not { } pending)
            return new(StatusCodes.Status404NotFound, "secret_intake_not_found");
        var proposal = pending.Proposal;
        var (stored, valueFault) = SecretIntakeRules.Encode(proposal.Kind, value);
        if (stored is null)
            return new(StatusCodes.Status400BadRequest, valueFault);

        IDisposable held;
        try { held = await EnvFile.LockAsync(ct); }
        catch (TimeoutException) { return new(StatusCodes.Status503ServiceUnavailable, "secret_intake_busy"); }

        using (held)
        {
            try
            {
                if (await DescribeCollisionAsync(proposal.EnvKeyName, ct) is { } collision)
                    return new(StatusCodes.Status409Conflict, collision);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Secret intake collision check failed ({Error})", ex.GetType().Name);
                return new(StatusCodes.Status503ServiceUnavailable, "secret_intake_check_failed");
            }

            var (claimed, claimRefusal) = byCode ? store.CheckCode(token, code, claim: true) : (store.TryClaim(token), StatusCodes.Status404NotFound);
            if (claimed is null)
                return new(claimRefusal, claimRefusal == StatusCodes.Status404NotFound ? "secret_intake_not_found" : "secret_intake_code_invalid");

            // Claimed: from here a failure is terminal, and the request's own cancellation no longer applies.
            var bindingSaved = false;
            var valueSaved = false;
            try
            {
                await Pause("before-binding-insert");
                using (var scope = scopes.CreateScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
                    db.SecretBindings.Add(new SecretBinding
                    {
                        EnvKeyName = proposal.EnvKeyName,
                        Kind = proposal.Kind,
                        Hosts = string.Join(",", proposal.Hosts),
                        HeaderName = proposal.HeaderName,
                        SshKnownHosts = proposal.Kind == SecretBindingRules.KindSshKey ? string.Join('\n', proposal.KnownHosts) : null,
                        AgentAttachable = proposal.AgentAttachable,
                    });
                    // Inserted, never upserted: the collision check above ran under the same lock.
                    try { await db.SaveChangesAsync(CancellationToken.None); }
                    catch (SecretStatePublicationException) { bindingSaved = true; throw; } // committed, not published
                    bindingSaved = true;
                }
                await Pause("after-binding-commit");

                await EnvFile.EditWhileLockedAsync(EnvPath,
                    lines => EnvFile.Upsert(lines, new Dictionary<string, string> { [proposal.EnvKeyName] = stored }),
                    CancellationToken.None, ownerOnly: true);
                valueSaved = true;

                if (await state.WriteAsync(CancellationToken.None) is { } fault)
                    throw new SecretStatePublicationException(fault);

                store.Finish(claimed, succeeded: true);
                return new(StatusCodes.Status201Created, EnvKeyName: proposal.EnvKeyName, BindingSaved: true, ValueSaved: true);
            }
            catch (Exception ex)
            {
                store.Finish(claimed, succeeded: false);
                logger.LogError("Secret intake for {Key} failed after it was claimed ({Error}); binding saved: {Binding}, value saved: {Value}",
                    proposal.EnvKeyName, ex.GetType().Name, bindingSaved, valueSaved);
                return new(StatusCodes.Status503ServiceUnavailable,
                    ex is SecretStatePublicationException p ? p.Fault : "secret_intake_write_failed",
                    proposal.EnvKeyName, bindingSaved, valueSaved);
            }
        }
    }

    /// <summary>
    /// Sends the link's six-digit code to the owner's Telegram (#758): once per link, within the send
    /// cap, and active only once Telegram confirms. 204, or 403 disabled, 404 unknown link, 429 cap,
    /// 503 for unusable settings or a failed send.
    /// </summary>
    public async Task<int> RequestCodeAsync(string? token, bool authRequired, CancellationToken ct)
    {
        var (enabled, telegram) = SecretIntakeTelegram.Read(config, authRequired);
        if (!enabled) return StatusCodes.Status403Forbidden;
        if (telegram is null) return StatusCodes.Status503ServiceUnavailable;

        var (record, refusal) = store.ReserveSend(token);
        if (record is null) return refusal;

        var code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
        bool sent;
        try { sent = await sender.SendAsync(telegram, CodeMessage(record, code), ct); }
        catch (Exception ex)
        {
            logger.LogWarning("Secret intake code for {Key} was not sent ({Error})", record.Proposal.EnvKeyName, ex.GetType().Name);
            sent = false;
        }
        if (!sent) return StatusCodes.Status503ServiceUnavailable;
        store.ActivateCode(record, code);
        return StatusCodes.Status204NoContent;
    }

    /// <summary>Plain text, no link: the code, the exact key and every destination.</summary>
    internal static string CodeMessage(SecretIntakeStore.Record record, string code)
    {
        var p = record.Proposal;
        var lines = new List<string>
        {
            $"Secret intake code: {code}",
            "",
            $"Key: {p.EnvKeyName}",
            $"Kind: {p.Kind}",
            $"{(p.Kind == SecretBindingRules.KindSshKey ? "SSH logins" : "Sent only to")}: {string.Join(", ", p.Hosts)}",
        };
        if (p.Kind != SecretBindingRules.KindSshKey) lines.Add($"Header: {p.HeaderName}");
        lines.Add($"Agents may attach it: {(p.AgentAttachable ? "yes" : "no")}");
        lines.Add($"Requested by: {record.Issuer}");
        lines.Add("");
        lines.Add("Check every destination yourself. Enter this code only on your own dashboard's secret intake page, never in chat. "
            + "It expires in 3 minutes.");
        return string.Join('\n', lines);
    }

    private Task Pause(string stage) => PauseForTests?.Invoke(stage) ?? Task.CompletedTask;

    /// <summary>
    /// Why <paramref name="key"/> cannot be created, or null. Any letter case counts: a key in
    /// <c>.env</c> (even blank), a binding or an Env Ref. A file or database that cannot be read throws.
    /// </summary>
    internal async Task<string?> DescribeCollisionAsync(string key, CancellationToken ct)
    {
        if (EnvFile.ReadOrThrow(EnvPath).Keys.Any(k => k.Equals(key, StringComparison.OrdinalIgnoreCase)))
            return "secret_intake_key_exists: .env already has this key in some letter case";

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var bound = await db.SecretBindings.AsNoTracking().Select(b => b.EnvKeyName).ToListAsync(ct);
        if (bound.Any(k => k.Equals(key, StringComparison.OrdinalIgnoreCase)))
            return "secret_intake_key_exists: a secret binding already uses this key in some letter case";
        var referenced = await db.AgentEnvRefs.AsNoTracking().Select(r => r.EnvKeyName).Distinct().ToListAsync(ct);
        if (referenced.Any(k => k.Equals(key, StringComparison.OrdinalIgnoreCase)))
            return "secret_intake_key_exists: an agent already references this key in some letter case";
        return null;
    }
}

/// <summary>
/// The Telegram confirmation settings (#758), read only from one orchestrator-only file,
/// <c>secret-intake/telegram.env</c> under the fleet base directory, and never from configuration:
/// Compose hands the shared <c>.env</c> (which agents can reach through the config tools) to the
/// orchestrator as environment, so no environment variable or setting can enable, re-key or redirect it.
/// </summary>
public sealed record SecretIntakeTelegram(string BotToken, long UserId)
{
    public const string Directory = "secret-intake";
    public const string FileName = "telegram.env";

    /// <summary>The settings file, or null without a fleet base directory.</summary>
    public static string? PathFrom(IConfiguration config) =>
        ProvisioningOptions.From(config).BaseDir is { Length: > 0 } baseDir ? Path.Combine(baseDir, Directory, FileName) : null;

    /// <summary>
    /// Whether confirmation is switched on (the file says <c>ENABLED=true</c>), and its settings when
    /// they are usable. Enabled with null settings means it cannot work: dashboard auth or the public
    /// origin is missing, <c>BOT_TOKEN</c> or <c>USER_ID</c> is missing or invalid, or the file is a link,
    /// is readable by anyone but its owner, or cannot be read.
    /// </summary>
    public static (bool Enabled, SecretIntakeTelegram? Settings) Read(IConfiguration config, bool authRequired)
    {
        if (PathFrom(config) is not { } path || !File.Exists(path))
            return (false, null);

        Dictionary<string, string> values;
        try
        {
            const UnixFileMode Others = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
            var trusted = new FileInfo(path).LinkTarget is null
                && (OperatingSystem.IsWindows() || (File.GetUnixFileMode(path) & Others) == 0);
            values = EnvFile.ReadOrThrow(path);
            if (!string.Equals(values.GetValueOrDefault("ENABLED")?.Trim(), "true", StringComparison.OrdinalIgnoreCase))
                return (false, null);
            if (!trusted)
                return (true, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (true, null); }

        var token = values.GetValueOrDefault("BOT_TOKEN")?.Trim();
        long user = 0;
        var usable = authRequired && SecretIntakeRules.PublicOrigin(config) is not null && !string.IsNullOrEmpty(token)
            && long.TryParse(values.GetValueOrDefault("USER_ID")?.Trim(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out user)
            && user > 0;
        return (true, usable ? new SecretIntakeTelegram(token!, user) : null);
    }

    public override string ToString() => "SecretIntakeTelegram";
}

/// <summary>Sends one confirmation message to the owner's Telegram. Tests substitute it.</summary>
public interface ISecretIntakeCodeSender
{
    /// <summary>True only when Telegram answered that the message was sent.</summary>
    Task<bool> SendAsync(SecretIntakeTelegram to, string text, CancellationToken ct);
}

/// <summary>
/// Telegram's <c>sendMessage</c>, called directly: a short timeout, no redirect, no retry and no HTTP
/// logging, because the URL carries the bot token. Nothing about the call is logged but its outcome.
/// </summary>
public sealed class TelegramIntakeCodeSender(IHttpClientFactory clients) : ISecretIntakeCodeSender
{
    public const string ClientName = "secret-intake-telegram";

    /// <summary>
    /// The client every send uses. No logging handler, no redirect, and no diagnostics: without an
    /// <c>ActivityHeadersPropagator</c> the handler starts no <c>System.Net.Http</c> request activity, so
    /// the URL, which carries the bot token, never reaches a trace.
    /// </summary>
    public static IServiceCollection AddTo(IServiceCollection services)
    {
        services.AddHttpClient(ClientName, c => c.Timeout = TimeSpan.FromSeconds(10))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseCookies = false, ActivityHeadersPropagator = null,
            })
            .RemoveAllLoggers();
        return services.AddSingleton<ISecretIntakeCodeSender, TelegramIntakeCodeSender>();
    }

    public async Task<bool> SendAsync(SecretIntakeTelegram to, string text, CancellationToken ct)
    {
        using var response = await clients.CreateClient(ClientName).PostAsJsonAsync(
            $"https://api.telegram.org/bot{to.BotToken}/sendMessage",
            new { chat_id = to.UserId, text, link_preview_options = new { is_disabled = true } }, ct);
        if (!response.IsSuccessStatusCode)
            return false;
        using var body = await System.Text.Json.JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        return body.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == System.Text.Json.JsonValueKind.True;
    }
}
