using Fleet.Agent.Configuration;
using Fleet.Agent.Interfaces;
using Fleet.Agent.Models;
using Fleet.Agent.Services;
using Fleet.Agent.Services.TelegramShell;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Telegram.Bot;
using Telegram.Bot.Args;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Requests;
using Telegram.Bot.Requests.Abstractions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Fleet.Agent.Tests;

/// <summary>#767: Telegram long polling keeps going through failed polls and stops only when asked.</summary>
public sealed class TelegramPollerTests
{
    /// <summary>A bot whose every request is answered by <see cref="Answer"/>; it records what it was asked.</summary>
    internal sealed class ScriptedBot : ITelegramBotClient
    {
        public Func<object, Task<object?>> Answer { get; set; } = _ => Task.FromResult<object?>(Array.Empty<Update>());
        public List<int> PolledOffsets { get; } = [];
        public List<object> Requests { get; } = [];

        public bool LocalBotServer => false;
        public long BotId => 1;
        public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(50);
        public IExceptionParser ExceptionsParser { get; set; } = new DefaultExceptionParser();
#pragma warning disable CS0067
        public event AsyncEventHandler<ApiRequestEventArgs>? OnMakingApiRequest;
        public event AsyncEventHandler<ApiResponseEventArgs>? OnApiResponseReceived;
#pragma warning restore CS0067

        public async Task<TResponse> SendRequest<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            lock (Requests) Requests.Add(request);
            if (request is GetUpdatesRequest poll) lock (PolledOffsets) PolledOffsets.Add(poll.Offset ?? 0);
            return (TResponse)(await Answer(request))!;
        }

