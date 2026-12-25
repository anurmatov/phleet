using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Fleet.Shared.Push;

/// <summary>
/// Strict HTTP wire contract between <c>Fleet.Orchestrator</c> and <c>Fleet.PushRelay</c> (#872).
/// </summary>
/// <remarks>
/// The relay owns every alert template and never accepts caller-supplied raw <c>aps</c>,
/// <c>title</c> or <c>body</c> strings. Every template text input is single-line text without
/// control characters within its per-field cap; <see cref="FromPushMessage"/> truncates over-cap
/// template text cleanly and never truncates <see cref="PushRelayRequest.Target"/> values.
/// </remarks>
public static partial class PushRelayContract
{
    public const int MaxBodyBytes = 4096;
    public const int MaxTargetValueLength = 255;
    public const int MaxSignalLabelLength = 60;
    public const int MaxSubjectLength = 140;
    public const int MaxAgentNameLength = 100;
    public const int MaxDisplayNameLength = 120;
    public const int MaxRoomTitleLength = 120;
    public const int MaxActorNameLength = 64;
    public const int MaxBadge = 9999;

    public const string AcceptedStatus = "accepted";

    public static readonly IReadOnlySet<string> UnregisteredReasons = new HashSet<string>(StringComparer.Ordinal)
    {
        "BadDeviceToken",
        "DeviceTokenNotForTopic",
        "Unregistered",
    };

    private static readonly IReadOnlySet<string> GateTargetKeys = new HashSet<string>(StringComparer.Ordinal)
        { "namespace", "workflowId", "runId", "signal" };
    private static readonly IReadOnlySet<string> RunTargetKeys = new HashSet<string>(StringComparer.Ordinal)
        { "namespace", "workflowId", "runId" };
    private static readonly IReadOnlySet<string> AgentTargetKeys = new HashSet<string>(StringComparer.Ordinal)
        { "agentName" };
    private static readonly IReadOnlySet<string> ChatTargetKeys = new HashSet<string>(StringComparer.Ordinal)
        { "agentName", "conversationId" };
    private static readonly IReadOnlySet<string> RoomTargetKeys = new HashSet<string>(StringComparer.Ordinal)
        { "conversationId" };

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    [GeneratedRegex(@"\A[A-Za-z0-9._-]{1,64}\z")]
    private static partial Regex CollapseIdShape();

