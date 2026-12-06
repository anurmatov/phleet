using System.Diagnostics;
using System.Text.Json;
using Fleet.Agent.Services;

namespace Fleet.Agent.Tests;

public sealed class AntigravitySubscriptionRunnerTests
{
    private const string Ready = """
        {"jsonrpc":"2.0","id":1,"result":{"protocolVersion":1}}
        {"jsonrpc":"2.0","id":2,"result":{"sessionId":"fixture","configOptions":[{"id":"model","category":"model","type":"select","currentValue":"gemini-4-neon"},{"id":"thought_level","category":"thought_level","type":"select","currentValue":"high"}]}}
        """;

    private const string End = """{"jsonrpc":"2.0","id":3,"result":{"stopReason":"end_turn"}}""";

    private static readonly AntigravitySubscriptionRunner.OfflineEvidence Eligible = new(
        TrustedInstructions: true, ProSubscription: true, CreditsOff: true, IncludedQuota: 1);

    [Fact]
    public void RealLaunchIsUnconditionallyRefused()
    {
        var error = Assert.Throws<InvalidOperationException>(AntigravitySubscriptionRunner.StartReal);
        Assert.Equal("antigravity_subscription_unqualified", error.Message);
    }

    [Fact]
    public async Task StreamsOnlyMatchingTextAndReturnsOneTerminalResult()
    {
        using var requests = new StringWriter();
        List<string> chunks = [];
        var result = await Run(Ready + "\n" + Chunk("one") + "\n" + Chunk("two") + "\n" + End,
            requests, Eligible, chunks.Add);

        Assert.Equal(new[] { "one", "two" }, chunks);
        Assert.Equal("end_turn", result);
        Assert.Equal(new[] { "initialize", "session/new", "session/prompt" }, Methods(requests));
        using var prompt = JsonDocument.Parse(requests.ToString().Split('\n')[2]);
        Assert.Equal("fixture", prompt.RootElement.GetProperty("params").GetProperty("sessionId").GetString());
        Assert.Equal("synthetic", prompt.RootElement.GetProperty("params").GetProperty("prompt")[0]
            .GetProperty("text").GetString());
    }

