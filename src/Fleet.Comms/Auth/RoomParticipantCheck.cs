using System.Text.Json;
using Fleet.Shared;

namespace Fleet.Comms.Auth;

/// <summary>Whether everyone named may be put in a room (#877).</summary>
public enum RoomParticipants
{
    Allowed,

    /// <summary>A person is unknown, or their access was revoked.</summary>
    MemberUnavailable,

    /// <summary>An agent is unknown, or does not accept chat.</summary>
    AgentUnavailable,

    /// <summary>The question could not be answered. Never a pass.</summary>
    Unanswered,
}

/// <summary>
/// Asks whether people and agents may be put in a room. The orchestrator owns both lists, so every
/// change that adds someone asks it.
/// </summary>
public interface IRoomParticipantCheck
{
    Task<RoomParticipants> CheckAsync(IReadOnlyList<string> memberIds, IReadOnlyList<string> agentNames, CancellationToken ct);
}

/// <summary><see cref="IRoomParticipantCheck"/> over the orchestrator's <see cref="SignIn.RoomParticipantsPath"/>.</summary>
/// <param name="http">Owned by this instance.</param>
public sealed class OrchestratorRoomParticipantCheck(
    HttpClient http, string orchestratorUrl, byte[] key, ILogger<OrchestratorRoomParticipantCheck> logger)
    : IRoomParticipantCheck, IDisposable
{
    private readonly OrchestratorQuestion _question =
        new(http, orchestratorUrl, SignIn.RoomParticipantsPath, key, "room participant check", logger);

    public void Dispose() => _question.Dispose();

    public async Task<RoomParticipants> CheckAsync(
        IReadOnlyList<string> memberIds, IReadOnlyList<string> agentNames, CancellationToken ct)
    {
        using var json = await _question.AskAsync(new { memberIds, agentNames }, ct);
        if (json is null
            || !json.RootElement.TryGetProperty("members", out var members)
            || !json.RootElement.TryGetProperty("agents", out var agents))
            return RoomParticipants.Unanswered;

        if (members.ValueKind != JsonValueKind.True) return RoomParticipants.MemberUnavailable;
        return agents.ValueKind == JsonValueKind.True ? RoomParticipants.Allowed : RoomParticipants.AgentUnavailable;
    }
}
