using System.Collections.Concurrent;
using System.Globalization;

namespace Fleet.Shared;

/// <summary>The orchestrator and refresher share the existing Temporal bridge state mount.</summary>
public static class ProviderCredentialOrder
{
    public const string BridgeStateDirectory = "/var/lib/fleet-temporal-bridge";
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new();

    /// <summary>
    /// Runs <paramref name="operation"/> under the credential's lock. Generations are ordered per
    /// credential: the default (<paramref name="profile"/> null) and each named profile (#817) have
    /// their own sequence.
    /// </summary>
    public static async Task<T> RunAsync<T>(string directory, string provider,
        Func<Func<long>, Task<T>> operation, CancellationToken ct, string? profile = null)
    {
        if (provider is not ("claude" or "codex" or "gemini"))
            throw new ArgumentOutOfRangeException(nameof(provider));
        if (profile is not null && !CredentialProfiles.IsValid(profile))
            throw new ArgumentException("Invalid credential profile.", nameof(profile));
        // Both production writers run in Linux containers. Do not silently run unlocked.
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Provider credential locking requires Linux.");

        var path = Path.Combine(Path.GetFullPath(directory),
            profile is null ? $"provider-{provider}" : $"provider-{provider}.{profile}");
        var gate = Gates.GetOrAdd(path, static _ => new SemaphoreSlim(1));
        await gate.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(directory);
            using var file = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                try { file.Lock(0, 1); break; }
                catch (IOException) { await Task.Delay(50, ct); }
            }
            return await operation(() => NextGeneration(path + ".generation"));
        }
        finally { gate.Release(); }
    }

    private static long NextGeneration(string path)
    {
        long previous = 0;
        try { previous = long.Parse(File.ReadAllText(path), NumberStyles.None, CultureInfo.InvariantCulture); }
        catch (FileNotFoundException) { }
        var next = checked(previous + 1);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, next.ToString(CultureInfo.InvariantCulture));
        File.Move(tmp, path, overwrite: true);
        return next;
    }
}
