using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Fleet.Protocol;

/// <summary>
/// The versioned envelope (D4).
///
/// <para><see cref="Seq"/> is monotonic per conversation, assigned synchronously at publish,
/// starting at 1. It is a gap-detection aid, NOT a durability or delivery guarantee — no store
/// exists in this phase and a dropped event leaves a permanent gap (Constraint 14).</para>
///
/// <para><see cref="EventId"/> is unique per emitted event. A redelivered event keeps its
/// <see cref="EventId"/> and increments <c>identity.attempt</c>; receivers dedupe on
/// <see cref="EventId"/>.</para>
///
/// <para>Unknown <see cref="Kind"/> values and unknown payload fields MUST be ignored by a
/// receiver, never treated as fatal.</para>
/// </summary>
public sealed record ConversationEvent
{
    public required string Protocol { get; init; }
    public required string EventId { get; init; }
    public required long Seq { get; init; }
    public required DateTimeOffset EmittedAt { get; init; }
    public required string Kind { get; init; }
    public required ConversationIdentity Identity { get; init; }

    /// <summary>
    /// Who said or did this, in a room (#877). Absent in a direct conversation, whose two sides are
    /// known, so a direct event is the bytes it always was.
    /// </summary>
    public EventActor? Actor { get; init; }

    /// <summary>
    /// The kind-specific payload. Typed as <see cref="JsonNode"/> so the envelope itself stays
    /// one shape on the wire while each kind keeps a sealed payload record (D12: enforcement is
    /// structural — a denied field cannot be attached without editing the contract).
    /// </summary>
    public JsonNode? Payload { get; init; }

    /// <summary>
    /// True for the four terminal kinds (D11). Routing metadata for the bus, NOT wire surface —
    /// without the JsonIgnore this computed property serializes as an extra envelope field that
    /// is outside the allowlist.
    /// </summary>
    [JsonIgnore]
    public bool IsTerminal => ConversationEventKind.Terminal.Contains(Kind);

    /// <summary>
    /// A <c>turn.final</c>'s accepted reply attachments, copied from
    /// <see cref="TurnFinalPayload.ReplyMedia"/> because <see cref="Payload"/> is the serialized
    /// form and drops them. In-process only: never serialized.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<ReplyMedia>? ReplyMedia { get; init; }

    /// <summary>
    /// Build an envelope from a typed payload record. The payload is serialized through
    /// <see cref="FleetProtocolJson.Options"/>, which is the only supported configuration.
    /// </summary>
    public static ConversationEvent Create<TPayload>(
        string kind,
        ConversationIdentity identity,
        string eventId,
        long seq,
        DateTimeOffset emittedAt,
        TPayload? payload) where TPayload : class =>
        new()
        {
            Protocol = ProtocolVersion.Current,
            EventId = eventId,
            Seq = seq,
            EmittedAt = emittedAt,
            Kind = kind,
            Identity = identity,
            Payload = payload is null
                ? null
                : JsonSerializer.SerializeToNode(payload, FleetProtocolJson.Options),
            ReplyMedia = (payload as TurnFinalPayload)?.ReplyMedia,
        };

    /// <summary>Deserialize the payload as a typed record, or null when absent/incompatible.</summary>
    public TPayload? PayloadAs<TPayload>() where TPayload : class =>
        Payload is null ? null : Payload.Deserialize<TPayload>(FleetProtocolJson.Options);
}

/// <summary>A person or an agent in a room (#877). Set by the service, never by a client.</summary>
/// <param name="Kind"><see cref="User"/> or <see cref="Agent"/>.</param>
/// <param name="Id">A person's principal id, or an agent's name.</param>
/// <param name="Name">What to show.</param>
public sealed record EventActor(string Kind, string Id, string Name)
{
    public const string User = "user";
    public const string Agent = "agent";

    public static EventActor ForAgent(string agentName) => new(Agent, agentName, agentName);
}
