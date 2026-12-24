using Fleet.Protocol;

namespace Fleet.Comms.Contracts;

// The exact wire shapes of docs/first-party-api.md §5.1. Every request and response body carries
// `protocol`, and every one of these is serialized through FleetProtocolJson.Options — camelCase,
// nulls omitted, enums as snake_case strings — so the wire form is the protocol's, not this
// project's. NorthSerializationTests pins each body byte-for-byte.

/// <summary>The server limits a client needs before it can size anything (§5.1).</summary>
public sealed record SessionLimits
{
    public required int InboundTextBytes { get; init; }
    public required int CatchUpLimitDefault { get; init; }
    public required int CatchUpLimitMax { get; init; }
    public required int IdentifierMaxLength { get; init; }
    public required int OutboundBufferEvents { get; init; }
}

/// <summary>
/// `GET /v1/session` response. `principalId` is the signed-in user's id, from the orchestrator's
/// answer for the credential, and is never accepted from input (§1, §4).
/// </summary>
public sealed record SessionResponse
{
    public string Protocol { get; init; } = ProtocolVersion.Current;
    public required string PrincipalId { get; init; }
    public required SessionLimits Limits { get; init; }

    /// <summary>Which speech routes this install maps (#827); both false when none is configured.</summary>
    public SessionSpeech Speech { get; init; } = new();
}

/// <summary>
/// <c>stt</c>: <c>POST /v1/speech/transcribe</c> is mapped. <c>tts</c>: <c>POST /v1/speech/synthesize</c> is.
/// </summary>
public sealed record SessionSpeech
{
    public bool Stt { get; init; }
    public bool Tts { get; init; }
}

/// <summary>The body of <c>POST /v1/speech/synthesize</c>.</summary>
public sealed record SynthesizeRequest
{
    public string? Text { get; init; }
}

/// <summary>The body of a successful <c>POST /v1/speech/transcribe</c>.</summary>
public sealed record TranscribeResponse
{
    public string Protocol { get; init; } = ProtocolVersion.Current;
    public required string Text { get; init; }
}

/// <summary>
/// Every non-2xx body on this boundary.
///
/// <para><see cref="Message"/> is always the fixed constant from <see cref="ProtocolErrors"/>, so
/// two failures with the same code are byte-identical — which is what makes the five auth failures
/// indistinguishable to a caller (§3.6) — and so no runtime or exception text ever reaches a
/// client (§13).</para>
/// </summary>
public sealed record ErrorResponse
{
    public string Protocol { get; init; } = ProtocolVersion.Current;
    public required ProtocolErrorCode Code { get; init; }
    public required string Message { get; init; }

    public static ErrorResponse For(ProtocolErrorCode code) =>
        new() { Code = code, Message = ProtocolErrors.MessageFor(code) };
}
