using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Telegram.Bot;

namespace Fleet.Telegram.Services;

/// <summary>
/// Singleton factory that maps agent names to <see cref="ITelegramBotClient"/> instances.
///
/// Two-dict scheme: <c>_tokensByAgent</c> maps agent name → bot token (replaced wholesale
/// on every <see cref="ApplyAgentTokens"/> call); <c>_clientsByToken</c> caches one
/// <see cref="ITelegramBotClient"/> per distinct token so agents sharing a token share one
/// connection pool and token rotation evicts only the stale client.
/// </summary>
public sealed class BotClientFactory
{
    private readonly object _tokensByAgentLock = new();

    // agent name → bot token; replaced wholesale on every ApplyAgentTokens call
    private Dictionary<string, string> _tokensByAgent = new(StringComparer.OrdinalIgnoreCase);

    // bot token → ITelegramBotClient; GetOrAdd on lookup, eviction on rotation
    private readonly ConcurrentDictionary<string, ITelegramBotClient> _clientsByToken =
        new(StringComparer.Ordinal);

    // bot token → the same bot with SDK retries off, for sends that must be made at most once (#660)
    private readonly ConcurrentDictionary<string, ITelegramBotClient> _singleAttemptClientsByToken =
        new(StringComparer.Ordinal);

    private volatile ITelegramBotClient? _notifierClient;
    private readonly ILogger<BotClientFactory> _logger;
    private readonly Func<string, ITelegramBotClient> _createClient;
    private readonly Func<string, ITelegramBotClient> _createSingleAttemptClient;

    /// <param name="createClient">
    /// A test's stand-in for the SDK client. It serves the single-attempt lookups too: a fake has no SDK
    /// retry policy to turn off.
    /// </param>
    public BotClientFactory(ILogger<BotClientFactory> logger,
        Func<string, ITelegramBotClient>? createClient = null)
    {
        _logger = logger;
        _createClient = createClient ?? (t => new TelegramBotClient(t));
        _createSingleAttemptClient = createClient
            ?? (t => new TelegramBotClient(SingleAttempt(new TelegramBotClientOptions(t)), SingleAttemptHttp));
    }

    /// <summary>
    /// Real SDK clients for a Bot API at <paramref name="botApiBaseUrl"/> over the network, built exactly as the
    /// default constructor builds them: SDK defaults for ordinary sends, and for single-attempt ones no SDK
    /// retry and no HTTP redirect (<see cref="SingleAttemptHttp"/>).
    /// </summary>
    public BotClientFactory(ILogger<BotClientFactory> logger, string botApiBaseUrl)
    {
        _logger = logger;
        _createClient = t => new TelegramBotClient(new TelegramBotClientOptions(t, botApiBaseUrl));
        _createSingleAttemptClient = t =>
            new TelegramBotClient(SingleAttempt(new TelegramBotClientOptions(t, botApiBaseUrl)), SingleAttemptHttp);
    }

