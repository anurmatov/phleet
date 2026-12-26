using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Models;
using Fleet.Shared.Push;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Fleet.Orchestrator.Services.Push;

/// <summary>
/// Watches the fleet and sends a push notification when something needs a person: a gate is
/// waiting, a workflow failed, an agent went down. Off by default.
/// </summary>
/// <remarks>
/// It reads what other services already keep — the poller's workflow snapshot, the registry's
/// heartbeats — and changes none of it. A failure to send is logged by kind and reason, never with
/// a device token or any part of the key, and never stops the loop.
/// </remarks>
public sealed class PushNotifierService(
    IOptions<PushOptions> options,
    PushReadiness readiness,
    WorkflowStore workflows,
    AgentRegistry agents,
    TemporalClientRegistry temporal,
    OperatorStops stops,
    ChatReplyPushes replies,
    IServiceScopeFactory scopes,
    IServiceProvider services,
    TimeProvider time,
    ILogger<PushNotifierService> logger) : BackgroundService
{
    /// <summary>How far back a failed run is looked for. Also bounds what the detector remembers.</summary>
    public static readonly TimeSpan FailureWindow = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var o = options.Value;
        if (!readiness.Enabled)
        {
            logger.LogInformation("Push notifications disabled");
            return;
        }
        if (readiness.Fault is { } fault)
        {
            // Named once, and treated as off: a half-configured sender must not look like a
            // working one that happens to be quiet. /api/push reads the same answer.
            logger.LogError("push_misconfigured: {Fault}. Push notifications are off.", fault);
            return;
        }

        // The key was already read once by the readiness check, so this cannot fail on it.
        var client = services.GetRequiredService<IApnsClient>();
        var detector = new PushEventDetector(TimeSpan.FromSeconds(o.EffectiveAgentDownGraceSeconds), stops);
        var delivery = new PushDelivery(scopes, client, logger);
        logger.LogInformation("PushNotifierService starting, interval={Interval}s", o.EffectiveIntervalSeconds);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var (failed, failureNamespaces) = await RecentlyFailedAsync(ct);
                var (running, gateNamespaces) = workflows.Snapshot();
                await PassAsync(detector, delivery, running, failed, agents.GetAll(), time.GetUtcNow(), ct, replies,
                    gateNamespaces, failureNamespaces);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError("Push notifier pass failed ({Error})", ex.GetType().Name);
            }

            // The interval, or sooner when a chat reply is queued: a person waiting for an answer
            // should not wait for the next fleet check too.
            await replies.WaitAsync(TimeSpan.FromSeconds(o.EffectiveIntervalSeconds), ct);
        }
    }

    /// <summary>
    /// One look at the fleet: what is new goes to every device, and what a device missed on an
    /// earlier pass is sent to that device again while it is still true. Chat replies queued since
    /// the last pass go out with it.
    /// </summary>
    public static async Task PassAsync(
        PushEventDetector detector, PushDelivery delivery,
        IReadOnlyCollection<WorkflowSummary> running, IReadOnlyCollection<WorkflowSummary> recentlyFailed,
        IReadOnlyCollection<AgentState> agents, DateTimeOffset now, CancellationToken ct,
        ChatReplyPushes? replies = null,
        IReadOnlyCollection<string>? gateNamespaces = null, IReadOnlyCollection<string>? failureNamespaces = null)
    {
        var messages = detector.Observe(running, recentlyFailed, agents, now, gateNamespaces, failureNamespaces);
        if (replies is not null) messages = [.. messages, .. replies.Take()];

        // Every owner notification carries how many runs are waiting, for the app's icon. A
        // member-only chat reply carries no owner badge, so only owner-bound messages count as carriers.
        var hasOwnerMessage = messages.Any(m =>
            string.Equals(m.PrincipalId ?? UserRecord.OwnerId, UserRecord.OwnerId, StringComparison.Ordinal));
        if (detector.TakeBadgeChange(carriedByAnother: hasOwnerMessage) is { } badge) messages = [.. messages, badge];

        await delivery.DeliverAsync(messages,
            key => detector.IsCurrent(key) || replies?.IsCurrent(key) == true, ct, detector.WaitingCount);
    }

    private async Task<(IReadOnlyCollection<WorkflowSummary> Runs, IReadOnlyCollection<string> Namespaces)> RecentlyFailedAsync(CancellationToken ct)
    {
        if (!temporal.IsConfigured) return ([], []);
        try { return await temporal.ListRecentFailuresByNamespaceAsync(FailureWindow, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Returning an empty list here would make the detector forget what it had seen and
            // announce it all again on the next pass. Throwing skips this pass instead.
            throw new InvalidOperationException("failure query unavailable", ex);
        }
    }
}

