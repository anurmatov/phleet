namespace Fleet.Orchestrator.Data;

/// <summary>The picture of a person or an agent (#878). At most one each.</summary>
public sealed class Avatar
{
    /// <summary><see cref="Fleet.Shared.Avatars.User"/> or <see cref="Fleet.Shared.Avatars.Agent"/>.</summary>
    public required string OwnerKind { get; init; }

    /// <summary>A user id, or an agent's name.</summary>
    public required string OwnerId { get; init; }

    /// <summary>Read from the bytes, never from what the upload said.</summary>
    public required string ContentType { get; set; }

    /// <summary>Of <see cref="Data"/>, in lower-case hex.</summary>
    public required string Sha256 { get; set; }

    public required byte[] Data { get; set; }
    public DateTime UpdatedAt { get; set; }
}
