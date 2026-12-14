using Microsoft.Extensions.Logging;
using Telegram.Bot;
using Telegram.Bot.Requests;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Fleet.Agent.Services.TelegramShell;

/// <summary>
/// Telegram long polling under supervision (#767): runs until <c>stoppingToken</c> and never stops
/// on its own.
/// </summary>
/// <remarks>
/// <para>
/// Replaces <c>StartReceiving</c> from Telegram.Bot 22.10.2.1. Its loop asks Telegram to hold each
/// <c>getUpdates</c> for <c>botClient.Timeout</c>, the same 100 s that bounds the HTTP request, so an
/// answer at the edge of the hold races the client timeout. It also returns for good on any
/// <see cref="OperationCanceledException"/>, not only the caller's, and <c>StartReceiving</c> runs it
/// fire-and-forget and swallows that exit: once it ended, nothing noticed.
/// </para>
/// <para>
/// Here each poll holds for <see cref="LongPollSeconds"/>, well inside the polling client's
/// <see cref="RequestTimeout"/>. A failed poll of any kind is logged and retried after a backoff
/// that doubles from <see cref="MinBackoff"/> to <see cref="MaxBackoff"/> and clears after
/// <see cref="HealthyAfter"/> of successful polls. After <see cref="FreshClientAfter"/> failures in a
/// row the next poll uses a fresh client, so a dead pooled connection is not reused. Updates are
/// confirmed only by the next poll's offset, as before: none is dropped, even across a restart.
/// </para>
/// </remarks>
internal sealed class TelegramPoller(
    Func<ITelegramBotClient> createClient, Func<Update, CancellationToken, Task> handleUpdate, ILogger logger)
{
    public const int LongPollSeconds = 30;
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(50);
    public static readonly TimeSpan MinBackoff = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan HealthyAfter = TimeSpan.FromSeconds(60);
    public const int FreshClientAfter = 3;

    internal static readonly UpdateType[] AllowedUpdates = [UpdateType.Message, UpdateType.MessageReaction];

    /// <summary>The wait between failed polls. Tests record it instead of waiting.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    internal TimeProvider Time { get; init; } = TimeProvider.System;

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        ITelegramBotClient? client = null;
        // Offset 0: Telegram returns every update not yet confirmed, so nothing pending is dropped.
        var request = new GetUpdatesRequest { Timeout = LongPollSeconds, AllowedUpdates = AllowedUpdates };
        var backoff = TimeSpan.Zero;
        var failures = 0;
        long? healthySince = null;

        while (!stoppingToken.IsCancellationRequested)
        {
            Update[] updates;
            try
            {
                client ??= createClient();
                updates = await client.SendRequest(request, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                failures++;
                healthySince = null;
                backoff = backoff == TimeSpan.Zero ? MinBackoff : TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
                logger.LogWarning(ex, "Telegram polling failed ({Failures} in a row); retrying in {Seconds}s",
                    failures, (int)backoff.TotalSeconds);
                if (failures % FreshClientAfter == 0)
                {
                    logger.LogWarning("Telegram polling failed {Failures} times in a row; polling on a fresh connection", failures);
                    client = null;
                }
                try { await Delay(backoff, stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                continue;
            }

            if (failures > 0)
                logger.LogInformation("Telegram polling recovered after {Failures} failed polls", failures);
            failures = 0;
            if (backoff > TimeSpan.Zero)
            {
                healthySince ??= Time.GetTimestamp();
                if (Time.GetElapsedTime(healthySince.Value) >= HealthyAfter)
                {
                    backoff = TimeSpan.Zero;
                    healthySince = null;
                }
            }

            foreach (var update in updates)
            {
                request.Offset = update.Id + 1;
                try
                {
                    await handleUpdate(update, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Telegram update {UpdateId} could not be handled", update.Id);
                }
            }
        }
    }
}
