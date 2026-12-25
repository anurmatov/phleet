using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Fleet.Shared.Push;

namespace Fleet.PushRelay;

/// <summary>
/// Bounded, stateless in-memory rate limiter for source IPs (IPv4, IPv4-mapped IPv6 -> IPv4,
/// native IPv6 /64) and canonicalized device-token SHA-256 digests.
/// </summary>
public sealed class PushRelayRateLimiter
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, TokenBucket> _ipBuckets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TokenBucket> _deviceBuckets = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;
    private readonly int _ipPerMinute;
    private readonly int _ipBurst;
    private readonly int _devicePerMinute;
    private readonly int _maxPartitions;

    private sealed class TokenBucket
    {
        public double Tokens;
        public DateTimeOffset UpdatedAt;
        public DateTimeOffset LastSeenAt;
    }

    public PushRelayRateLimiter(PushRelayOptions options, TimeProvider time)
    {
        _time = time;
        _ipPerMinute = options.EffectiveIpRequestsPerMinute;
        _ipBurst = options.EffectiveIpBurst;
        _devicePerMinute = options.EffectiveDeviceRequestsPerMinute;
        _maxPartitions = options.EffectiveMaxPartitions;
    }

    /// <summary>
    /// Normalizes a remote address into its rate-limit key: IPv4-mapped IPv6 addresses are mapped
    /// back to IPv4 first, native IPv6 addresses are bucketed by /64 prefix.
    /// </summary>
    public static string NormalizeIpKey(IPAddress? address)
    {
        if (address is null) return "unknown";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();

        if (address.AddressFamily == AddressFamily.InterNetwork)
            return "v4:" + address;

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            Span<byte> bytes = stackalloc byte[16];
            if (address.TryWriteBytes(bytes, out var written) && written == 16)
            {
                bytes[8..].Clear();
                return "v6:" + new IPAddress(bytes) + "/64";
            }
        }

        return "other:" + address;
    }

    /// <summary>Hashes the canonical lowercase hex device token so mixed-case spellings share one budget.</summary>
    public static string DeviceKey(string deviceToken)
    {
        var canonical = ApnsClient.NormalizeDeviceToken(deviceToken);
        return "dev:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(canonical)));
    }

    public bool TryAcquireIp(IPAddress? remoteIp, out int retryAfterSeconds) =>
        TryAcquire(_ipBuckets, NormalizeIpKey(remoteIp), _ipPerMinute, _ipBurst, out retryAfterSeconds);

    public bool TryAcquireDevice(string deviceToken, out int retryAfterSeconds) =>
        TryAcquire(_deviceBuckets, DeviceKey(deviceToken), _devicePerMinute, _devicePerMinute, out retryAfterSeconds);

    internal int IpPartitionCount { get { lock (_gate) return _ipBuckets.Count; } }
    internal int DevicePartitionCount { get { lock (_gate) return _deviceBuckets.Count; } }

    private bool TryAcquire(
        Dictionary<string, TokenBucket> table, string key, int ratePerMinute, int capacity, out int retryAfterSeconds)
    {
        var now = _time.GetUtcNow();
        var ratePerSecond = ratePerMinute / 60.0;

        lock (_gate)
        {
            if (!table.TryGetValue(key, out var bucket))
            {
                if (table.Count >= _maxPartitions)
                    SweepExpired(table, now);

                // All partitions still live: fail closed instead of allocating unbounded memory.
                if (table.Count >= _maxPartitions)
                {
                    retryAfterSeconds = 60;
                    return false;
                }

                bucket = new TokenBucket
                {
                    Tokens = capacity,
                    UpdatedAt = now,
                    LastSeenAt = now,
                };
                table[key] = bucket;
            }

            var elapsed = (now - bucket.UpdatedAt).TotalSeconds;
            if (elapsed > 0)
            {
                bucket.Tokens = Math.Min(capacity, bucket.Tokens + elapsed * ratePerSecond);
                bucket.UpdatedAt = now;
            }
            bucket.LastSeenAt = now;

            if (bucket.Tokens >= 1.0)
            {
                bucket.Tokens -= 1.0;
                retryAfterSeconds = 0;
                return true;
            }

            var neededSeconds = (1.0 - bucket.Tokens) / ratePerSecond;
            retryAfterSeconds = Math.Clamp((int)Math.Ceiling(neededSeconds), 1, 60);
            return false;
        }
    }

    private static void SweepExpired(Dictionary<string, TokenBucket> table, DateTimeOffset now)
    {
        List<string>? expired = null;
        foreach (var (key, bucket) in table)
        {
            if (now - bucket.LastSeenAt >= Window)
            {
                expired ??= [];
                expired.Add(key);
            }
        }
        if (expired is null) return;
        foreach (var key in expired) table.Remove(key);
    }
}