    [Theory]
    [InlineData(false, true, true, 1)]
    [InlineData(true, false, true, 1)]
    [InlineData(true, true, false, 1)]
    [InlineData(true, true, true, 0)]
    [InlineData(true, true, true, null)]
    public async Task UnqualifiedEvidenceDoesNotEvenInitialize(bool instructions, bool pro, bool creditsOff, int? quota)
    {
        using var requests = new StringWriter();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(Ready, requests, new(instructions, pro, creditsOff, quota)));
        Assert.Empty(Methods(requests));
    }

    [Theory]
    [InlineData("gemini-4-neon", "gemini-4-carbon")]
    [InlineData("high", "low")]
    [InlineData("\"currentValue\":\"high\"", "\"unknown\":\"high\"")]
    public async Task WrongOrUnknownSessionSelectionSendsNoPrompt(string from, string to)
    {
        using var requests = new StringWriter();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(Ready.Replace(from, to), requests, Eligible));
        Assert.Equal(new[] { "initialize", "session/new" }, Methods(requests));
    }

    [Fact]
    public async Task PermissionBeforeInputIsCancelledWithoutSendingPrompt()
    {
        using var requests = new StringWriter();
        const string input = """
            {"jsonrpc":"2.0","id":1,"result":{"protocolVersion":1}}
            {"jsonrpc":"2.0","id":"permission","method":"session/request_permission","params":{"sessionId":"fixture"}}
            """;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(input, requests, Eligible));
        Assert.Equal(new[] { "initialize", "session/new" }, Methods(requests));
        Assert.Contains("\"outcome\":\"cancelled\"", requests.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":3,\"error\":{\"code\":429,\"message\":\"quota exhausted\"}}")]
    [InlineData("{\"jsonrpc\":\"2.0\",\"method\":\"session/update\",\"params\":{\"sessionId\":\"fixture\",\"update\":{\"sessionUpdate\":\"tool_call\"}}}")]
    [InlineData("{\"jsonrpc\":\"2.0\",\"method\":\"session/update\",\"params\":{\"sessionId\":\"other\",\"update\":{\"sessionUpdate\":\"agent_message_chunk\",\"content\":{\"type\":\"text\",\"text\":\"foreign\"}}}}")]
    public async Task AmbiguousOrFailedTurnNeverReplays(string frame)
    {
        using var requests = new StringWriter();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(Ready + "\n" + frame, requests, Eligible,
            _ => throw new Exception("unexpected text")));
        Assert.Equal(new[] { "initialize", "session/new", "session/prompt", "session/cancel" }, Methods(requests));
    }

    [Fact]
    public async Task CancellationNotifiesTheSessionAndPropagates()
    {
        using var requests = new StringWriter();
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(Ready + "\n" + Chunk("one"),
            requests, Eligible, _ => cancellation.Cancel(), cancellation.Token));
        Assert.Equal(new[] { "initialize", "session/new", "session/prompt", "session/cancel" }, Methods(requests));
    }

    [Fact]
    public async Task OneTurnOverPrivateChildStdio()
    {
        // The child is a scripted ACP peer, not Antigravity. It has no inherited credentials.
        var start = new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true
        };
        start.Environment.Clear();
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("""
            IFS= read -r init || exit 1
            case "$init" in *'"method":"initialize"'*) ;; *) exit 2 ;; esac
            printf '%s\n' "$1"
            IFS= read -r open || exit 3
            case "$open" in *'"method":"session/new"'*) ;; *) exit 4 ;; esac
            printf '%s\n' "$2"
            IFS= read -r prompt || exit 5
            case "$prompt" in *'"method":"session/prompt"'*) ;; *) exit 6 ;; esac
            printf '%s\n' "$3" "$4"
            if IFS= read -r extra; then exit 7; fi
            """);
        start.ArgumentList.Add("fixture");
        start.ArgumentList.Add(Ready.Split('\n')[0]);
        start.ArgumentList.Add(Ready.Split('\n')[1]);
        start.ArgumentList.Add(Chunk("child"));
        start.ArgumentList.Add(End);
        using var child = Process.Start(start)!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            List<string> chunks = [];
            Assert.Equal("end_turn", await AntigravitySubscriptionRunner.RunOfflineAsync(
                child.StandardOutput, child.StandardInput, Eligible, "/synthetic", "synthetic",
                chunks.Add, deadline.Token));
            Assert.Equal(new[] { "child" }, chunks);
            child.StandardInput.Close();
            await child.WaitForExitAsync(deadline.Token);
            Assert.Equal(0, child.ExitCode);
        }
        finally
        {
            if (!child.HasExited)
                child.Kill(entireProcessTree: true);
        }
    }

    private static string Chunk(string text) => JsonSerializer.Serialize(new
    {
        jsonrpc = "2.0", method = "session/update",
        @params = new
        {
            sessionId = "fixture",
            update = new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text } }
        }
    });

    private static Task<string> Run(string input, StringWriter requests,
        AntigravitySubscriptionRunner.OfflineEvidence evidence, Action<string>? onText = null,
        CancellationToken cancellation = default) =>
        AntigravitySubscriptionRunner.RunOfflineAsync(new StringReader(input), requests, evidence,
            "/synthetic", "synthetic", onText ?? (_ => { }), cancellation);

    private static string[] Methods(StringWriter requests) => requests.ToString()
        .Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(line => JsonDocument.Parse(line))
        .Select(doc =>
        {
            using (doc)
                return doc.RootElement.TryGetProperty("method", out var method) ? method.GetString() : null;
        })
        .OfType<string>().ToArray();
}
