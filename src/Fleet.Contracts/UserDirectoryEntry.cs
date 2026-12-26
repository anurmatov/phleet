namespace Fleet.Contracts;

/// <summary>
/// One person in the directory mounted in an agent (#891): the owner, or a member who may talk to
/// that agent. An agent's file holds nobody else.
/// </summary>
public sealed record UserDirectoryEntry(
    string UserId, string DisplayName, string Role, string? Notes = null, long? TelegramUserId = null)
{
    /// <summary>The file's name, beside the skills index in the same read-only mount.</summary>
    public const string FileName = "users.json";
}
