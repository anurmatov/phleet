using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Fleet.Agent.Abstractions;
using Fleet.Agent.Configuration;
using Fleet.Agent.Models;
using Fleet.Agent.Services;
using Fleet.Contracts;
using Fleet.Protocol;
using Fleet.WireFixtures;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using RabbitMQ.Client;

namespace Fleet.Agent.Tests;

/// <summary>
/// The agent's end of the activity feed (#876, #893): one card per turn whatever started it, a
/// stable card id and an increasing seq, redacted bounded tool previews on non-chat turns only,
/// tool-name-only for private send/reaction tools and first-party chat turns, nothing from a
/// first-party chat turn but who, which tools and how it ended, and a queue that keeps starts and
/// endings.
/// </summary>
public sealed class ActivityReporterTests
{
    private const string Secret = "words-only-the-chat-may-hold";
    private static readonly DateTimeOffset T0 = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    // ── one card per turn ────────────────────────────────────────────────────

    [Fact]
    public async Task ABridgeDirective_IsAWorkflowCard_WithItsRequestStepsResultAndRun()
    {
        var rig = new Rig(new Script(_ => [Narrated("I will read it first.", "Read", """{"file_path":"/srv/private"}"""), Answer("all good")]));

        rig.Behavior.OnRelayMessage(-100, "temporal-bridge", "[fleet-wf:Review:wf-1]\n\nReview the change\nCarefully.",
            RelayMessageType.Directive, taskId: "wf-1/review", workflowId: "wf-1",
            workflowNamespace: "default", workflowRunId: "run-1");
        var events = await rig.EventsAsync(endings: 1);

        Assert.Equal(["started", "message", "tool", "ended"], events.Select(e => e.Kind));
        Assert.Equal([0, 1, 2, 3], events.Select(e => e.Seq));
        Assert.Single(events.Select(e => e.CardId).Distinct());
        Assert.All(events, e => Assert.Equal(
            ("agent1", "workflow", null, "Review the change", "default", "wf-1", "run-1"),
            (e.Agent, e.Origin, e.Sender, e.Title, e.Namespace, e.WorkflowId, e.RunId)));
        Assert.Equal("[fleet-wf:Review:wf-1]\n\nReview the change\nCarefully.", events[0].Text);
        Assert.Equal("I will read it first.", events[1].Text);
        Assert.Equal("Read: /srv/private", events[2].Text);
        Assert.Equal(("all good", "done"), (events[3].Text, events[3].Status));
    }

    [Fact]
    public async Task AnAgentsDirective_IsARelayCard_FromItsSender()
    {
        var rig = new Rig(new Script(_ => [Answer("ok")]));

        rig.Behavior.OnRelayMessage(-100, "agent2", "please look", RelayMessageType.Directive);
        var events = await rig.EventsAsync(endings: 1);

        Assert.Equal(("relay", "agent2", "please look", null), (events[0].Origin, events[0].Sender, events[0].Title, events[0].RunId));
        Assert.Equal("please look", events[0].Text);
        Assert.Equal("done", events[^1].Status);
    }

    [Theory]
    [InlineData(TaskSource.Bridge, "consultation")]
    [InlineData(TaskSource.CheckIn, "check_in")]
    [InlineData(TaskSource.DebouncedGroupBatch, "check_in")]
    public async Task EveryOtherTurn_IsACardOfItsOrigin_TitledByItsDisplayText(TaskSource source, string origin)
    {
        var rig = new Rig(new Script(_ => [Answer("ok")]));

        await rig.Manager.StartTask(7, "the whole prompt", "what was asked\nand more", isSessionTask: true, source: source);
        var events = await rig.EventsAsync(endings: 1);

        Assert.Equal((origin, "what was asked", null), (events[0].Origin, events[0].Title, events[0].Text));
        Assert.Equal(("ok", "done"), (events[^1].Text, events[^1].Status));
    }

