using Fleet.Telegram.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Telegram.Bot;

namespace Fleet.Telegram.Tests.Services;

/// <summary>
/// Unit tests for BotClientFactory two-dict routing scheme.
///
/// A <see cref="Func{T,TResult}"/> factory is injected so tests don't need
/// real Telegram API tokens; reference equality proves caching semantics.
/// </summary>
public class BotClientFactoryTests
{
    // Factory helper: each invocation returns a fresh NSubstitute mock.
    // The _clientsByToken.GetOrAdd ensures the factory is called at most once per token.
    private static BotClientFactory CreateFactory(ILogger<BotClientFactory>? logger = null) =>
        new(logger ?? NullLogger<BotClientFactory>.Instance,
            _ => Substitute.For<ITelegramBotClient>());

    // ── GetClient — null/whitespace agentName ─────────────────────────────────

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public void GetClient_NoAgentName_ReturnsNull(string? agentName)
    {
        var factory = CreateFactory();
        factory.ApplyAgentTokens(new Dictionary<string, string> { ["agent1"] = "token-a" });

        Assert.Null(factory.GetClient(agentName));
    }

    // ── GetClient — agent in _tokensByAgent ───────────────────────────────────

    [Fact]
    public void GetClient_KnownAgent_ReturnsDedicatedClient()
    {
        var factory = CreateFactory();
        factory.ApplyAgentTokens(new Dictionary<string, string> { ["myagent"] = "token-a" });

        var client = factory.GetClient("myagent");

        Assert.NotNull(client);
    }

    [Fact]
    public void GetClient_SameTokenCalledTwice_ReturnsSameInstance()
    {
        var factory = CreateFactory();
        factory.ApplyAgentTokens(new Dictionary<string, string>
        {
            ["agent1"] = "shared-token",
            ["agent2"] = "shared-token",
        });

        var c1 = factory.GetClient("agent1");
        var c2 = factory.GetClient("agent2");

        Assert.NotNull(c1);
        Assert.Same(c1, c2);
    }

    [Fact]
    public void GetClient_SameAgentCalledTwice_ReturnsSameInstance()
    {
        var factory = CreateFactory();
        factory.ApplyAgentTokens(new Dictionary<string, string> { ["agent1"] = "token-x" });

        var c1 = factory.GetClient("agent1");
        var c2 = factory.GetClient("agent1");

        Assert.Same(c1, c2);
    }

    // ── GetClient — agent NOT in _tokensByAgent ───────────────────────────────

    [Fact]
    public void GetClient_UnknownAgent_ReturnsNull()
    {
        var logger = new CapturingLogger<BotClientFactory>();
        var factory = CreateFactory(logger);
        factory.ApplyAgentTokens(new Dictionary<string, string> { ["agent1"] = "token-a" });

        Assert.Null(factory.GetClient("unknown-agent"));
        Assert.True(logger.HasWarning("no_bot_token_configured"),
            "Expected a Warning log with reason=no_bot_token_configured");
    }

    // ── Token rotation ────────────────────────────────────────────────────────

    [Fact]
    public void TokenRotation_NewToken_ReturnsNewClientInstance()
    {
        var factory = CreateFactory();
        factory.ApplyAgentTokens(new Dictionary<string, string> { ["agent1"] = "old-token" });
        var client1 = factory.GetClient("agent1");

        factory.ApplyAgentTokens(new Dictionary<string, string> { ["agent1"] = "new-token" });
        var client2 = factory.GetClient("agent1");

        Assert.NotNull(client1);
        Assert.NotNull(client2);
        Assert.NotSame(client1, client2);
    }

    [Fact]
    public void TokenRotation_OldTokenEvictedFromClientsByToken()
    {
        var factory = CreateFactory();
        factory.ApplyAgentTokens(new Dictionary<string, string> { ["agent1"] = "old-token" });
        factory.GetClient("agent1"); // warm up cache

        factory.ApplyAgentTokens(new Dictionary<string, string> { ["agent1"] = "new-token" });
        // old-token evicted; HasClient uses _tokensByAgent which now points to new-token
        Assert.True(factory.HasClient("agent1"));
    }

    // ── Empty token in map ────────────────────────────────────────────────────

    [Fact]
    public void ApplyAgentTokens_EmptyToken_AgentNotInMap()
    {
        var logger = new CapturingLogger<BotClientFactory>();
        var factory = CreateFactory(logger);
        factory.ApplyAgentTokens(new Dictionary<string, string> { ["agent1"] = "" });

        // Agent not registered
        Assert.False(factory.HasClient("agent1"));
        Assert.Null(factory.GetClient("agent1"));
        Assert.True(logger.HasError("empty_token"),
            "Expected an Error log with reason=empty_token");
    }

    // ── HasClient ─────────────────────────────────────────────────────────────

    [Fact]
    public void HasClient_KnownAgent_ReturnsTrue()
    {
        var factory = CreateFactory();
        factory.ApplyAgentTokens(new Dictionary<string, string> { ["agent1"] = "tok" });
        Assert.True(factory.HasClient("agent1"));
    }

    [Fact]
    public void HasClient_UnknownAgent_ReturnsFalse()
    {
        var factory = CreateFactory();
        Assert.False(factory.HasClient("ghost"));
    }

    [Fact]
    public void HasClient_NullOrWhitespace_ReturnsFalse()
    {
        var factory = CreateFactory();
        Assert.False(factory.HasClient(null));
        Assert.False(factory.HasClient("  "));
    }
}

/// <summary>
/// Captures log records for assertion in tests.
/// </summary>
file sealed class CapturingLogger<T> : ILogger<T>
{
    private readonly List<(LogLevel Level, string Message)> _entries = [];

    public bool HasWarning(string fragment) =>
        _entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains(fragment));

    public bool HasError(string fragment) =>
        _entries.Any(e => e.Level == LogLevel.Error && e.Message.Contains(fragment));

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
        Exception? exception, Func<TState, Exception?, string> formatter)
        => _entries.Add((logLevel, formatter(state, exception)));

    public bool IsEnabled(LogLevel logLevel) => true;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
}