/// <summary>
/// Sends each new message to each registered device, sends it again on later passes to a device
/// that did not accept it, and forgets devices Apple says are gone.
/// </summary>
/// <remarks>
/// What a device is owed is held in memory only, so a restart owes nothing and stays quiet. One
/// entry per event and device at most, and each ends when that device accepts, when the event is no
/// longer current (the gate decided, the agent back), when the device is removed, or after
/// <see cref="MaxAttempts"/> sends. A device that accepted is never sent the same event again.
/// A room message (#877) is sent once and never owed: the chat service checked who may be told just
/// before it was queued, and someone removed from the room or who muted it since must not be told.
/// </remarks>
public sealed class PushDelivery(IServiceScopeFactory scopes, IApnsClient client, ILogger logger)
{
    /// <summary>
    /// Sends of one notification to one device, the first included: about five minutes at the default
    /// interval. A refusal that is not transient, such as a wrong key or topic, stops here.
    /// </summary>
    public const int MaxAttempts = 10;

    private readonly Dictionary<(string Key, string DeviceId), (PushMessage Message, int Attempts)> _owed = [];

    private static bool IsSentOnce(PushMessage message) => message.Kind == PushMessages.RoomKind;

    /// <summary>Notifications a device has not accepted yet and will be sent again.</summary>
    public int Owed => _owed.Count;

