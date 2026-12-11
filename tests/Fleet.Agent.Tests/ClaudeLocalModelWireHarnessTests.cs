using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Fleet.Agent.Configuration;
using Fleet.Agent.Models;
using Fleet.Agent.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Fleet.Agent.Tests.Harness;
using Fleet.Shared;

namespace Fleet.Agent.Tests;

/// <summary>
/// #349: <c>tests/claude-local-wire/run.sh</c> proves what the pinned CLI sends for each row of its
/// ROWS table. That proof only covers the agent if every row's <c>--effort</c> value and
/// <c>CLAUDE_CODE_EXTRA_BODY</c> are exactly what <see cref="ClaudeLocalModel"/> produces for the
/// row's Effort, so this pins the two to each other.
/// </summary>
public class ClaudeLocalModelWireHarnessTests
{
    private sealed record Row(string Label, string Effort, string Flag, string ExtraBody);

    [Fact]
    public void Every_local_effort_value_has_a_row()
    {
        var efforts = Rows().Select(r => r.Effort).ToHashSet();

        Assert.Contains("null", efforts);
        foreach (var level in ClaudeLocalModel.ThinkingLevels)
            Assert.Contains(level, efforts);
    }

    [Fact]
    public void Each_row_uses_the_flag_and_extra_body_the_agent_sends()
    {
        foreach (var row in Rows().Where(r => r.Effort != "-"))
        {
            var effort = row.Effort == "null" ? null : row.Effort;

            Assert.True((ClaudeLocalModel.EffortArgument(effort) ?? "none") == row.Flag,
                $"row {row.Label}: harness passes --effort {row.Flag}, the agent passes {ClaudeLocalModel.EffortArgument(effort) ?? "none"}");

            var extra = ClaudeLocalModel.BuildEnvironment("http://inference-host:11434", "tag", effort)
                .Where(e => e.Key == "CLAUDE_CODE_EXTRA_BODY")
                .Select(e => e.Value)
                .SingleOrDefault() ?? "none";
            Assert.True(extra == row.ExtraBody,
                $"row {row.Label}: harness sets CLAUDE_CODE_EXTRA_BODY={row.ExtraBody}, the agent sets {extra}");
        }
    }

    [Fact]
    public async Task Native_BudgetCompletesPinnedTurn()
    {
        var listen = new TcpListener(IPAddress.Loopback, 0);
        listen.Start();
        var port = ((IPEndPoint)listen.LocalEndpoint).Port;
        listen.Stop();
        var origin = $"http://127.0.0.1:{port}";
        using var stub = new HttpListener();
        stub.Prefixes.Add(origin + "/");
        stub.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var requests = 0;
        var serving = Task.Run(async () =>
        {
            while (true)
            {
                var ctx = await stub.GetContextAsync().WaitAsync(timeout.Token);
                using var response = ctx.Response;
                if (ctx.Request.Url?.AbsolutePath != "/v1/messages")
                {
                    response.StatusCode = 404;
                    continue;
                }
                Interlocked.Increment(ref requests);
                using var reader = new StreamReader(ctx.Request.InputStream);
                var body = await reader.ReadToEndAsync(timeout.Token);
                using var payload = System.Text.Json.JsonDocument.Parse(body);
                var stream = payload.RootElement.TryGetProperty("stream", out var setting) && setting.GetBoolean();
                response.ContentType = stream ? "text/event-stream" : "application/json";
                var text = stream ? StreamedAnswer : SingleAnswer;
                await response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(text), timeout.Token);
            }
        });

        try
        {
            var baseline = await RunAsync(null);
            var tuned = await RunAsync("# native-v1\n--max-budget-usd=1");
            Assert.Equal(baseline, tuned);
            Assert.True(requests >= 2);
        }
        finally
        {
            await timeout.CancelAsync();
            try { await serving; } catch (OperationCanceledException) { }
        }

