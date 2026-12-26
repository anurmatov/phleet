using System.Threading.Channels;
using Fleet.Protocol;

namespace Fleet.Agent.Models;

public sealed class RunningTask
{
    public required int Id { get; init; }
    public required string Description { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public required CancellationTokenSource Cts { get; init; }
    public required bool IsSessionTask { get; init; }
    public long UserId { get; init; }
    public HashSet<long> PrimaryMessageIds { get; } = [];
    /// <summary>Bridge taskId (format: {workflowId}/{step}) for Temporal-delegated tasks. Null for Telegram-originated tasks.</summary>
    public string? BridgeTaskId { get; init; }
    /// <summary>Where this task came from; a Relay or Bridge task is not its chat's own work (#369).</summary>
    public TaskSource Source { get; init; } = TaskSource.UserMessage;

    /// <summary>Mid-task inbox: messages appended while this task is running.</summary>
    public Channel<MidTurnMessage> Inbox { get; } = Channel.CreateUnbounded<MidTurnMessage>(
        new UnboundedChannelOptions { SingleReader = true });

    /// <summary>
    /// Set once the turn's task is about to be started. A turn is registered, and counts as
    /// running, slightly before that; a message for its chat is delivered into it only from here.
    /// </summary>
    public bool Launched
    {
        get => Volatile.Read(ref _launched);
        set => Volatile.Write(ref _launched, value);
    }

    private bool _launched;

    /// <summary>Serializes the live/closed decision against turn completion.</summary>
    public SemaphoreSlim TurnDispatchLock { get; } = new(1, 1);

    /// <summary>Set while holding TurnDispatchLock once no more live injection is possible.</summary>
    public bool Closed { get; set; }

    /// <summary>Number of successful live injections accepted into this turn.</summary>
    public int InjectionCount { get; set; }

    /// <summary>
    /// Human steering copies accepted (<c>Injected</c>) into this Relay/Bridge turn (#406). Never
    /// counted in <see cref="InjectionCount"/>: a steering answer is not a reply to deliver.
    /// </summary>
    public int SteerCount { get; set; }

    /// <summary>The first (chat, user) whose steering copy entered this turn; only it may steer again.</summary>
    public (long ChatId, long UserId)? SteeringOwner { get; set; }

    /// <summary>Injected messages to redeliver if the process dies before the turn completes cleanly.</summary>
    public List<MidTurnMessage> InjectedMessagesForResume { get; } = [];

    /// <summary>
    /// Routing identity for this turn, minted once at registration. Null for turns started before
    /// the seam existed or by callers that supply no identity.
    /// </summary>
    public ConversationIdentity? Identity { get; set; }

    /// <summary>
    /// Why this turn was cancelled. Set by the CANCELLER, before <c>Cts.Cancel()</c>, so the
    /// catch block can report it. There is deliberately no <c>shutdown</c> member — see
    /// <see cref="TurnCancelReason"/>.
    /// </summary>
    public TurnCancelReason CancelReason { get; set; } = TurnCancelReason.Unknown;

    /// <summary>
    /// Set the moment a terminal event is handed to the outbox — NOT when it is delivered.
    /// The reaper reads this on every exit path; a turn that published a terminal event must not
    /// also produce <c>turn.outcome_unknown</c>.
    ///
    /// Delivery is deliberately not the trigger: an adapter that is down would otherwise turn
    /// every completed turn into a fabricated unknown outcome.
    /// </summary>
    public bool TerminalPublished { get; set; }

    /// <summary>
    /// Submission ids this turn is answering beyond its own, accumulated from coalesced queue
    /// parts and mid-turn injections. Carried on the single terminal event.
    /// </summary>
    /// <remarks>
    /// Guarded by its own lock, never exposed as a list: a mid-turn delivery appends on the caller's
    /// thread while the turn's own thread reads the ids for a terminal event, and the cancel path
    /// does that read without the dispatch lock.
    /// </remarks>
    private readonly List<string> _mergedSubmissionIds = [];

    /// <summary>The merged submission ids, in the order they were added.</summary>
    public IReadOnlyList<string> SnapshotMergedSubmissionIds()
    {
        lock (_mergedSubmissionIds) return [.. _mergedSubmissionIds];
    }

    /// <summary>Adds an id unless it is already there. Returns whether it was added.</summary>
    public bool AddMergedSubmissionId(string id)
    {
        lock (_mergedSubmissionIds)
        {
            if (_mergedSubmissionIds.Contains(id)) return false;
            _mergedSubmissionIds.Add(id);
            return true;
        }
    }

    /// <summary>Replaces the whole set, for a continuation turn that answers different submissions.</summary>
    public void ReplaceMergedSubmissionIds(IEnumerable<string> ids)
    {
        lock (_mergedSubmissionIds)
        {
            _mergedSubmissionIds.Clear();
            foreach (var id in ids)
                if (!_mergedSubmissionIds.Contains(id)) _mergedSubmissionIds.Add(id);
        }
    }

    /// <summary>
    /// Who wrote what this turn is answering in a room (#877), the turn's own submission and every
    /// merged one. Changed with the merged ids, and read by a cancel, only while holding
    /// <see cref="TurnDispatchLock"/>.
    /// </summary>
    private readonly HashSet<string> _authors = new(StringComparer.Ordinal);

    /// <summary>Counts <paramref name="identity"/>'s author in. One that names nobody is nobody's match.</summary>
    public void AddAuthor(ConversationIdentity? identity) => _authors.Add(AuthorOf(identity));

    /// <summary>Replaces the authors, for a turn that answers different submissions.</summary>
    public void ReplaceAuthors(IEnumerable<string> authors)
    {
        _authors.Clear();
        _authors.UnionWith(authors);
    }

    /// <summary>Whether everything this turn answers was written by <paramref name="principalId"/>.</summary>
    public bool IsOnlyBy(string principalId) =>
        principalId.Length > 0 && _authors.Count == 1 && _authors.Contains(principalId);

    /// <summary>Whether this turn answers <paramref name="submissionId"/>, as its own or merged into it.</summary>
    public bool Answers(string submissionId) =>
        string.Equals(Identity?.SubmissionId, submissionId, StringComparison.Ordinal)
        || SnapshotMergedSubmissionIds().Contains(submissionId, StringComparer.Ordinal);

    /// <summary>A submission's verified author, or empty when it has none.</summary>
    public static string AuthorOf(ConversationIdentity? identity) => identity?.Author?.PrincipalId ?? "";
}
