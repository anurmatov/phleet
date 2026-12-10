using System.Diagnostics;
using System.Text.Json;
using Fleet.Agent.Services;
using Fleet.Shared;
using Fleet.Shared.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Fleet.Agent.Tests;

public sealed class AntigravitySubscriptionRunnerTests
{
    private const string Ready = """
        {"jsonrpc":"2.0","id":1,"result":{"protocolVersion":1,"agentCapabilities":{"_meta":{"antigravity":{"systemPrompt":{"append":true}}},"mcpCapabilities":{"http":true}}}}
        {"jsonrpc":"2.0","id":2,"result":{"sessionId":"fixture","configOptions":[{"id":"model","category":"model","type":"select","currentValue":"gemini-4-neon"},{"id":"thought_level","category":"thought_level","type":"select","currentValue":"high"}]}}
        """;

    private const string End = """{"jsonrpc":"2.0","id":3,"result":{"stopReason":"end_turn"}}""";

    private static readonly DateTimeOffset Now = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeProvider Clock = new FixedClock();
    private static readonly AntigravitySubscriptionRunner.OfflineEvidence Eligible = new(
        TrustedInstructions: true, ProSubscription: true, CreditsOff: true, IncludedQuota: 1,
        AccountGeneration: "fixture-account", ValidFrom: Now.AddMinutes(-1), ValidUntil: Now.AddMinutes(1));

    private const string Instructions = "First synthetic rule.\nSecond synthetic rule.\nLast synthetic rule.";
    private static readonly AntigravitySubscriptionRunner.OfflineSettings Settings = new(
        "gemini-4-neon", "high", Instructions, id => id == "fixture" ? Instructions : null,
        "fixture-agent", [], []);

