using System.Security.Cryptography;
using System.Text;

namespace Fleet.Orchestrator.Auth;

/// <summary>
/// Short-lived, strictly single-use, in-memory codes for handing a local CLI session
/// (<c>phleet init</c> / <c>phleet open</c>) to a browser without ever putting the
/// permanent orchestrator token in a URL.
/// </summary>
/// <remarks>
/// Domain-separated from app enrollment codes (<see cref="AuthService.IssueEnrollmentCodeAsync"/>):
/// no recovery window, 2-minute absolute lifetime on <see cref="MonotonicClock"/>, bounded capacity,
/// stored only as SHA-256 digests, and cleared automatically on process restart.
/// </remarks>
public sealed class BrowserSignInCodeStore(MonotonicClock clock, ILogger<BrowserSignInCodeStore> logger)
{
    public static readonly TimeSpan CodeTtl = TimeSpan.FromMinutes(2);
    public const int MaxActiveCodes = 16;

    private sealed record Entry(byte[] Digest, string PrincipalId, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt);

    private readonly object _gate = new();
    private readonly List<Entry> _entries = [];

    public (string Code, int ExpiresInSeconds) Issue(string principalId)
    {
        var rawBytes = RandomNumberGenerator.GetBytes(32);
        var code = Convert.ToBase64String(rawBytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(code));
        var now = clock.GetUtcNow();
        var expiresAt = now + CodeTtl;

        lock (_gate)
        {
            PruneExpiredLocked(now);
            while (_entries.Count >= MaxActiveCodes)
                _entries.RemoveAt(0);
            _entries.Add(new Entry(digest, principalId, now, expiresAt));
        }

        logger.LogInformation("Browser one-time sign-in code issued");
        return (code, (int)CodeTtl.TotalSeconds);
    }

    public bool TryConsume(string? presentedCode, out string principalId)
    {
        principalId = "";
        if (string.IsNullOrWhiteSpace(presentedCode))
            return false;

        var trimmed = presentedCode.Trim();
        if (trimmed.Length < 16 || trimmed.Length > 128)
            return false;

        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(trimmed));
        var now = clock.GetUtcNow();

        lock (_gate)
        {
            PruneExpiredLocked(now);
            var matchedIndex = -1;
            for (var i = 0; i < _entries.Count; i++)
            {
                if (CryptographicOperations.FixedTimeEquals(_entries[i].Digest, digest))
                    matchedIndex = i;
            }

            if (matchedIndex < 0)
                return false;

            var entry = _entries[matchedIndex];
            _entries.RemoveAt(matchedIndex);
            if (now >= entry.ExpiresAt)
                return false;

            principalId = entry.PrincipalId;
            return true;
        }
    }

    public void RevokeForPrincipal(string principalId)
    {
        lock (_gate)
            _entries.RemoveAll(e => string.Equals(e.PrincipalId, principalId, StringComparison.Ordinal));
    }

    private void PruneExpiredLocked(DateTimeOffset now) =>
        _entries.RemoveAll(e => now >= e.ExpiresAt);
}