    /// <summary>Validates a relay URL: HTTPS required, except loopback HTTP for local dev/tests.</summary>
    public static bool TryValidateRelayUrl(string? value, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var trimmed = value.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed)) return false;
        if (!string.IsNullOrEmpty(parsed.UserInfo) || !string.IsNullOrEmpty(parsed.Query) || !string.IsNullOrEmpty(parsed.Fragment))
            return false;
        if (string.IsNullOrEmpty(parsed.Host)) return false;

        var isHttps = string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var isLoopbackHttp = string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && parsed.IsLoopback;
        if (!isHttps && !isLoopbackHttp) return false;

        uri = parsed;
        return true;
    }

    /// <summary>Converts an Orchestrator <see cref="PushMessage"/> into a wire <see cref="PushRelayRequest"/>.</summary>
    public static PushRelayRequest FromPushMessage(string deviceToken, PushMessage message)
    {
        var normalizedToken = ApnsClient.IsDeviceToken(deviceToken) ? ApnsClient.NormalizeDeviceToken(deviceToken) : deviceToken;
        var target = message.Target.Count == 0 ? null : new Dictionary<string, string>(message.Target, StringComparer.Ordinal);
        int? badge = message.Badge is { } b ? Math.Clamp(b, 0, MaxBadge) : null;

        return message.Kind switch
        {
            PushMessage.BadgeKind => new PushRelayRequest
            {
                DeviceToken = normalizedToken,
                Kind = PushMessage.BadgeKind,
                Badge = badge ?? 0,
                CollapseId = message.CollapseId,
            },
            "gate" => new PushRelayRequest
            {
                DeviceToken = normalizedToken,
                Kind = "gate",
                Badge = badge,
                CollapseId = message.CollapseId,
                Target = target,
                SignalLabel = TruncateSingleLine(StripSuffix(message.Title, " waiting"), MaxSignalLabelLength),
                Subject = TruncateSingleLine(message.Body, MaxSubjectLength),
            },
            "run" => new PushRelayRequest
            {
                DeviceToken = normalizedToken,
                Kind = "run",
                Badge = badge,
                CollapseId = message.CollapseId,
                Target = target,
                TimedOut = string.Equals(message.Title, "Workflow timed out", StringComparison.Ordinal),
                Subject = TruncateSingleLine(message.Body, MaxSubjectLength),
            },
            "agent" => new PushRelayRequest
            {
                DeviceToken = normalizedToken,
                Kind = "agent",
                Badge = badge,
                CollapseId = message.CollapseId,
                Target = target,
                AgentName = TruncateSingleLine(message.Body, MaxAgentNameLength),
            },
            "chat" => new PushRelayRequest
            {
                DeviceToken = normalizedToken,
                Kind = "chat",
                Badge = badge,
                CollapseId = message.CollapseId,
                Target = target,
                DisplayName = TruncateSingleLine(message.Title, MaxDisplayNameLength),
            },
            "room" => new PushRelayRequest
            {
                DeviceToken = normalizedToken,
                Kind = "room",
                Badge = badge,
                CollapseId = message.CollapseId,
                Target = target,
                RoomTitle = TruncateSingleLine(message.Title, MaxRoomTitleLength),
                ActorName = TruncateSingleLine(StripSuffix(message.Body, " sent a message"), MaxActorNameLength),
            },
            _ => throw new ArgumentException($"Unsupported push kind '{message.Kind}'.", nameof(message)),
        };
    }

    /// <summary>Validates a wire request and reconstructs the exact <see cref="PushMessage"/> for APNs.</summary>
    public static bool TryValidateAndBuild(
        PushRelayRequest? request, out string normalizedToken, out PushMessage? message, out string errorCode)
    {
        normalizedToken = "";
        message = null;
        errorCode = "";

        if (request is null) { errorCode = "BodyRequired"; return false; }
        if (!ApnsClient.IsDeviceToken(request.DeviceToken)) { errorCode = "InvalidDeviceToken"; return false; }
        normalizedToken = ApnsClient.NormalizeDeviceToken(request.DeviceToken!);

        if (request.CollapseId is null || !CollapseIdShape().IsMatch(request.CollapseId))
        {
            errorCode = "InvalidCollapseId";
            return false;
        }

        if (request.Badge is < 0 or > MaxBadge)
        {
            errorCode = "InvalidBadge";
            return false;
        }

        switch (request.Kind)
        {
            case PushMessage.BadgeKind:
                if (request.Badge is null) { errorCode = "BadgeRequired"; return false; }
                if (HasAny(request.SignalLabel, request.Subject, request.AgentName, request.DisplayName, request.RoomTitle, request.ActorName)
                    || request.TimedOut is not null)
                {
                    errorCode = "UnexpectedField";
                    return false;
                }
                if (request.Target is { Count: > 0 }) { errorCode = "UnexpectedTarget"; return false; }
                message = new PushMessage(PushMessage.BadgeKind, "", "", new Dictionary<string, string>(), "", request.Badge)
                {
                    ExplicitCollapseId = request.CollapseId,
                };
                return true;

            case "gate":
                if (HasAny(request.AgentName, request.DisplayName, request.RoomTitle, request.ActorName)
                    || request.TimedOut is not null)
                {
                    errorCode = "UnexpectedField";
                    return false;
                }
                if (!IsValidSingleLine(request.SignalLabel, MaxSignalLabelLength)) { errorCode = "InvalidSignalLabel"; return false; }
                if (!IsValidSingleLine(request.Subject, MaxSubjectLength)) { errorCode = "InvalidSubject"; return false; }
                if (!ValidateTarget(request.Target, GateTargetKeys, out var gateTarget, out errorCode)) return false;
                message = new PushMessage("gate", Capitalize(request.SignalLabel!) + " waiting", request.Subject!, gateTarget, "", request.Badge)
                {
                    ExplicitCollapseId = request.CollapseId,
                };
                return true;

            case "run":
                if (HasAny(request.SignalLabel, request.AgentName, request.DisplayName, request.RoomTitle, request.ActorName))
                {
                    errorCode = "UnexpectedField";
                    return false;
                }
                if (request.TimedOut is not { } timedOut) { errorCode = "InvalidTimedOut"; return false; }
                if (!IsValidSingleLine(request.Subject, MaxSubjectLength)) { errorCode = "InvalidSubject"; return false; }
                if (!ValidateTarget(request.Target, RunTargetKeys, out var runTarget, out errorCode)) return false;
                message = new PushMessage("run", timedOut ? "Workflow timed out" : "Workflow failed", request.Subject!, runTarget, "", request.Badge)
                {
                    ExplicitCollapseId = request.CollapseId,
                };
                return true;

            case "agent":
                if (HasAny(request.SignalLabel, request.Subject, request.DisplayName, request.RoomTitle, request.ActorName)
                    || request.TimedOut is not null)
                {
                    errorCode = "UnexpectedField";
                    return false;
                }
                if (!IsValidSingleLine(request.AgentName, MaxAgentNameLength)) { errorCode = "InvalidAgentName"; return false; }
                if (!ValidateTarget(request.Target, AgentTargetKeys, out var agentTarget, out errorCode)) return false;
                message = new PushMessage("agent", "Agent down", request.AgentName!, agentTarget, "", request.Badge)
                {
                    ExplicitCollapseId = request.CollapseId,
                };
                return true;

            case "chat":
                if (HasAny(request.SignalLabel, request.Subject, request.AgentName, request.RoomTitle, request.ActorName)
                    || request.TimedOut is not null)
                {
                    errorCode = "UnexpectedField";
                    return false;
                }
                if (!IsValidSingleLine(request.DisplayName, MaxDisplayNameLength)) { errorCode = "InvalidDisplayName"; return false; }
                if (!ValidateTarget(request.Target, ChatTargetKeys, out var chatTarget, out errorCode)) return false;
                message = new PushMessage("chat", request.DisplayName!, "New message", chatTarget, "", request.Badge)
                {
                    ExplicitCollapseId = request.CollapseId,
                };
                return true;

            case "room":
                if (HasAny(request.SignalLabel, request.Subject, request.AgentName, request.DisplayName)
                    || request.TimedOut is not null)
                {
                    errorCode = "UnexpectedField";
                    return false;
                }
                if (!IsValidSingleLine(request.RoomTitle, MaxRoomTitleLength)) { errorCode = "InvalidRoomTitle"; return false; }
                if (!IsValidSingleLine(request.ActorName, MaxActorNameLength)) { errorCode = "InvalidActorName"; return false; }
                if (!ValidateTarget(request.Target, RoomTargetKeys, out var roomTarget, out errorCode)) return false;
                message = new PushMessage("room", request.RoomTitle!, $"{request.ActorName!} sent a message", roomTarget, "", request.Badge)
                {
                    ExplicitCollapseId = request.CollapseId,
                };
                return true;

            default:
                errorCode = "InvalidKind";
                return false;
        }
    }

    /// <summary>Any non-empty single-line text without control characters, within <paramref name="maxLength"/>.</summary>
    public static bool IsValidSingleLine(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maxLength) return false;
        foreach (var ch in value)
        {
            if (ch < 0x20 || ch == 0x7F) return false;
        }
        return true;
    }

    /// <summary>Replaces control characters with spaces and truncates cleanly to <paramref name="maxLength"/>.</summary>
    public static string TruncateSingleLine(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var sb = new StringBuilder(Math.Min(value.Length, maxLength));
        foreach (var ch in value)
        {
            sb.Append(ch < 0x20 || ch == 0x7F ? ' ' : ch);
        }
        var cleaned = sb.ToString().Trim();
        if (cleaned.Length <= maxLength) return cleaned;
        return cleaned[..TextTruncation.SafeCutIndex(cleaned, maxLength)].TrimEnd();
    }

    private static bool ValidateTarget(
        Dictionary<string, string>? raw, IReadOnlySet<string> allowedKeys,
        out Dictionary<string, string> copy, out string errorCode)
    {
        copy = new Dictionary<string, string>(StringComparer.Ordinal);
        errorCode = "";
        if (raw is null || raw.Count == 0) return true;

        foreach (var (key, value) in raw)
        {
            if (!allowedKeys.Contains(key))
            {
                errorCode = "InvalidTargetKey";
                return false;
            }
            if (!IsValidSingleLine(value, MaxTargetValueLength))
            {
                errorCode = "InvalidTargetValue";
                return false;
            }
            copy[key] = value;
        }
        return true;
    }

    private static bool HasAny(params string?[] values)
    {
        foreach (var v in values)
            if (v is not null) return true;
        return false;
    }

    private static string StripSuffix(string value, string suffix) =>
        value.EndsWith(suffix, StringComparison.Ordinal) ? value[..^suffix.Length] : value;

    private static string Capitalize(string text) =>
        text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class PushRelayRequest
{
    public string? DeviceToken { get; init; }
    public string? Kind { get; init; }
    public int? Badge { get; init; }
    public string? CollapseId { get; init; }
    public Dictionary<string, string>? Target { get; init; }
    public string? SignalLabel { get; init; }
    public string? Subject { get; init; }
    public bool? TimedOut { get; init; }
    public string? AgentName { get; init; }
    public string? DisplayName { get; init; }
    public string? RoomTitle { get; init; }
    public string? ActorName { get; init; }
}