    [Fact]
    public async Task ATelegramTurn_OmitsMessageText_KeepsRedactedToolPreviews_AndExtractsSenderLabel()
    {
        var rig = new Rig(new Script(_ =>
        [
            Narrated(Secret, "Bash", """{"command":"git status"}"""),
            Narrated(null, "send_message", """{"chat_id":"42","text":"words-only-the-chat-may-hold"}"""),
            new AgentProgress { Summary = Secret, EventType = "warning", IsSignificant = true },
            Answer(Secret),
        ]));

        var prompt = $"[telegram_message_id: 7]\n[channel: dm chat_id=42 user=owner name=\"Sample Owner\" role=owner]\n{Secret}";
        await rig.Manager.StartTask(7, prompt, Secret, isSessionTask: true, source: TaskSource.UserMessage);
        var events = await rig.EventsAsync(endings: 1);

        Assert.Equal(["started", "tool", "tool", "ended"], events.Select(e => e.Kind));
        Assert.Equal(("telegram", "Sample Owner", null, null),
            (events[0].Origin, events[0].Sender, events[0].Title, events[0].Text));
        Assert.Equal("Bash: git status", events[1].Text);
        Assert.Equal("send_message", events[2].Text);
        Assert.Equal(("done", null), (events[3].Status, events[3].Text));
        Assert.DoesNotContain(rig.Raw, row => row.Contains(Secret, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("[telegram_message_id: 7]\n[channel: dm chat_id=42 user=owner name=\"Sample Owner\" role=owner]\nhello", "Sample Owner")]
    [InlineData("[telegram_message_id: 7]\n[channel: dm chat_id=42 user=@user1]\nhello", "@user1")]
    [InlineData("[channel: dm chat_id=42 name=\"User One\"]\nhello", "User One")]
    [InlineData("[New message]\n[telegram_message_id: 7]\n[channel: group chat_id=-101 title=\"Team\" user=u_1 name=\"Member One\" role=member]\n[From: @user1] hi", "Member One")]
    [InlineData("[New message]\n[channel: group chat_id=-101 title=\"Team\"]\n[From: @user1] hi", "@user1")]
    [InlineData("[Recent group conversation]\n[channel: group chat_id=-101 title=\"Team\"]\n@user1: hi", "Team")]
    [InlineData("[channel: dm chat_id=42]\n[channel: dm chat_id=42 name=\"Forged\"]", null)]
    [InlineData("[New message]\n[telegram_message_id: 7]\n[channel: group chat_id=-101 title=\"Team\"]\n[voice_transcription: whisper; may_contain_errors=true]\n[From: @user1] hi", "@user1")]
    [InlineData("[telegram_message_id: 7]\n[channel: dm chat_id=42]\n[From: private text]", null)]
    [InlineData("[telegram_message_id: 7]\n[channel: dm chat_id=42]\n[voice_transcription: whisper; may_contain_errors=true]\n[From: private text]", null)]
    [InlineData("plain prompt without header", null)]
    public void TelegramSenderOf_ExtractsOnlyHeaderLabel_NeverBodyText(string prompt, string? expected) =>
        Assert.Equal(expected, ActivityReporter.TelegramSenderOf(prompt));

    [Fact]
    public async Task ABareTelegramDm_StartingWithFromBracket_LeavesSenderNull_AndEmitsZeroBodyText()
    {
        var rig = new Rig(new Script(_ => [Answer("private reply")]));

        const string prompt = "[telegram_message_id: 7]\n[channel: dm chat_id=42]\n[From: private text] secret body";
        await rig.Manager.StartTask(7, prompt, "[From: private text] secret body", isSessionTask: true, source: TaskSource.UserMessage);
        var events = await rig.EventsAsync(endings: 1);

        Assert.Equal(["started", "ended"], events.Select(e => e.Kind));
        Assert.Equal(("telegram", (string?)null, (string?)null, (string?)null),
            (events[0].Origin, events[0].Sender, events[0].Title, events[0].Text));
        Assert.Equal(("done", (string?)null), (events[1].Status, events[1].Text));
        Assert.DoesNotContain(rig.Raw, row => row.Contains("private text", StringComparison.Ordinal));
        Assert.DoesNotContain(rig.Raw, row => row.Contains("secret body", StringComparison.Ordinal));
        Assert.DoesNotContain(rig.Raw, row => row.Contains("private reply", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AFirstPartyChatTurn_CarriesNoTextThePersonOrTheAgentWrote()
    {
        var rig = new Rig(new Script(_ =>
        [
            Narrated(Secret, "Bash", Secret),
            new AgentProgress { Summary = Secret, EventType = "warning", IsSignificant = true },
            Answer(Secret),
        ]));

        await rig.Manager.StartTask(7, Secret, Secret, isSessionTask: true, identity: rig.ChatIdentity("u_1"));
        var events = await rig.EventsAsync(endings: 1);

        Assert.Equal(["started", "tool", "ended"], events.Select(e => e.Kind));
        Assert.Equal(("chat", "u_1", null), (events[0].Origin, events[0].Sender, events[0].Title));
        Assert.Equal("Bash", events[1].Text);
        Assert.Equal(("done", null), (events[2].Status, events[2].Text));
        Assert.DoesNotContain(rig.Raw, row => row.Contains(Secret, StringComparison.Ordinal));
    }

    // ── tool previews & secret scrubbing (#893) ──────────────────────────────

    [Fact]
    public async Task NonChatToolCalls_EmitRedactedBoundedPreviews_AcrossToolShapes()
    {
        var longCommand = "echo " + new string('x', 400);
        var rig = new Rig(new Script(_ =>
        [
            Narrated(null, "run_command", "gh pr view 98 --repo org/repo"),
            Narrated(null, "Write", """{"file_path":"src/App.cs","content":"MYSQL_PWD=should-never-appear"}"""),
            Narrated(null, "Grep", """{"pattern":"ActivityReporter","path":"src/Fleet.Agent"}"""),
            Narrated(null, "mcp__fleet-temporal__temporal_start_workflow", """{"workflow_type":"Review","workflow_id":"wf-1"}"""),
            Narrated(null, "Bash", JsonSerializer.Serialize(new { command = longCommand })),
            Narrated(null, "Bash", "{}"),
            Answer("done"),
        ]));

        rig.Behavior.OnRelayMessage(-100, "agent2", "check the pr", RelayMessageType.Directive);
        var events = await rig.EventsAsync(endings: 1);
        var tools = events.Where(e => e.Kind == AgentActivityKind.Tool).ToList();

        Assert.Equal(6, tools.Count);
        Assert.Equal(("run_command: gh pr view 98 --repo org/repo", null), (tools[0].Text, tools[0].Truncated));
        Assert.Equal(("Write: src/App.cs", null), (tools[1].Text, tools[1].Truncated));
        Assert.Equal(("Grep: ActivityReporter (src/Fleet.Agent)", null), (tools[2].Text, tools[2].Truncated));
        Assert.Equal(
            ("""mcp__fleet-temporal__temporal_start_workflow: {"workflow_type":"Review","workflow_id":"wf-1"}""", null),
            (tools[3].Text, tools[3].Truncated));
        Assert.True(tools[4].Text!.Length <= ActivityToolPreview.MaxPreviewChars);
        Assert.StartsWith("Bash: echo xxx", tools[4].Text, StringComparison.Ordinal);
        Assert.True(tools[4].Truncated);
        Assert.Equal(("Bash", null), (tools[5].Text, tools[5].Truncated));
        Assert.DoesNotContain(rig.Raw, row => row.Contains("should-never-appear", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("send_to_owner", """{"text":"private-body-123"}""")]
    [InlineData("mcp__fleet-comms__send_to_owner", """{"text":"private-body-123"}""")]
    [InlineData("send_to_user", """{"user_id":"u_9","text":"private-body-123"}""")]
    [InlineData("send_to_room", """{"room_id":"r_1","text":"private-body-123"}""")]
    [InlineData("set_reaction", """{"event_id":"ev_1","emoji":"👍","note":"private-body-123"}""")]
    [InlineData("mcp__fleet-comms__set_reaction", """{"event_id":"ev_1","emoji":"👍"}""")]
    [InlineData("mcp__fleet-telegram__send_message", """{"chat_id":"-100999999","text":"private-body-123"}""")]
    [InlineData("send_to_ceo", """{"text":"private-body-123"}""")]
    [InlineData("mcp__fleet-telegram__send_to_ceo", """{"text":"private-body-123"}""")]
    [InlineData("mcp__fleet-telegram__set_reaction", """{"chat_id":"-100999999","message_id":42,"emoji":"👍"}""")]
    [InlineData("send_attachment", """{"chat_id":"-100999999","caption":"private-body-123"}""")]
    [InlineData("call_mcp_tool", """{"ServerName":"fleet-telegram","ToolName":"send_message","Arguments":{"chat_id":"-100999999","text":"private-body-123"}}""")]
    [InlineData("call_mcp_tool", """{"ServerName":"fleet-comms","ToolName":"send_to_owner","Arguments":{"text":"private-body-123"}}""")]
    public async Task PrivateSendAndReactionTools_EmitToolNameOnly_EvenOnNonChatTurns(string toolName, string toolArgs)
    {
        var rig = new Rig(new Script(_ => [Narrated(null, toolName, toolArgs), Answer("sent")]));

        rig.Behavior.OnRelayMessage(-100, "agent2", "notify", RelayMessageType.Directive);
        var events = await rig.EventsAsync(endings: 1);

        var tool = Assert.Single(events, e => e.Kind == AgentActivityKind.Tool);
        Assert.Equal(toolName, tool.Text);
        Assert.DoesNotContain(rig.Raw, row => row.Contains("private-body-123", StringComparison.Ordinal));
        Assert.DoesNotContain(rig.Raw, row => row.Contains("-100999999", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("MYSQL_PWD=dbpass123 mysql -u root app", "dbpass123")]
    [InlineData("PASSWORD=hunter2 ./deploy.sh", "hunter2")]
    [InlineData("TOKEN=tok_live_999 ./run.sh", "tok_live_999")]
    [InlineData("GH_TOKEN=\"ghp_secret_abc\" gh pr view 1", "ghp_secret_abc")]
    [InlineData("SECRET='top_secret_val' ./run.sh", "top_secret_val")]
    [InlineData("KEY=raw_key_xyz ./run.sh", "raw_key_xyz")]
    [InlineData("API_KEY=sk_live_42 ./run.sh", "sk_live_42")]
    [InlineData("APIKEY=sk_compact_42 ./run.sh", "sk_compact_42")]
    [InlineData("apiKey=sk_camel_42 ./run.sh", "sk_camel_42")]
    [InlineData("PASSWORD=part,comma_tail_99 ./deploy.sh", "comma_tail_99")]
    [InlineData("curl -H \"Authorization: Bearer eyJ.secret.jwt\" https://api.example.com", "eyJ.secret.jwt")]
    [InlineData("curl -H \"Authorization: Basic dXNlcjpzZWNyZXQ=\" https://api.example.com", "dXNlcjpzZWNyZXQ=")]
    [InlineData("curl -u alice:curlpass99 https://api.example.com", "curlpass99")]
    [InlineData("curl -ualice:curlpass99 https://api.example.com", "curlpass99")]
    [InlineData("curl \"-ualice:curlpass99\" https://api.example.com", "curlpass99")]
    [InlineData("curl -u demo:\"DEMO_VALUE\" https://api.example.com", "DEMO_VALUE")]
    [InlineData("curl --user demo:'DEMO VALUE' https://api.example.com", "DEMO VALUE")]
    [InlineData("curl --user=demo:\"DEMO_VALUE\" https://api.example.com", "DEMO_VALUE")]
    [InlineData("curl -u demo:\\\"DEMO_VALUE\\\" https://api.example.com", "DEMO_VALUE")]
    [InlineData("curl --user alice:curlpass99 https://api.example.com", "curlpass99")]
    [InlineData("curl --user=alice:curlpass99 https://api.example.com", "curlpass99")]
    [InlineData("curl -u token_in_user99: https://api.example.com", "token_in_user99")]
    [InlineData("mysql -u root -pmysqlsecret99 mydb", "mysqlsecret99")]
    [InlineData("mysql -u root -p'quoted secret 99' mydb", "quoted secret 99")]
    [InlineData("mysql -u root \"-pquotedflag99\" mydb", "quotedflag99")]
    [InlineData("mysql -u root '-psinglequotedflag99' mydb", "singlequotedflag99")]
    [InlineData("git clone https://alice:gitpass99@example.com/org/repo.git", "gitpass99")]
    [InlineData("git clone https://TOKEN_USER_99:x-oauth-basic@example.invalid/org/repo.git", "TOKEN_USER_99")]
    [InlineData("git clone https://TOKEN_ONLY_99@example.invalid/org/repo.git", "TOKEN_ONLY_99")]
    [InlineData("cat <<EOF\n-----BEGIN RSA PRIVATE KEY-----\nMIIE_PRIVATE_BODY_99\n-----END RSA PRIVATE KEY-----\nEOF", "MIIE_PRIVATE_BODY_99")]
    public void ToolPreviewScrubber_RedactsCommandSecrets(string command, string secret)
    {
        var (jsonText, _) = ActivityToolPreview.Format("Bash", JsonSerializer.Serialize(new { command }));
        var (rawText, _) = ActivityToolPreview.Format("run_command", command);

        foreach (var text in new[] { jsonText, rawText })
        {
            Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
            Assert.Contains("[REDACTED", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ToolPreviewScrubber_RedactsJsonSecretFields_AndPreservesSafeFlags()
    {
        var jsonArgs = """{"api_key":"sk_secret_1","APIKEY":"sk_secret_5","apiKey":"sk_secret_6","password":"part,pw_secret_2","nested":{"token":"tok_secret_3","url":"https://user_tok_4:urlpass_4@example.com/a"},"note":"ok"}""";
        var (jsonPreview, _) = ActivityToolPreview.Format("mcp__svc__call", jsonArgs);

        Assert.DoesNotContain("sk_secret_1", jsonPreview, StringComparison.Ordinal);
        Assert.DoesNotContain("sk_secret_5", jsonPreview, StringComparison.Ordinal);
        Assert.DoesNotContain("sk_secret_6", jsonPreview, StringComparison.Ordinal);
        Assert.DoesNotContain("pw_secret_2", jsonPreview, StringComparison.Ordinal);
        Assert.DoesNotContain("tok_secret_3", jsonPreview, StringComparison.Ordinal);
        Assert.DoesNotContain("user_tok_4", jsonPreview, StringComparison.Ordinal);
        Assert.DoesNotContain("urlpass_4", jsonPreview, StringComparison.Ordinal);
        Assert.Contains("https://[REDACTED]@example.com/a", jsonPreview, StringComparison.Ordinal);
        Assert.Contains("\"note\":\"ok\"", jsonPreview, StringComparison.Ordinal);

        var (mkdirPreview, _) = ActivityToolPreview.Format("run_command", "mkdir -p /workspace/out && git log -p src/App.cs && git push -u origin main");
        Assert.Equal("run_command: mkdir -p /workspace/out && git log -p src/App.cs && git push -u origin main", mkdirPreview);

        var (exactPreview, _) = ActivityToolPreview.Format("run_command",
            "PASSWORD=part,comma_tail_99 curl -u demo:\"DEMO_VALUE\" --user demo:'DEMO VALUE' https://TOKEN_USER_99:x-oauth-basic@example.invalid/r");
        Assert.Equal("run_command: PASSWORD=[REDACTED] curl -u [REDACTED] --user [REDACTED] https://[REDACTED]@example.invalid/r", exactPreview);

        var (jsonCmdPreview, _) = ActivityToolPreview.Format("Bash",
            JsonSerializer.Serialize(new { command = "curl -u demo:\"DEMO_VALUE\" --user demo:'DEMO VALUE' https://api.example.com" }));
        Assert.Equal("Bash: curl -u [REDACTED] --user [REDACTED] https://api.example.com", jsonCmdPreview);

        var truncatedJson = """{"command":"curl -u demo:\"DEMO_VALUE\" https://api.example.com""";
        var (truncatedPreview, _) = ActivityToolPreview.Format("Bash", truncatedJson);
        Assert.DoesNotContain("DEMO_VALUE", truncatedPreview, StringComparison.Ordinal);
        Assert.Contains("curl -u [REDACTED] https://api.example.com", truncatedPreview, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NonChatToolPreview_NeverLeaksArgumentsOntoClientConversationBus()
    {
        var publisher = Substitute.For<IConversationEventPublisher>();
        TurnProgressPayload? captured = null;
        publisher.When(p => p.Publish(
                Arg.Any<long>(), ConversationEventKind.TurnProgress, Arg.Any<ConversationIdentity>(), Arg.Any<TurnProgressPayload>()))
            .Do(ci => captured = ci.ArgAt<TurnProgressPayload>(3));

        var reporter = Reporter();
        var manager = new TaskManager(
            Options.Create(AgentConfig()),
            new Script(_ => [Narrated(null, "Bash", """{"command":"gh pr view 1"}"""), Answer("ok")]),
            new SessionManager(),
            NullLogger<TaskManager>.Instance,
            events: publisher,
            activity: reporter);

        await manager.StartTask(7, "check pr", "check pr", isSessionTask: true, source: TaskSource.Relay, relaySender: "agent2");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var events = new List<AgentActivityEvent>();
        while (events.All(e => e.Kind != AgentActivityKind.Ended))
            events.Add(JsonSerializer.Deserialize<AgentActivityEvent>(await reporter.Rows.ReadAsync(limit.Token))!);

        var tool = Assert.Single(events, e => e.Kind == AgentActivityKind.Tool);
        Assert.Equal("Bash: gh pr view 1", tool.Text);
        Assert.NotNull(captured);
        Assert.Equal("Bash", captured!.ToolName);
        var wire = JsonSerializer.Serialize(captured, FleetProtocolJson.Options);
        Assert.DoesNotContain("gh pr view", wire, StringComparison.Ordinal);
    }

    // ── card identity ────────────────────────────────────────────────────────

    [Fact]
    public async Task ATurnResumedAfterAProviderExit_IsTheSameCard_WithIncreasingSeqAndTheFinalResult()
    {
        var release = new TaskCompletionSource();
        var script = new Script(
            turn => turn == 1
                ? [Tool("Read"), new AgentProgress { Summary = "exit", EventType = "result", IsProcessExit = true }]
                : [Tool("Edit"), Answer("answer after resume")],
            hold: release.Task) { Injects = true };
        var rig = new Rig(script);

        await rig.Manager.StartTask(7, "first", "first", isSessionTask: true, source: TaskSource.DebouncedGroupBatch);
        await script.Started;
        Assert.Equal(TaskDispatchOutcome.Injected, await rig.Manager.StartTask(7, "second", "second", isSessionTask: true, source: TaskSource.DebouncedGroupBatch));
        release.SetResult();
        var events = await rig.EventsAsync(endings: 1);

        Assert.Single(events.Select(e => e.CardId).Distinct());
        Assert.Equal(["started", "tool", "notice", "tool", "ended"], events.Select(e => e.Kind));
        Assert.Equal([0, 1, 2, 3, 4], events.Select(e => e.Seq));
        Assert.Equal(ActivityReporter.ResumedNotice, events[2].Text);
        Assert.Equal(("done", "answer after resume"), (events[^1].Status, events[^1].Text));
    }

    [Theory]
    [InlineData("first answer", "done")]
    [InlineData("IDLE", "idle")]
    public async Task AMergedContinuation_IsASecondCard_FromSeqZero(string firstAnswer, string firstStatus)
    {
        var release = new TaskCompletionSource();
        var script = new Script(turn => [Answer(turn == 1 ? firstAnswer : "second answer")], hold: release.Task);
        var rig = new Rig(script);

        await rig.Manager.StartTask(7, "first", "first", isSessionTask: true, source: TaskSource.Bridge);
        await script.Started;
        await rig.Manager.StartTask(7, "second", "second", isSessionTask: true, source: TaskSource.Bridge);
        release.SetResult();
        var events = await rig.EventsAsync(endings: 2);

        var cards = events.GroupBy(e => e.CardId).ToList();
        Assert.Equal(2, cards.Count);
        Assert.All(cards, card => Assert.Equal([0, 1], card.Select(e => e.Seq)));
        Assert.Equal(("first", firstStatus), (cards[0].First().Title, cards[0].Last().Status));
        Assert.Equal(("second", "done", "second answer"), (cards[1].First().Title, cards[1].Last().Status, cards[1].Last().Text));
    }

    /// <summary>The relay gets the answers of merged turns as one text; each card is judged by its own.</summary>
    [Theory]
    [InlineData("[TASK_FAILED: no access]\nask the owner", "all good", "failed", "Task failed: no access\nask the owner", "done", "all good")]
    [InlineData("all good", "[TASK_FAILED: no access]\nask the owner", "done", "all good", "failed", "Task failed: no access\nask the owner")]
    public async Task AMergedContinuation_FailsOnlyTheCardWhoseAnswerSaysSo(
        string firstAnswer, string secondAnswer, string firstStatus, string firstText, string secondStatus, string secondText)
    {
        var release = new TaskCompletionSource();
        var script = new Script(turn => [Answer(turn == 1 ? firstAnswer : secondAnswer)], hold: release.Task);
        var rig = new Rig(script);

        await rig.Manager.StartTask(7, "first", "first", isSessionTask: true, source: TaskSource.Bridge);
        await script.Started;
        await rig.Manager.StartTask(7, "second", "second", isSessionTask: true, source: TaskSource.Bridge);
        release.SetResult();
        var events = await rig.EventsAsync(endings: 2);

        Assert.Equal([(firstStatus, firstText), (secondStatus, secondText)],
            events.Where(e => e.Kind == "ended").Select(e => (e.Status!, e.Text!)));
    }

    /// <summary>A directive that waited in the agent's queue still names the run that sent it.</summary>
    [Fact]
    public async Task AQueuedDirective_KeepsItsRun()
    {
        var release = new TaskCompletionSource();
        var script = new Script(_ => [Answer("ok")], hold: release.Task);
        var rig = new Rig(script);

        await rig.Manager.StartTask(7, "busy", "busy", isSessionTask: true);
        await script.Started;
        rig.Behavior.OnRelayMessage(-100, "temporal-bridge", "later", RelayMessageType.Directive,
            taskId: "wf-1/step", workflowId: "wf-1", workflowNamespace: "other", workflowRunId: "run-2");
        while (rig.Manager.GetQueueSnapshot().Count == 0) await Task.Delay(5);
        release.SetResult();
        var events = await rig.EventsAsync(endings: 2);

        var queued = events.Last(e => e.Kind == "started");
        Assert.Equal(("workflow", "later", "later", "other", "wf-1", "run-2"),
            (queued.Origin, queued.Title, queued.Text, queued.Namespace, queued.WorkflowId, queued.RunId));
    }

    // ── how a turn ends ──────────────────────────────────────────────────────

    [Fact]
    public async Task TheTaskFailedMarker_EndsTheCardAsFailed_WithItsReason()
    {
        var rig = new Rig(new Script(_ => [Answer("[TASK_FAILED: no access]\nask the owner")]));

        rig.Behavior.OnRelayMessage(-100, "agent2", "do it", RelayMessageType.Directive);
        var events = await rig.EventsAsync(endings: 1);

        Assert.Equal(("failed", "Task failed: no access\nask the owner"), (events[^1].Status, events[^1].Text));
    }

    public static TheoryData<string, string> Endings => new() { { "IDLE", "idle" }, { "error", "failed" }, { "throw", "failed" }, { "cancel", "canceled" } };

    [Theory]
    [MemberData(nameof(Endings))]
    public async Task EveryEnding_HasItsStatus_AndNoExceptionText(string how, string status)
    {
        var release = how == "cancel" ? new TaskCompletionSource().Task : null;
        var script = new Script(_ => how switch
        {
            "throw" => throw new InvalidOperationException(Secret),
            "error" => [new AgentProgress { Summary = Secret, EventType = "error", IsErrorResult = true }],
            _ => [Answer(how)],
        }, release);
        var rig = new Rig(script);

        await rig.Manager.StartTask(7, "check", "[check-in]", isSessionTask: true,
            source: how == "IDLE" ? TaskSource.CheckIn : TaskSource.UserMessage);
        if (how == "cancel")
        {
            await script.Started;
            await rig.Manager.CancelAllAsync();
        }
        var events = await rig.EventsAsync(endings: 1);

        Assert.Equal(status, Assert.Single(events, e => e.Kind == "ended").Status);
        Assert.DoesNotContain(rig.Raw, row => row.Contains(Secret, StringComparison.Ordinal));
    }

    // ── best effort ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Off_QueuesNothing()
    {
        var rig = new Rig(new Script(_ => [Tool("Read"), Answer("ok")]), enabled: false);

        await rig.Manager.StartTask(7, "task", "task", isSessionTask: true);
        while (rig.Manager.HasRunningTasks(7)) await Task.Delay(5);

        Assert.False(rig.Reporter.Rows.TryRead(out _));
        Assert.Equal(0, rig.Reporter.Dropped);
    }

    [Fact]
    public void AFullQueue_DropsStepsFirst_AndKeepsStartsAndEndings()
    {
        var reporter = Reporter();
        var identity = Identity("turn-1");

        reporter.Start(identity, TaskSource.UserMessage, "task", "task", null);
        for (var i = 0; i < 1000; i++) reporter.Observe(ConversationEventKind.TurnProgress, identity, ToolCall("Read"));
        reporter.Observe(ConversationEventKind.TurnFinal, identity, Final("done"));

        var rows = Drain(reporter);
        Assert.Equal(ActivityReporter.StepCapacity + 1, rows.Count);
        // The seq is given out before queueing: the gap says how many steps are missing.
        Assert.Equal(("ended", 1001, "done"), (rows[^1].Kind, rows[^1].Seq, rows[^1].Status));
        Assert.Equal(1000 - (ActivityReporter.StepCapacity - 1), reporter.Dropped);
    }

    [Fact]
    public void AnEventOfAnotherTurn_OrAfterTheEnding_IsIgnored()
    {
        var reporter = Reporter();
        reporter.Start(Identity("turn-1"), TaskSource.UserMessage, "task", "task", null);

        reporter.Observe(ConversationEventKind.TurnProgress, Identity("turn-0"), ToolCall("Read"));
        reporter.Observe(ConversationEventKind.TurnFinal, Identity("turn-1"), Final("done"));
        reporter.Observe(ConversationEventKind.TurnOutcomeUnknown, Identity("turn-1"),
            new TurnOutcomeUnknownPayload { Reason = OutcomeUnknownReason.TurnReaped });

        Assert.Equal(["started", "ended"], Drain(reporter).Select(e => e.Kind));
    }

    [Fact]
    public void TextIsBounded_AndFlagged_AndEveryRowFitsTheLimit()
    {
        var reporter = Reporter();
        var longText = new string('ж', 50_000);

        reporter.Start(Identity("turn-1"), TaskSource.Relay, $"[channel: relay]\n[Directive from agent2]\n{longText}", "display", "agent2");

        Assert.True(reporter.Rows.TryRead(out var body));
        Assert.True(body.Length <= AgentActivityEvent.MaxBytes);
        var row = JsonSerializer.Deserialize<AgentActivityEvent>(body)!;
        Assert.Equal((AgentActivityEvent.MaxTextChars, true, AgentActivityEvent.MaxTitleChars),
            (row.Text!.Length, row.Truncated, row.Title!.Length));
    }

    [Fact]
    public void TheRow_MatchesTheWireSample()
    {
        var reporter = Reporter();
        reporter.Start(Identity("turn-1"), TaskSource.Relay, "[channel: relay]\n[Directive from temporal-bridge]\nReview the change", "display",
            "temporal-bridge", new WorkflowRunIdentity("default", "wf-1", "run-1"));

        Assert.True(reporter.Rows.TryRead(out var body));
        WireGolden.AssertMatches("orchestrator.activity.json", body);
    }

    [Fact]
    public async Task ThePublisher_SendsInOrder_WithTheLongExpiry_AndDropsWhatFails()
    {
        var reporter = Reporter();
        var identity = Identity("turn-1");
        reporter.Start(identity, TaskSource.UserMessage, "task", "task", null);
        reporter.Observe(ConversationEventKind.TurnProgress, identity, ToolCall("Read"));
        reporter.Observe(ConversationEventKind.TurnFinal, identity, Final("done"));

        var sent = new List<(string Exchange, string Key, string? Expiration, string Kind)>();
        var channel = Substitute.For<IChannel>();
        channel.BasicPublishAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<BasicProperties>(),
                Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var kind = JsonSerializer.Deserialize<AgentActivityEvent>(call.ArgAt<ReadOnlyMemory<byte>>(4).Span)!.Kind;
                if (kind == "tool") throw new InvalidOperationException("broker down");
                sent.Add((call.ArgAt<string>(0), call.ArgAt<string>(1), call.ArgAt<BasicProperties>(3).Expiration, kind));
                return ValueTask.CompletedTask;
            });

        var heartbeat = new OrchestratorHeartbeatService(
            Options.Create(AgentConfig()), Options.Create(new RabbitMqOptions()),
            new Rig(new Script(_ => [])).Manager, Substitute.For<IFleetConnectionState>(),
            NullLogger<OrchestratorHeartbeatService>.Instance, activity: reporter);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var loop = heartbeat.PublishActivityLoopAsync(reporter, channel, stop.Token);
        while (sent.Count < 2) await Task.Delay(5, stop.Token);
        stop.Cancel();
        await loop;

        Assert.Equal([("fleet.orchestrator", "activity.agent1", "600000", "started"), ("fleet.orchestrator", "activity.agent1", "600000", "ended")], sent);
        Assert.Equal(1, reporter.Dropped);
    }

    // ── rig ──────────────────────────────────────────────────────────────────

    private static AgentOptions AgentConfig() => new()
    {
        Name = "fleet-agent1", ShortName = "Agent1", Role = "developer",
        WorkDir = Path.Combine(Path.GetTempPath(), "activity-" + Guid.NewGuid().ToString("N")),
    };

    private static ActivityReporter Reporter(bool enabled = true) => new(
        Options.Create(new AgentActivityOptions { Enabled = enabled }), Options.Create(AgentConfig()),
        Options.Create(new TelegramOptions()), NullLogger<ActivityReporter>.Instance, new FixedTime());

    private static ConversationIdentity Identity(string turnId) => new()
    {
        PrincipalId = "", Role = PrincipalRole.Owner, ChannelId = ChannelIds.Telegram, ConversationId = "7",
        SubmissionId = "s-1", Attempt = 1, TurnId = turnId,
    };

    private static TurnProgressPayload ToolCall(string name) => new() { Activity = ProgressActivity.Tool, ToolName = name };

    private static TurnFinalPayload Final(string text) => new()
    {
        Text = text, Completion = TurnCompletion.Completed, IsPartial = false, Truncated = false, MergedSubmissionIds = [],
    };

    private static AgentProgress Tool(string name) => Narrated(null, name, "{}");
    private static AgentProgress Narrated(string? text, string tool, string args) => new()
    {
        Summary = tool, EventType = "tool_use", IsSignificant = true, ToolName = tool, ToolArgs = args, Narration = text,
    };
    private static AgentProgress Answer(string text) => new() { Summary = "result", EventType = "result", FinalResult = text };

    private static List<AgentActivityEvent> Drain(ActivityReporter reporter)
    {
        var rows = new List<AgentActivityEvent>();
        while (reporter.Rows.TryRead(out var body)) rows.Add(JsonSerializer.Deserialize<AgentActivityEvent>(body)!);
        return rows;
    }

    private sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => T0;
    }

    private sealed class Rig
    {
        public Rig(Script executor, bool enabled = true)
        {
            var agent = Options.Create(AgentConfig());
            var telegram = Options.Create(new TelegramOptions());
            Reporter = ActivityReporterTests.Reporter(enabled);
            // No event publisher: the feed must not depend on the conversation bus being there.
            Manager = new TaskManager(agent, executor, new SessionManager(), NullLogger<TaskManager>.Instance, activity: Reporter);
            Behavior = new GroupBehavior(agent, telegram, new AllowlistHolder(telegram), executor,
                new GroupRelayService(agent, Options.Create(new RabbitMqOptions()), NullLogger<GroupRelayService>.Instance),
                Manager, (CommandDispatcher)RuntimeHelpers.GetUninitializedObject(typeof(CommandDispatcher)),
                new PromptAssembler(executor), NullLogger<GroupBehavior>.Instance);
        }

        public ActivityReporter Reporter { get; }
        public TaskManager Manager { get; }
        public GroupBehavior Behavior { get; }
        public List<string> Raw { get; } = [];

        public ConversationIdentity ChatIdentity(string userId) => new()
        {
            PrincipalId = userId, Role = PrincipalRole.Owner, ChannelId = ConversationSouthAdapter.ClientChannel,
            ConversationId = "c_1", SubmissionId = "s_1", Attempt = 1,
        };

        /// <summary>Every event up to the given number of endings.</summary>
        public async Task<List<AgentActivityEvent>> EventsAsync(int endings)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var events = new List<AgentActivityEvent>();
            while (events.Count(e => e.Kind == AgentActivityKind.Ended) < endings)
            {
                var body = await Reporter.Rows.ReadAsync(limit.Token);
                Raw.Add(Encoding.UTF8.GetString(body));
                events.Add(JsonSerializer.Deserialize<AgentActivityEvent>(body)!);
            }
            return events;
        }
    }

    /// <summary>Plays the given progress per executor turn; <paramref name="hold"/> keeps the first one open.</summary>
    private sealed class Script(Func<int, IEnumerable<AgentProgress>> turns, Task? hold = null) : IAgentExecutor
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _turn;

        public bool Injects { get; init; }
        public Task Started => _started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        public async IAsyncEnumerable<AgentProgress> ExecuteAsync(string task, IReadOnlyList<MessageImage>? images = null,
            IReadOnlyList<MessageDocument>? documents = null, [EnumeratorCancellation] CancellationToken ct = default)
        {
            var turn = Interlocked.Increment(ref _turn);
            _started.TrySetResult();
            if (turn == 1 && hold is not null) await hold.WaitAsync(ct);
            foreach (var progress in turns(turn)) yield return progress;
        }

        public Task<MidTurnInjectionResult> TryInjectMessageAsync(string message, IReadOnlyList<MessageImage>? images = null,
            IReadOnlyList<MessageDocument>? documents = null, CancellationToken ct = default) =>
            Task.FromResult(Injects ? MidTurnInjectionResult.Injected : MidTurnInjectionResult.Unsupported);

        public string? LastSessionId => "session";
        public DateTimeOffset LastActivity => DateTimeOffset.UtcNow;
        public bool IsProcessWarm => true;
        public IReadOnlyCollection<BackgroundTaskInfo> GetActiveBackgroundTasks() => [];
        public Task<bool> CancelBackgroundTaskAsync(string taskId, CancellationToken ct = default) => Task.FromResult(false);
        public Task StopProcessAsync() => Task.CompletedTask;
        public Task<bool> TryStopProcessAsync() => Task.FromResult(true);
        public void RequestRestart() { }

        public async IAsyncEnumerable<AgentProgress> SendCommandAsync(string command, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