    private sealed class FixedClock(Func<DateTimeOffset>? utcNow = null) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow?.Invoke() ?? Now;
    }

    [Fact]
    public async Task RealLaunchIsUnconditionallyRefusedBeforeReadingTheTerminal()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => AntigravityInteractiveTurn.RunAsync(
            isTerminal: true, TextReader.Null, _ => throw new Exception("unexpected output")));
        Assert.StartsWith("antigravity_subscription_unqualified", error.Message);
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
            Run(Ready, requests, Eligible with
            { TrustedInstructions = instructions, ProSubscription = pro, CreditsOff = creditsOff, IncludedQuota = quota }));
        Assert.Empty(Methods(requests));
    }

    [Theory]
    [InlineData("different-account", false)]
    [InlineData("fixture-account", true)]
    [InlineData(null, false)]
    public async Task ChangedUnknownOrExpiredAccountProofSendsNoPrompt(string? account, bool expired)
    {
        using var requests = new StringWriter();
        var evidence = expired ? Eligible with { ValidUntil = Now } : Eligible;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(Ready, requests, evidence,
            currentAccount: () => account));
        Assert.Empty(Methods(requests));
    }

    [Fact]
    public async Task AccountChangeDuringSessionSetupSendsNoPrompt()
    {
        using var requests = new StringWriter();
        var checks = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(Ready, requests, Eligible,
            currentAccount: () => ++checks == 1 ? "fixture-account" : "different-account"));
        Assert.Equal(new[] { "initialize", "session/new" }, Methods(requests));
    }

    [Fact]
    public async Task ProofExpiringDuringSessionSetupSendsNoPrompt()
    {
        using var requests = new StringWriter();
        using var fromAgent = new StringReader(Ready);
        var checks = 0;
        var clock = new FixedClock(() => ++checks == 1 ? Now : Eligible.ValidUntil);
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunEntry(fromAgent, requests, Eligible,
            _ => { }, default, clock: clock));
        Assert.Equal(new[] { "initialize", "session/new" }, Methods(requests));
    }

    [Fact]
    public async Task NonInteractiveCallerDoesNotOpenTransport()
    {
        using var terminal = new StringReader("synthetic");
        await Assert.ThrowsAsync<InvalidOperationException>(() => AntigravityInteractiveTurn.RunAsync(
            isTerminal: false, terminal, _ => { }, () => throw new Exception("unexpected transport")));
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConfirmsTheSelectedModelAndEffortOnTheSameSession(bool matches)
    {
        using var requests = new StringWriter();
        static string Result(int id, string model, string effort) => JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id, result = new
            {
                sessionId = "fixture",
                configOptions = new[]
                {
                    new { id = "model", category = "model", type = "select", currentValue = model,
                        options = new[] { new { value = "gemini-4-carbon" } } },
                    new { id = "thinking", category = "thought_level", type = "select", currentValue = effort,
                        options = new[] { new { value = "low" } } },
                }
            }
        });
        var frames = string.Join('\n', Ready.Split('\n')[0], Result(2, "gemini-4-neon", "high"),
            Result(3, "gemini-4-carbon", "high"), Result(4, "gemini-4-carbon", matches ? "low" : "high"),
            End.Replace("\"id\":3", "\"id\":5"));
        var settings = Settings with { Model = "gemini-4-carbon", Effort = "low" };
        if (!matches)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => Run(frames, requests, Eligible, settings: settings));
            Assert.Equal(new[] { "initialize", "session/new", "session/set_config_option", "session/set_config_option" },
                Methods(requests));
            return;
        }
        Assert.Equal("end_turn", await Run(frames, requests, Eligible, settings: settings));
        Assert.Equal(new[] { "initialize", "session/new", "session/set_config_option", "session/set_config_option",
            "session/prompt" }, Methods(requests));
        using var model = JsonDocument.Parse(requests.ToString().Split('\n')[2]);
        using var effort = JsonDocument.Parse(requests.ToString().Split('\n')[3]);
        Assert.Equal("fixture", model.RootElement.GetProperty("params").GetProperty("sessionId").GetString());
        Assert.Equal("gemini-4-carbon", model.RootElement.GetProperty("params").GetProperty("value").GetString());
        Assert.Equal("fixture", effort.RootElement.GetProperty("params").GetProperty("sessionId").GetString());
        Assert.Equal("low", effort.RootElement.GetProperty("params").GetProperty("value").GetString());
    }

    [Fact]
    public async Task UnadvertisedConfiguredModelCannotSendInput()
    {
        using var requests = new StringWriter();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(Ready, requests, Eligible,
            settings: Settings with { Model = "gemini-unknown" }));
        Assert.Equal(new[] { "initialize", "session/new" }, Methods(requests));
    }

    [Fact]
    public async Task SendsFullInstructionsInTrustedMetadataAndNotInUserText()
    {
        using var requests = new StringWriter();
        var settings = Settings with { ObserveEffectiveInstructions = id =>
        {
            Assert.Equal("fixture", id);
            using var sent = JsonDocument.Parse(requests.ToString().Split('\n')[1]);
            return sent.RootElement.GetProperty("params").GetProperty("_meta").GetProperty("antigravity")
                .GetProperty("systemPrompt").GetProperty("append").GetString();
        } };
        Assert.Equal("end_turn", await Run(Ready + "\n" + End, requests, Eligible, settings: settings));
        using var prompt = JsonDocument.Parse(requests.ToString().Split('\n')[2]);
        Assert.Single(prompt.RootElement.GetProperty("params").GetProperty("prompt").EnumerateArray());
        Assert.DoesNotContain("synthetic rule", prompt.RootElement.GetRawText());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Stale instruction set")]
    [InlineData("First synthetic rule.")]
    public async Task MissingStaleOrTruncatedInstructionReadbackRefuses(string? observed)
    {
        using var requests = new StringWriter();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(Ready, requests, Eligible,
            settings: Settings with { ObserveEffectiveInstructions = _ => observed }));
        Assert.Equal(new[] { "initialize", "session/new" }, Methods(requests));
    }

    [Fact]
    public async Task UntrustedMcpOriginStopsBeforeWritingAnAgentBearer()
    {
        var token = AgentIdentityTokens.Mint(new byte[32], AgentIdentityTokens.PurposeAgent, Settings.AgentName);
        using var requests = new StringWriter();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(Ready, requests, Eligible, settings: Settings with
        {
            TrustedMcpOrigins = [new Uri("https://trusted.test")],
            McpServers = [new("fixture-server", new Uri("https://untrusted.test/mcp"), token)]
        }));
        Assert.Empty(requests.ToString());
    }

    [McpServerToolType]
    public sealed class FixtureTools
    {
        [McpServerTool(Name = "allowed")]
        public static string Allowed() => "fixture-tool-result";
        [McpServerTool(Name = "denied")]
        public static string Denied() => throw new InvalidOperationException("ungranted tool ran");
    }

    private sealed class FixtureGrants : IAgentGrantSource
    {
        public ValueTask<AgentGrantAnswer> GrantsOfAsync(string agent, CancellationToken ct) =>
            ValueTask.FromResult(new AgentGrantAnswer(true,
                agent == Settings.AgentName ? ["mcp__fixture-server__allowed"] : []));
    }

    [Fact]
    public async Task ConfiguredMcpBearerReachesTheIsolatedServerAndItsGrantFilter()
    {
        byte[] key = new byte[32];
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration["AgentIdentity:Key"] = Convert.ToBase64String(key).TrimEnd('=');
        builder.Services.AddAgentIdentity(builder.Configuration);
        builder.Services.AddSingleton<IAgentGrantSource, FixtureGrants>();
        builder.Services.AddMcpServer().WithHttpTransport().WithTools<FixtureTools>()
            .AddAgentToolAuthorization("fixture-server");
        await using var app = builder.Build();
        app.UseAgentIdentity(c => c.Request.Path == "/mcp");
        app.MapMcp("/mcp");
        await app.StartAsync();

        var endpoint = new Uri("https://trusted.test/mcp");
        using var requests = new StringWriter();
        var settings = Settings with
        {
            TrustedMcpOrigins = [new Uri("https://trusted.test")],
            McpServers = [new("fixture-server", endpoint,
                AgentIdentityTokens.Mint(key, AgentIdentityTokens.PurposeAgent, Settings.AgentName))]
        };
        Assert.Equal("end_turn", await Run(Ready + "\n" + End, requests, Eligible, settings: settings));
        using var sent = JsonDocument.Parse(requests.ToString().Split('\n')[1]);
        var server = Assert.Single(sent.RootElement.GetProperty("params").GetProperty("mcpServers").EnumerateArray());
        Assert.Equal("http", server.GetProperty("type").GetString());
        var header = Assert.Single(server.GetProperty("headers").EnumerateArray());
        // A synthetic ACP peer consumes the wire request; the server/filter and client are real.
        await using var client = await McpClient.CreateAsync(new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri(server.GetProperty("url").GetString()!), TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string>
                {
                    [header.GetProperty("name").GetString()!] = header.GetProperty("value").GetString()!
                },
            },
            new HttpClient(app.GetTestServer().CreateHandler()), ownsHttpClient: true));
        var allowed = await client.CallToolAsync("allowed");
        Assert.NotEqual(true, allowed.IsError);
        Assert.Equal("fixture-tool-result", Assert.IsType<TextContentBlock>(Assert.Single(allowed.Content)).Text);
        var denied = await client.CallToolAsync("denied");
        Assert.True(denied.IsError);
        Assert.Contains(AgentToolAuthorization.NotGrantedCode,
            Assert.IsType<TextContentBlock>(Assert.Single(denied.Content)).Text);
    }

    [Fact]
    public async Task PermissionBeforeInputIsCancelledWithoutSendingPrompt()
    {
        using var requests = new StringWriter();
        const string input = """
            {"jsonrpc":"2.0","id":1,"result":{"protocolVersion":1,"agentCapabilities":{"_meta":{"antigravity":{"systemPrompt":{"append":true}}},"mcpCapabilities":{"http":true}}}}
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
            Assert.Equal("end_turn", await RunEntry(child.StandardOutput, child.StandardInput,
                Eligible, chunks.Add, deadline.Token));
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
        CancellationToken cancellation = default, Func<string?>? currentAccount = null,
        AntigravitySubscriptionRunner.OfflineSettings? settings = null) =>
        RunEntry(new StringReader(input), requests, evidence, onText ?? (_ => { }), cancellation, currentAccount, settings: settings);

    private static Task<string> RunEntry(TextReader fromAgent, TextWriter toAgent,
        AntigravitySubscriptionRunner.OfflineEvidence evidence, Action<string> onText,
        CancellationToken cancellation, Func<string?>? currentAccount = null, TimeProvider? clock = null,
        AntigravitySubscriptionRunner.OfflineSettings? settings = null) =>
        AntigravityInteractiveTurn.RunAsync(isTerminal: true, new StringReader("synthetic\nnot a second turn"),
            onText, () => new(fromAgent, toAgent, evidence, currentAccount ?? (() => "fixture-account"),
                "/synthetic", clock ?? Clock, settings ?? Settings), cancellation);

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