        async Task<(string? Final, int Count)> RunAsync(string? draft)
        {
            var directory = Directory.CreateTempSubdirectory("claude-native-wire-");
            try
            {
                var options = Options.Create(new AgentOptions
                {
                    Name = "agent1", Role = "test", WorkDir = directory.FullName, Provider = "claude",
                    Model = "claude-sonnet-4-6", AnthropicBaseUrl = origin, Effort = "off",
                });
                var harness = new AgentHarness(options.Value, key => key switch
                {
                    HarnessExtra.NativePlanStateEnv => HarnessExtra.NativePlanState("claude", draft),
                    HarnessExtra.NativeOverridesEnv => draft,
                    _ => null,
                }, NullLogger<AgentHarness>.Instance);
                await using var executor = new ClaudeExecutor(options, NullLogger<ClaudeExecutor>.Instance,
                    new PromptBuilder(options, NullLogger<PromptBuilder>.Instance), harness);
                var starts = 0;
                executor.ProcessStarter = psi =>
                {
                    starts++;
                    Assert.False(psi.Environment.ContainsKey(HarnessExtra.NativePlanStateEnv));
                    Assert.False(psi.Environment.ContainsKey(HarnessExtra.NativeOverridesEnv));
                    if (draft is not null)
                    {
                        Assert.Equal("", psi.Arguments);
                        Assert.Equal(new[] { "--max-budget-usd", "1" }, psi.ArgumentList.TakeLast(2));
                        Assert.Equal(1, psi.ArgumentList.Count(a => a == "--output-format"));
                        Assert.Equal(1, psi.ArgumentList.Count(a => a == "--input-format"));
                        Assert.Equal(1, psi.ArgumentList.Count(a => a == "--verbose"));
                    }
                    // Copy only keys generated by the production local harness. None come from
                    // the invoking machine's credential, proxy or model environment.
                    var child = harness.Plan!.ClaudeEnv!.Select(p => (p.Key, Value: psi.Environment[p.Key])).ToArray();
                    psi.Environment.Clear();
                    psi.Environment["PATH"] = Environment.GetEnvironmentVariable("PATH");
                    psi.Environment["HOME"] = directory.FullName;
                    foreach (var (key, value) in child) psi.Environment[key] = value;
                    return Process.Start(psi);
                };
                var events = new List<AgentProgress>();
                await foreach (var progress in executor.ExecuteAsync("synthetic test prompt", ct: timeout.Token))
                    events.Add(progress);
                Assert.Equal(1, starts);
                var final = Assert.Single(events, e => e.FinalResult is not null);
                Assert.False(final.IsErrorResult, final.FinalResult);
                Assert.Equal("synthetic reply", final.FinalResult);
                return (final.FinalResult, events.Count);
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        }
    }

    private const string SingleAnswer = """
        {"id":"msg_stub","type":"message","role":"assistant","model":"claude-sonnet-4-6","content":[{"type":"text","text":"synthetic reply"}],"stop_reason":"end_turn","stop_sequence":null,"usage":{"input_tokens":1,"output_tokens":1}}
        """;

    private const string StreamedAnswer = """
        event: message_start
        data: {"type":"message_start","message":{"id":"msg_stub","type":"message","role":"assistant","model":"claude-sonnet-4-6","content":[],"stop_reason":null,"stop_sequence":null,"usage":{"input_tokens":1,"output_tokens":0}}}

        event: content_block_start
        data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"synthetic reply"}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":0}

        event: message_delta
        data: {"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null},"usage":{"output_tokens":1}}

        event: message_stop
        data: {"type":"message_stop"}

        """ + "\n";

    private static List<Row> Rows()
    {
        var lines = File.ReadAllLines(RepoPaths.Resolve("tests/claude-local-wire/run.sh"));
        var begin = Array.IndexOf(lines, "# rows:begin");
        var end = Array.IndexOf(lines, "# rows:end");
        Assert.True(begin >= 0 && end > begin, "run.sh has lost its '# rows:begin' / '# rows:end' markers");

        var rows = lines[(begin + 1)..end]
            .Select(l => l.Trim())
            .Where(l => l.StartsWith('\'') && l.EndsWith('\''))
            .Select(l => l.Trim('\'').Split('|'))
            .Select(c => new Row(c[0], c[1], c[2], c[3]))
            .ToList();
        Assert.NotEmpty(rows);
        return rows;
    }
}