    /// <summary>
    /// The HTTP client every single-attempt send uses (#660): it never follows a redirect, so one call is one
    /// request to the Bot API address and nothing is sent anywhere else.
    /// </summary>
    internal static readonly HttpClient SingleAttemptHttp = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
    });

    /// <summary>
    /// Real SDK clients for a Bot API at <paramref name="botApiBaseUrl"/> reached through
    /// <paramref name="botApiHttp"/> (a local Bot API server, or a test's fake Bot API), built with the same
    /// retry policies as the default constructor: SDK defaults for ordinary sends, none for single-attempt ones.
    /// </summary>
    public BotClientFactory(ILogger<BotClientFactory> logger, string botApiBaseUrl, HttpClient botApiHttp)
    {
        _logger = logger;
        _createClient = t => new TelegramBotClient(new TelegramBotClientOptions(t, botApiBaseUrl), botApiHttp);
        _createSingleAttemptClient = t =>
            new TelegramBotClient(SingleAttempt(new TelegramBotClientOptions(t, botApiBaseUrl)), botApiHttp);
    }

    /// <summary>
    /// Turns off the SDK's automatic resend of a request answered 429 (Telegram.Bot 22.10.2.1 defaults:
    /// <c>RetryCount</c> 3, <c>RetryThreshold</c> 60 s): <c>SendRequest</c> then makes exactly one HTTP request
    /// and throws the API error. Either value alone disables it; both are set.
    /// </summary>
    internal static TelegramBotClientOptions SingleAttempt(TelegramBotClientOptions options)
    {
        options.RetryCount = 0;
        options.RetryThreshold = 0;
        return options;
    }

    /// <summary>
    /// Replaces the agent→token map wholesale and evicts <see cref="_clientsByToken"/>
    /// entries whose tokens are no longer in use.
    ///
    /// Empty/whitespace tokens are logged as errors and skipped.
    /// Race window: a concurrent <see cref="GetClient"/> between eviction and swap may
    /// briefly recreate an orphaned client — self-heals on the next apply.
    /// </summary>
    public void ApplyAgentTokens(Dictionary<string, string> agentTokenMap)
    {
        // Filter out empty tokens before building the incoming set
        var filtered = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (agentName, token) in agentTokenMap)
        {
            if (string.IsNullOrWhiteSpace(token))
            {
                _logger.LogError(
                    "Skipping agent '{AgentName}' — token is empty (reason={Reason})",
                    agentName, "empty_token");
                continue;
            }
            filtered[agentName] = token;
        }

        // Evict stale clients whose tokens are no longer referenced
        var incoming = new HashSet<string>(filtered.Values, StringComparer.Ordinal);
        foreach (var token in _clientsByToken.Keys.ToList())
            if (!incoming.Contains(token))
                _clientsByToken.TryRemove(token, out _);
        foreach (var token in _singleAttemptClientsByToken.Keys.ToList())
            if (!incoming.Contains(token))
                _singleAttemptClientsByToken.TryRemove(token, out _);

        // Swap agent→token dict wholesale
        lock (_tokensByAgentLock)
            _tokensByAgent = new Dictionary<string, string>(filtered, StringComparer.OrdinalIgnoreCase);

        _logger.LogInformation("ApplyAgentTokens: {Count} agents configured", filtered.Count);
    }

    /// <summary>Updates the fallback notifier client.</summary>
    public void ApplyNotifierToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            _notifierClient = null;
            _logger.LogInformation("Notifier bot token cleared");
            return;
        }

        try
        {
            _notifierClient = _createClient(token);
            _logger.LogInformation("Notifier bot client updated");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Invalid notifier bot token — keeping previous client");
        }
    }

    /// <summary>
    /// Returns the bot client for the given agent name, or the fallback notifier client
    /// if the agent is unknown or has no configured token.
    ///
    /// Lookup path:
    /// 0. null/whitespace agentName → return notifier (no log)
    /// 1. hit in <c>_tokensByAgent</c> → <c>_clientsByToken.GetOrAdd(token, …)</c> → return
    ///    miss → LogWarning(reason=no_bot_token_configured) → return notifier
    /// </summary>
    public ITelegramBotClient? GetClient(string? agentName) => GetClient(agentName, out _);

    /// <inheritdoc cref="GetClient(string?)"/>
    /// <param name="agentName">The calling agent.</param>
    /// <param name="isAgentBot">
    /// True only when the client is the agent's own bot. False whenever the notifier fallback was
    /// returned — decided from the same snapshot as the client, so a concurrent token swap cannot
    /// make the two disagree. Tool-send receipts (#394) record nothing from a notifier send.
    /// </param>
    public ITelegramBotClient? GetClient(string? agentName, out bool isAgentBot)
    {
        isAgentBot = false;
        if (string.IsNullOrWhiteSpace(agentName))
            return _notifierClient;

        Dictionary<string, string> snapshot;
        lock (_tokensByAgentLock) snapshot = _tokensByAgent;

        if (!snapshot.TryGetValue(agentName, out var token))
        {
            _logger.LogWarning(
                "No dedicated Telegram bot configured for agent '{Agent}' — " +
                "using notifier bot fallback (reason={Reason})",
                agentName, "no_bot_token_configured");
            return _notifierClient;
        }

        isAgentBot = true;
        return _clientsByToken.GetOrAdd(token, _createClient);
    }

    /// <summary>
    /// The agent's own bot, or null when it has none: <b>never</b> the notifier, with the SDK's automatic 429 resend turned off (<see cref="SingleAttempt"/>) and,
    /// outside tests, no HTTP redirect: one call is at most one HTTP request. Every send of a verified agent's
    /// <c>send_message</c> uses it (#660), so no send happens without the live check before it.
    /// </summary>
    public ITelegramBotClient? GetOwnSingleAttemptClient(string? agentName) =>
        OwnToken(agentName) is { } token ? _singleAttemptClientsByToken.GetOrAdd(token, _createSingleAttemptClient) : null;

    private string? OwnToken(string? agentName)
    {
        if (string.IsNullOrWhiteSpace(agentName)) return null;

        Dictionary<string, string> snapshot;
        lock (_tokensByAgentLock) snapshot = _tokensByAgent;
        if (snapshot.TryGetValue(agentName, out var token)) return token;

        _logger.LogWarning(
            "No dedicated Telegram bot configured for agent '{Agent}' — nothing is sent (reason={Reason})",
            agentName, "no_bot_token_configured");
        return null;
    }

    /// <summary>Returns the fallback notifier bot client directly.</summary>
    public ITelegramBotClient? GetFallbackClient() => _notifierClient;

    /// <summary>Returns true if a dedicated client exists for this agent name.</summary>
    public bool HasClient(string? agentName)
    {
        if (string.IsNullOrWhiteSpace(agentName)) return false;
        Dictionary<string, string> snapshot;
        lock (_tokensByAgentLock) snapshot = _tokensByAgent;
        return snapshot.ContainsKey(agentName);
    }
}