    /// <param name="badge">
    /// How many runs are waiting now, put on every notification as it is sent. Null sends them
    /// without a count, which leaves the icon as it is.
    /// </param>
    public async Task DeliverAsync(
        IReadOnlyList<PushMessage> messages, Func<string, bool> isCurrent, CancellationToken ct, int? badge = null)
    {
        // A room message still here was left by a pass that broke off.
        foreach (var stale in _owed.Where(o => !isCurrent(o.Key.Key) || IsSentOnce(o.Value.Message)).Select(o => o.Key).ToList())
            _owed.Remove(stale);
        if (messages.Count == 0 && _owed.Count == 0) return;

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetService<OrchestratorDbContext>();
        if (db is null) return;

        // Resolve each active push device to its owning principal. Legacy registrations without an
        // AuthDeviceId belong to the owner; revoked devices and revoked users receive nothing.
        var allPush = await db.PushDevices.ToListAsync(ct);
        var authDeviceIds = allPush.Where(d => d.AuthDeviceId is not null).Select(d => d.AuthDeviceId!).Distinct(StringComparer.Ordinal).ToList();
        var authDevices = authDeviceIds.Count == 0
            ? new Dictionary<string, AuthDevice>(StringComparer.Ordinal)
            : (await db.AuthDevices.AsNoTracking()
                    .Where(a => authDeviceIds.Contains(a.DeviceId) && a.RevokedAt == null)
                    .ToListAsync(ct))
                .ToDictionary(a => a.DeviceId, StringComparer.Ordinal);
        var userIds = authDevices.Values.Select(a => a.UserId).Distinct(StringComparer.Ordinal).ToList();
        var activeUsers = userIds.Count == 0
            ? new Dictionary<string, AuthUser>(StringComparer.Ordinal)
            : (await db.AuthUsers.AsNoTracking()
                    .Where(u => userIds.Contains(u.UserId) && u.RevokedAt == null)
                    .ToListAsync(ct))
                .ToDictionary(u => u.UserId, StringComparer.Ordinal);

        var devices = new List<(PushDevice Device, string PrincipalId, string Role)>();
        foreach (var d in allPush)
        {
            if (d.AuthDeviceId is null)
            {
                devices.Add((d, UserRecord.OwnerId, UserRole.Owner));
                continue;
            }
            if (authDevices.TryGetValue(d.AuthDeviceId, out var ad) && activeUsers.TryGetValue(ad.UserId, out var u))
                devices.Add((d, u.UserId, string.IsNullOrEmpty(u.Role) ? UserRole.Owner : u.Role));
        }

        var byId = devices.ToDictionary(d => d.Device.DeviceId, StringComparer.Ordinal);
        foreach (var removed in _owed.Keys.Where(k => !byId.ContainsKey(k.DeviceId)).ToList()) _owed.Remove(removed);

        // What a device missed earlier, then each new message to devices belonging to its target
        // principal (owner-only by default for workflow, alert, and badge notifications).
        var sends = _owed.Keys.ToList();
        foreach (var message in messages)
        {
            var targetPrincipal = message.PrincipalId ?? UserRecord.OwnerId;
            foreach (var entry in devices)
            {
                if (!string.Equals(entry.PrincipalId, targetPrincipal, StringComparison.Ordinal)) continue;
                var key = (message.Key, entry.Device.DeviceId);
                if (_owed.TryAdd(key, (message, 0))) sends.Add(key);
            }
        }

        var forget = new List<PushDevice>();
        foreach (var key in sends)
        {
            var (device, principalId, role) = byId[key.DeviceId];
            if (forget.Contains(device)) continue;
            var (message, attempts) = _owed[key];
            var targetPrincipal = message.PrincipalId ?? UserRecord.OwnerId;
            // Drop retries if this device ID was re-registered to a different principal since the
            // notification was queued.
            if (!string.Equals(principalId, targetPrincipal, StringComparison.Ordinal))
            {
                _owed.Remove(key);
                continue;
            }
            // A pass may hold a snapshot while another request revokes the phone or user, rebinds
            // the device ID, or removes an agent assignment. Check again just before each send.
            var stillActive = await db.PushDevices.AsNoTracking().AnyAsync(d => d.Id == device.Id && d.Token == device.Token
                && (d.AuthDeviceId == null
                    ? targetPrincipal == UserRecord.OwnerId
                    : db.AuthDevices.Any(a => a.DeviceId == d.AuthDeviceId && a.UserId == targetPrincipal && a.RevokedAt == null
                        && db.AuthUsers.Any(u => u.UserId == a.UserId && u.RevokedAt == null))), ct);
            if (stillActive && message.Kind == "chat" && string.Equals(role, UserRole.Member, StringComparison.Ordinal))
            {
                var agentName = message.Target.GetValueOrDefault("agentName");
                stillActive = !string.IsNullOrEmpty(agentName)
                    && (await db.AuthUserAgents.AsNoTracking()
                            .Where(a => a.UserId == principalId && a.AgentName == agentName)
                            .Select(a => new { a.UserId, a.AgentName })
                            .ToListAsync(ct))
                        .Any(a => string.Equals(a.UserId, principalId, StringComparison.Ordinal)
                               && string.Equals(a.AgentName, agentName, StringComparison.Ordinal));
            }
            if (!stillActive)
            {
                _owed.Remove(key);
                continue;
            }
            // The count as it is now, not as it was when the notification was made: one sent again
            // minutes later must not put an old number back on the icon. Members never receive the
            // owner's waiting-workflow badge count.
            var effectiveBadge = string.Equals(principalId, UserRecord.OwnerId, StringComparison.Ordinal) ? badge : null;
            var result = await client.SendAsync(device.Token, effectiveBadge is null ? message : message with { Badge = effectiveBadge }, ct);
            switch (result.Outcome)
            {
                case ApnsOutcome.Accepted:
                    _owed.Remove(key);
                    if (!message.IsBadgeOnly) logger.LogInformation("Push sent: {Kind}", message.Kind);
                    break;
                case ApnsOutcome.Unregistered:
                    // Apple says this token is finished. Keeping it would mean a failed
                    // request on every event from now on.
                    logger.LogInformation("Push device {DeviceId} is no longer registered ({Reason}); forgetting it", device.DeviceId, result.Reason);
                    forget.Add(device);
                    break;
                default:
                    if (attempts + 1 < MaxAttempts && !IsSentOnce(message))
                    {
                        _owed[key] = (message, attempts + 1);
                        logger.LogWarning("Push not sent: {Kind} ({Reason}); will try again", message.Kind, result.Reason);
                    }
                    else
                    {
                        _owed.Remove(key);
                        logger.LogWarning("Push not sent: {Kind} ({Reason}); given up after {Attempts} attempts", message.Kind, result.Reason, attempts + 1);
                    }
                    break;
            }
        }

        if (forget.Count > 0)
        {
            foreach (var gone in _owed.Keys.Where(k => forget.Any(d => d.DeviceId == k.DeviceId)).ToList()) _owed.Remove(gone);
            db.PushDevices.RemoveRange(forget);
            await db.SaveChangesAsync(ct);
        }
    }
}
