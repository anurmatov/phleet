using System.Text.Json.Serialization;

namespace Fleet.Contracts;

/// <summary>
/// One step of one agent turn, as an agent publishes it on <see cref="OrchestratorBroker.Exchange"/>
/// under <see cref="OrchestratorBroker.Activity"/> for the owner's activity feed (#876).
/// </summary>
/// <remarks>
/// <para>
/// <see cref="CardId"/> is the turn id the card started with and stays the same when a provider exit
/// resumes the turn under a new one. <see cref="Seq"/> counts from 0 within the card and is given
/// before the event is queued, so a gap means a dropped step and never a second card. Every event
/// says which card it belongs to in full, so a card whose first event was lost still gets its origin,
/// title and workflow run from the next one.
/// </para>
/// <para>
/// Of a tool only its name is ever here, never its arguments or output. An event of a first-party
/// chat turn (<see cref="AgentActivityOrigin.Chat"/>) carries no title and no text a person or the
/// agent wrote: that text lives in the chat service, under the conversation's own access rules.
/// </para>
/// </remarks>
public sealed record AgentActivityEvent(
    string Agent,
    string CardId,
    int Seq,
    string Kind,
    DateTimeOffset At,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Origin = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Sender = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Namespace = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WorkflowId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RunId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Truncated = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Status = null)
{
    /// <summary>The longest <see cref="Text"/>, in UTF-16 code units.</summary>
    public const int MaxTextChars = 4000;

    /// <summary>The longest <see cref="Title"/>, in UTF-16 code units.</summary>
    public const int MaxTitleChars = 300;

    /// <summary>The largest serialized event an agent sends and the orchestrator accepts.</summary>
    public const int MaxBytes = 64 * 1024;
}

/// <summary>The value of <see cref="AgentActivityEvent.Kind"/>.</summary>
public static class AgentActivityKind
{
    /// <summary>The turn began. <c>Text</c> is the relayed request, when it has one.</summary>
    public const string Started = "started";

    /// <summary>A tool call. <c>Text</c> is the tool's name.</summary>
    public const string Tool = "tool";

    /// <summary>What the agent wrote before a tool call.</summary>
    public const string Message = "message";

    /// <summary>Something the runtime says about the turn.</summary>
    public const string Notice = "notice";

    /// <summary>The turn ended with <c>Status</c>. <c>Text</c> is its result, when it has one.</summary>
    public const string Ended = "ended";
}

/// <summary>The value of <see cref="AgentActivityEvent.Origin"/>: what started the turn.</summary>
public static class AgentActivityOrigin
{
    /// <summary>A directive from the temporal bridge. The same value marks a workflow run's own card.</summary>
    public const string Workflow = "workflow";

    /// <summary>A directive from any other sender, usually another agent.</summary>
    public const string Relay = "relay";

    public const string Telegram = "telegram";

    /// <summary>A first-party chat. See the remarks on <see cref="AgentActivityEvent"/>.</summary>
    public const string Chat = "chat";

    public const string Consultation = "consultation";
    public const string CheckIn = "check_in";
}

/// <summary>The state of an activity card. A turn's <see cref="AgentActivityEvent.Status"/> is one of the ended ones.</summary>
public static class ActivityStatus
{
    public const string Running = "running";

    /// <summary>A workflow run that waits for a person's signal.</summary>
    public const string Waiting = "waiting";

    public const string Done = "done";
    public const string Failed = "failed";
    public const string Canceled = "canceled";

    /// <summary>The ending is not known. A real ending that arrives later replaces it.</summary>
    public const string Unknown = "unknown";

    /// <summary>The agent looked and had nothing to say.</summary>
    public const string Idle = "idle";
}
