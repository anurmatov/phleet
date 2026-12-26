using Fleet.Shared;

namespace Fleet.Agent.Services;

/// <summary>
/// This agent's own avatar file (#899), from the read-only skills mount. Checked dynamically on
/// each turn so uploads, format switches and deletes reach warm sessions without restarting the
/// agent, with zero prompt overhead when absent or unchanged.
/// </summary>
public sealed class AgentAvatar
{
    internal const string MountDirectory = "/app/skills";
    internal const string RemovedNotice = "Your avatar image was removed.";

    private readonly string _directory;
    private readonly object _gate = new();
    private string? _delivered;

    public AgentAvatar() : this(MountDirectory) { }

    internal AgentAvatar(string directory) => _directory = directory;

    /// <summary>
    /// Returns a single-line notice when the avatar first appears, switches format, or is deleted
    /// since the last delivered turn; returns null when absent or unchanged.
    /// </summary>
    internal (string? Notice, string? Snapshot) Prepare()
    {
        var current = CurrentFileName();
        lock (_gate)
        {
            if (string.Equals(current, _delivered, StringComparison.Ordinal))
                return (null, current);

            var notice = current is not null
                ? $"Your avatar image is at {MountDirectory}/{current}."
                : RemovedNotice;
            return (notice, current);
        }
    }

    internal void Delivered(string? snapshot)
    {
        lock (_gate) _delivered = snapshot;
    }

    private string? CurrentFileName()
    {
        foreach (var fileName in Avatars.FileNames)
        {
            if (File.Exists(Path.Combine(_directory, fileName)))
                return fileName;
        }
        return null;
    }
}
