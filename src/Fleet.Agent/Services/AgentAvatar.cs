using Fleet.Shared;

namespace Fleet.Agent.Services;

/// <summary>
/// This agent's own avatar file (#899), from the read-only skills mount. Checked dynamically on
/// each prompt assembly so uploads, format changes and deletes take effect without restarting the
/// agent.
/// </summary>
public sealed class AgentAvatar
{
    internal const string MountDirectory = "/app/skills";
    private readonly string _directory;

    public AgentAvatar() : this(MountDirectory) { }

    internal AgentAvatar(string directory) => _directory = directory;

    /// <summary>
    /// Single-line prompt hint for the mounted avatar file, or null when no avatar file exists.
    /// </summary>
    internal string? PromptHint()
    {
        foreach (var fileName in Avatars.FileNames)
        {
            if (File.Exists(Path.Combine(_directory, fileName)))
                return $"Your avatar image is at {MountDirectory}/{fileName}.";
        }
        return null;
    }
}