        public Task<TResponse> MakeRequest<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) => SendRequest(request, cancellationToken);
        public Task<TResponse> MakeRequestAsync<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) => SendRequest(request, cancellationToken);
        public Task<bool> TestApi(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task DownloadFile(string filePath, Stream destination, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DownloadFile(TGFile file, Stream destination, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class ManualTime : TimeProvider
    {
        public long Now;
        public override long GetTimestamp() => Now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public void Advance(TimeSpan by) => Now += by.Ticks;
    }

    private static Update UpdateWith(int id) => new() { Id = id, Message = new Message { Id = id, Chat = new Chat { Id = 7 } } };

    private static Exception TimedOut() => new RequestException("Bot API Request timed out", new TaskCanceledException());

    [Fact]
    public void TheLongPoll_EndsWellInsideTheRequestTimeout()
    {
        Assert.True(TimeSpan.FromSeconds(TelegramPoller.LongPollSeconds) + TimeSpan.FromSeconds(15) <= TelegramPoller.RequestTimeout);
    }

    [Fact]
    public async Task FailedPolls_OfAnyKind_AreRetriedWithBackoff_OnAFreshClientAfterThree_AndTheLoopGoesOn()
    {
        using var stop = new CancellationTokenSource();
        var bot = new ScriptedBot();
        var clients = 0;
        var handled = new List<int>();
        var delays = new List<TimeSpan>();
        var poll = 0;
        bot.Answer = request =>
        {
            poll++;
            return poll switch
            {
                1 => throw TimedOut(),
                // A cancellation that is not the caller's: Telegram.Bot's own loop returned for good on this.
                2 => throw new TaskCanceledException("not the stopping token"),
                3 => throw new HttpRequestException("connection reset"),
                4 => throw TimedOut(),
                5 => Task.FromResult<object?>(new[] { UpdateWith(10) }),
                _ => Stop(),
            };
        };
        Task<object?> Stop() { stop.Cancel(); throw new OperationCanceledException(stop.Token); }

        var poller = new TelegramPoller(() => { clients++; return bot; }, u => { handled.Add(u.Id); return Task.CompletedTask; }, NullLogger.Instance)
        {
            Delay = (d, _) => { delays.Add(d); return Task.CompletedTask; },
        };
        await poller.RunAsync(stop.Token);

        Assert.Equal([2, 4, 8, 16], delays.Select(d => (int)d.TotalSeconds));
        Assert.Equal(2, clients);
        Assert.Equal([10], handled);
        Assert.Equal(6, poll);
    }

    [Fact]
    public async Task Backoff_TopsOutAtThirtySeconds_AndClearsOnlyAfterAMinuteOfHealthyPolling()
    {
        using var stop = new CancellationTokenSource();
        var bot = new ScriptedBot();
        var time = new ManualTime();
        var delays = new List<int>();
        // F = a failed poll, S = a successful one that took 30 s.
        var script = new Queue<char>("FFFFFF" + "SF" + "SSSF");
        bot.Answer = _ =>
        {
            if (script.Count == 0) { stop.Cancel(); throw new OperationCanceledException(stop.Token); }
            if (script.Dequeue() == 'F') throw TimedOut();
            time.Advance(TimeSpan.FromSeconds(30));
            return Task.FromResult<object?>(Array.Empty<Update>());
        };

        var poller = new TelegramPoller(() => bot, _ => Task.CompletedTask, NullLogger.Instance)
        {
            Delay = (d, _) => { delays.Add((int)d.TotalSeconds); return Task.CompletedTask; },
            Time = time,
        };
        await poller.RunAsync(stop.Token);

        // Six failures; one healthy poll is not enough to clear it; a minute of them is.
        Assert.Equal([2, 4, 8, 16, 30, 30, 30, 2], delays);
    }

    [Fact]
    public async Task EachUpdateIsConfirmedByTheNextPoll_AFailingHandlerDoesNotStopTheRest_AndNothingPendingIsDropped()
    {
        using var stop = new CancellationTokenSource();
        var bot = new ScriptedBot();
        var handled = new List<int>();
        var poll = 0;
        bot.Answer = request =>
        {
            var updates = (GetUpdatesRequest)request;
            Assert.Equal(TelegramPoller.LongPollSeconds, updates.Timeout);
            Assert.Equal([UpdateType.Message, UpdateType.MessageReaction], updates.AllowedUpdates);
            return ++poll switch
            {
                1 => Task.FromResult<object?>(new[] { UpdateWith(5), UpdateWith(6) }),
                _ => Cancel(),
            };
        };
        Task<object?> Cancel() { stop.Cancel(); throw new OperationCanceledException(stop.Token); }

        var poller = new TelegramPoller(() => bot, u =>
        {
            handled.Add(u.Id);
            return u.Id == 5 ? throw new InvalidOperationException("synthetic") : Task.CompletedTask;
        }, NullLogger.Instance);
        await poller.RunAsync(stop.Token);

        // Offset 0 first: every update Telegram still holds; then one past the last handled.
        Assert.Equal([0, 7], bot.PolledOffsets);
        Assert.Equal([5, 6], handled);
    }

    [Fact]
    public async Task Stopping_EndsTheLoop_DuringAPoll_OrDuringABackoff()
    {
        using (var stop = new CancellationTokenSource())
        {
            var bot = new ScriptedBot();
            bot.Answer = async _ => { await Task.Delay(Timeout.Infinite, stop.Token); return null; };
            var run = new TelegramPoller(() => bot, _ => Task.CompletedTask, NullLogger.Instance).RunAsync(stop.Token);
            stop.CancelAfter(50);
            await run.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Single(bot.PolledOffsets);
        }

        using (var stop = new CancellationTokenSource())
        {
            var bot = new ScriptedBot { Answer = _ => throw TimedOut() };
            var run = new TelegramPoller(() => bot, _ => Task.CompletedTask, NullLogger.Instance)
            {
                Delay = (_, ct) => Task.Delay(Timeout.Infinite, ct),
            }.RunAsync(stop.Token);
            stop.CancelAfter(50);
            await run.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Single(bot.PolledOffsets);
        }
    }

    [Fact]
    public async Task AFailedCommandMenu_DoesNotStopPolling()
    {
        var agentOpts = Options.Create(new AgentOptions { Name = "fleet-agent1", Role = "generic-role", WorkDir = "/tmp/fleet-test", ShortName = "agent1" });
        var telegramOpts = Options.Create(new TelegramOptions { AllowedUserIds = [7] });
        var rabbitOpts = Options.Create(new RabbitMqOptions());
        var executor = Substitute.For<IAgentExecutor>();
        var httpFact = Substitute.For<IHttpClientFactory>();
        var allowlist = new AllowlistHolder(telegramOpts);
        var relay = new GroupRelayService(agentOpts, rabbitOpts, NullLogger<GroupRelayService>.Instance);
        var taskMgr = new TaskManager(agentOpts, executor, new SessionManager(), NullLogger<TaskManager>.Instance);
        var cmdDisp = new CommandDispatcher(taskMgr, executor, agentOpts, NullLogger<CommandDispatcher>.Instance);
        var groupBhvr = new GroupBehavior(agentOpts, telegramOpts, allowlist, executor, relay, taskMgr, cmdDisp,
            new PromptAssembler(executor), NullLogger<GroupBehavior>.Instance);
        var router = new MessageRouter(agentOpts, telegramOpts, allowlist, taskMgr, groupBhvr, relay, cmdDisp, NullLogger<MessageRouter>.Instance);
        var transport = new AgentTransport(agentOpts, telegramOpts, allowlist, relay, taskMgr, groupBhvr, router, cmdDisp,
            new VoiceTranscriptionService(httpFact, Options.Create(new WhisperOptions()), NullLogger<VoiceTranscriptionService>.Instance),
            new TtsService(httpFact, Options.Create(new TtsOptions()), NullLogger<TtsService>.Instance),
            Substitute.For<IFleetConnectionState>(), NullLogger<AgentTransport>.Instance, new MessageSinkHolder());

        var polled = new TaskCompletionSource();
        var bot = new ScriptedBot
        {
            Answer = request => request switch
            {
                GetMeRequest => Task.FromResult<object?>(new User { Id = 1, IsBot = true, FirstName = "agent1", Username = "agent1_bot" }),
                SetMyCommandsRequest => throw TimedOut(),
                GetUpdatesRequest => Polled(),
                _ => Task.FromResult<object?>(null),
            },
        };
        Task<object?> Polled() { polled.TrySetResult(); return Task.FromResult<object?>(Array.Empty<Update>()); }
        transport.BotForTesting = bot;
        transport.PollingDelayForTesting = (_, _) => Task.CompletedTask;

        await transport.StartAsync(CancellationToken.None);
        await polled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await transport.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains(bot.Requests, r => r is SetMyCommandsRequest);
    }
}
