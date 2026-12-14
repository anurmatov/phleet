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
        public Func<CancellationToken, Task> Download { get; set; } = _ => Task.CompletedTask;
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
        public Task DownloadFile(string filePath, Stream destination, CancellationToken cancellationToken = default) => Download(cancellationToken);
        public Task DownloadFile(TGFile file, Stream destination, CancellationToken cancellationToken = default) => Download(cancellationToken);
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

        var poller = new TelegramPoller(() => { clients++; return bot; }, (u, _) => { handled.Add(u.Id); return Task.CompletedTask; }, NullLogger.Instance)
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

        var poller = new TelegramPoller(() => bot, (_, _) => Task.CompletedTask, NullLogger.Instance)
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

        var poller = new TelegramPoller(() => bot, (u, _) =>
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
            var run = new TelegramPoller(() => bot, (_, _) => Task.CompletedTask, NullLogger.Instance).RunAsync(stop.Token);
            stop.CancelAfter(50);
            await run.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Single(bot.PolledOffsets);
        }

        using (var stop = new CancellationTokenSource())
        {
            var bot = new ScriptedBot { Answer = _ => throw TimedOut() };
            var run = new TelegramPoller(() => bot, (_, _) => Task.CompletedTask, NullLogger.Instance)
            {
                Delay = (_, ct) => Task.Delay(Timeout.Infinite, ct),
            }.RunAsync(stop.Token);
            stop.CancelAfter(50);
            await run.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Single(bot.PolledOffsets);
        }
    }

    private static AgentTransport Transport(TelegramOptions? telegram = null)
    {
        var agentOpts = Options.Create(new AgentOptions { Name = "fleet-agent1", Role = "generic-role", WorkDir = "/tmp/fleet-test", ShortName = "agent1" });
        var telegramOpts = Options.Create(telegram ?? new TelegramOptions { AllowedUserIds = [7], PersistAttachments = false });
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
        return new AgentTransport(agentOpts, telegramOpts, allowlist, relay, taskMgr, groupBhvr, router, cmdDisp,
            new VoiceTranscriptionService(httpFact, Options.Create(new WhisperOptions()), NullLogger<VoiceTranscriptionService>.Instance),
            new TtsService(httpFact, Options.Create(new TtsOptions()), NullLogger<TtsService>.Instance),
            Substitute.For<IFleetConnectionState>(), NullLogger<AgentTransport>.Instance, new MessageSinkHolder());
    }

    /// <summary>Telegram as the transport meets it: startup calls, then <paramref name="poll"/> for each getUpdates.</summary>
    private static ScriptedBot TelegramWith(Func<int, Update[]> poll, Func<SetMyCommandsRequest, Task<object?>>? setCommands = null)
    {
        var polls = 0;
        var bot = new ScriptedBot();
        bot.Answer = async request => request switch
        {
            GetMeRequest => new User { Id = 1, IsBot = true, FirstName = "agent1", Username = "agent1_bot" },
            SetMyCommandsRequest commands => setCommands is null ? true : await setCommands(commands),
            GetUpdatesRequest => await Polled(Interlocked.Increment(ref polls)),
            GetFileRequest file => new TGFile { FileId = file.FileId, FileUniqueId = "u", FilePath = "photos/p.jpg" },
            SendMessageRequest send => new Message { Id = 99, Chat = new Chat { Id = send.ChatId.Identifier ?? 0 } },
            _ => true,
        };
        async Task<object?> Polled(int n)
        {
            var updates = poll(n);
            if (updates.Length == 0) await Task.Delay(20); // as a long poll with nothing to say would
            return updates;
        }
        return bot;
    }

    private static Message FromOwner(int id, string? text = null, bool photo = false) => new()
    {
        Id = id,
        Date = DateTime.UtcNow,
        Chat = new Chat { Id = 7, Type = ChatType.Private },
        From = new User { Id = 7, FirstName = "owner", Username = "owner" },
        Text = text,
        Photo = photo ? [new PhotoSize { FileId = "p", FileUniqueId = "pu", FileSize = 10, Width = 1, Height = 1 }] : null,
    };

    /// <summary>An attachment download whose body never arrives: only its token ends it.</summary>
    private sealed class StalledDownloader : IDocumentDownloader
    {
        public TaskCompletionSource Started { get; } = new();
        public TaskCompletionSource Cancelled { get; } = new();

        public async Task<byte[]> DownloadAsync(string fileId, CancellationToken ct)
        {
            Started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { Cancelled.TrySetResult(); throw; }
            return [];
        }
    }

    /// <summary>PersistAttachments on, with the attachment pipeline downloading through <paramref name="downloader"/>.</summary>
    private static (AgentTransport Transport, string Dir) PersistingTransport(StalledDownloader downloader)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"fleet-poller-{Guid.NewGuid():N}");
        var telegram = new TelegramOptions
        {
            AllowedUserIds = [7], PersistAttachments = true, AttachmentDir = dir,
            MaxDocumentBytes = 1024 * 1024, MaxImageBytes = 1024 * 1024, AttachmentRetentionHours = 48,
        };
        var transport = Transport(telegram);
        transport.DownloadHelper = new DocumentDownloadHelper(downloader, telegram,
            (chatId, text, ct) => transport.SendTextAsync(chatId, text, ct), NullLogger.Instance);
        return (transport, dir);
    }

    [Fact]
    public async Task WithAttachmentsPersisted_ShutdownDuringAStalledDownload_IsPromptAndSendsNothing()
    {
        var downloader = new StalledDownloader();
        var (transport, dir) = PersistingTransport(downloader);
        transport.DownloadTimeoutForTesting = TimeSpan.FromMinutes(10);
        var routed = 0;
        transport.RouterHookForTesting = _ => { Interlocked.Increment(ref routed); return Task.CompletedTask; };
        var message = FromOwner(1);
        message.Document = new Document { FileId = "d", FileUniqueId = "du", FileName = "notes.txt", FileSize = 10, MimeType = "text/plain" };
        var bot = TelegramWith(n => n == 1 ? [new Update { Id = 1, Message = message }] : []);
        transport.BotForTesting = bot;

        try
        {
            await transport.StartAsync(CancellationToken.None);
            await downloader.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var clock = System.Diagnostics.Stopwatch.StartNew();
            await transport.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(downloader.Cancelled.Task.IsCompleted);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"shutdown took {clock.Elapsed}");
            Assert.DoesNotContain(bot.Requests, r => r is SendMessageRequest);
            Assert.Equal(0, routed);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task WithAttachmentsPersisted_AStalledDownloadThatTimesOut_IsReported_AndThePollerGoesOn()
    {
        var downloader = new StalledDownloader();
        var (transport, dir) = PersistingTransport(downloader);
        transport.DownloadTimeoutForTesting = TimeSpan.FromMilliseconds(200);
        var after = new TaskCompletionSource();
        var routed = new List<IncomingMessage>();
        transport.RouterHookForTesting = m => { lock (routed) routed.Add(m); if (m.Text == "after") after.TrySetResult(); return Task.CompletedTask; };
        var message = FromOwner(1);
        message.Document = new Document { FileId = "d", FileUniqueId = "du", FileName = "notes.txt", FileSize = 10, MimeType = "text/plain" };
        var bot = TelegramWith(n => n switch
        {
            1 => [new Update { Id = 1, Message = message }],
            2 => [new Update { Id = 2, Message = FromOwner(2, "after") }],
            _ => [],
        });
        transport.BotForTesting = bot;

        try
        {
            await transport.StartAsync(CancellationToken.None);
            await after.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await transport.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Contains(bot.Requests, r => r is SendMessageRequest { Text: "(File download failed — please try again.)" });
            Assert.Equal(2, routed.Count);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task AFailedCommandMenu_DoesNotStopPolling()
    {
        var transport = Transport();
        var polled = new TaskCompletionSource();
        var bot = TelegramWith(_ => { polled.TrySetResult(); return []; }, _ => throw TimedOut());
        transport.BotForTesting = bot;
        transport.PollingDelayForTesting = (_, _) => Task.CompletedTask;

        await transport.StartAsync(CancellationToken.None);
        await polled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await transport.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains(bot.Requests, r => r is SetMyCommandsRequest);
    }

    [Fact]
    public async Task APhotoWhoseBodyStalls_TimesOut_AndPollingGoesOnToTheNextUpdate()
    {
        var transport = Transport();
        transport.DownloadTimeoutForTesting = TimeSpan.FromMilliseconds(200);
        var routed = new List<IncomingMessage>();
        var after = new TaskCompletionSource();
        transport.RouterHookForTesting = message =>
        {
            lock (routed) routed.Add(message);
            if (message.Text == "after") after.TrySetResult();
            return Task.CompletedTask;
        };
        var bot = TelegramWith(n => n switch
        {
            1 => [new Update { Id = 1, Message = FromOwner(1, photo: true) }],
            2 => [new Update { Id = 2, Message = FromOwner(2, "after") }],
            _ => [],
        });
        // Headers came; the body never does, and only the token ends the read.
        bot.Download = ct => Task.Delay(Timeout.Infinite, ct);
        transport.BotForTesting = bot;

        await transport.StartAsync(CancellationToken.None);
        await after.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await transport.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, routed.Count);
        Assert.False(routed[0].HasImage, "the stalled photo is skipped, and its message still arrives");
        Assert.Contains(bot.Requests, r => r is SendMessageRequest { Text: "(Image #1 download failed, skipped.)" });
    }

    [Fact]
    public async Task Shutdown_CancelsADownloadInProgress_AtOnce()
    {
        var transport = Transport();
        transport.DownloadTimeoutForTesting = TimeSpan.FromMinutes(10);
        var routed = 0;
        transport.RouterHookForTesting = _ => { Interlocked.Increment(ref routed); return Task.CompletedTask; };
        var started = new TaskCompletionSource();
        var cancelled = new TaskCompletionSource();
        var bot = TelegramWith(n => n == 1 ? [new Update { Id = 1, Message = FromOwner(1, photo: true) }] : []);
        bot.Download = async ct =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { cancelled.TrySetResult(); throw; }
        };
        transport.BotForTesting = bot;

        await transport.StartAsync(CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await transport.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(cancelled.Task.IsCompleted);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"shutdown took {clock.Elapsed}");
        // Stopping is not a failed download: no retry, no "skipped" message, nothing routed.
        Assert.DoesNotContain(bot.Requests, r => r is SendMessageRequest);
        Assert.Equal(0, routed);
    }
}
