namespace Fleet.Temporal.Configuration;

/// <summary>
/// Static singleton accessor for <see cref="FleetWorkflowOptions"/>. Set once at startup via
/// <see cref="Initialize"/>, then safe for Temporal workflow determinism because mutations are
/// guarded by a lock and are safe to call from the hosted config service.
/// </summary>
public static class FleetWorkflowConfig
{
    private static FleetWorkflowOptions? _instance;
    private static readonly object _lock = new();

    // GroupChatId is stored separately: it comes from FLEET_GROUP_CHAT_ID via PeerConfigClient
    // and is used only inside activities (DelegateToAgentActivity), so runtime mutation is safe.
    private static long _groupChatId;

    /// <summary>
    /// Telegram group chat ID resolved at runtime from FLEET_GROUP_CHAT_ID via PeerConfigClient.
    /// Falls back to <c>TemporalBridgeOptions.GroupChatId</c> when zero (set in compose env).
    /// </summary>
    public static long GroupChatId => Interlocked.Read(ref _groupChatId);

    /// <summary>
    /// Update GroupChatId at runtime (called from PeerConfigHostedService on config.changed).
    /// Safe to call from non-workflow code — never read inside Temporal workflow replay paths.
    /// </summary>
    public static void UpdateGroupChatId(long chatId)
    {
        Interlocked.Exchange(ref _groupChatId, chatId);
    }

    private static int _peerConfigLoaded;

    /// <summary>
    /// True once <c>PeerConfigHostedService</c> has fetched this bridge's configuration from the
    /// orchestrator: the coordinator agent (the escalation target) and the group chat id are the
    /// deployment's, not the defaults the process started with. Anything that sends on behalf of a
    /// workflow outside an activity waits for it. Workers can start before the coordinator exists
    /// so first-run setup and auth refresh can proceed.
    /// </summary>
    public static bool PeerConfigLoaded => Volatile.Read(ref _peerConfigLoaded) == 1;

    /// <summary>Called by <c>PeerConfigHostedService</c> once a coordinator is available.</summary>
    public static void MarkPeerConfigLoaded() => Interlocked.Exchange(ref _peerConfigLoaded, 1);

    /// <summary>
    /// The initialized options instance.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown if accessed before <see cref="Initialize"/> is called.</exception>
    public static FleetWorkflowOptions Instance =>
        _instance ?? throw new InvalidOperationException(
            "FleetWorkflowConfig has not been initialized. Call Initialize() during startup.");

    /// <summary>
    /// Initialize the singleton. May be called more than once (subsequent calls are no-ops)
    /// to allow deferred config from peer-config service.
    /// </summary>
    public static void Initialize(FleetWorkflowOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        lock (_lock)
        {
            _instance ??= options;
        }
    }

    /// <summary>
    /// Update CtoAgent at runtime (called from PeerConfigHostedService on config.changed).
    /// EscalationTarget is a read-only alias for CtoAgent, so this update covers both.
    /// </summary>
    public static void UpdateCtoAgent(string newValue)
    {
        lock (_lock)
        {
            if (_instance is not null)
                _instance.CtoAgent = newValue;
        }
    }
}
