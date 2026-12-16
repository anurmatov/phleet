using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;

namespace Fleet.Orchestrator.Services;

internal sealed class TelegramPairing : IDisposable
{
    // Bot API URLs contain the credential. Do not use the logging HttpClient factory or follow redirects.
    private readonly HttpClient _http;
    private readonly TimeProvider _time;

    public TelegramPairing(TimeProvider time) : this(time, SetupService.CreateTelegramHandler()) { }

    internal TelegramPairing(TimeProvider time, HttpMessageHandler handler)
    {
        _time = time;
        _http = new(handler) { Timeout = TimeSpan.FromSeconds(8) };
    }
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile Attempt? _attempt;
    internal HttpClient Http => _http;

    private static string RandomId() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(24));

    private sealed class Attempt(string owner, string token, Bot bot, TimeProvider time) : IDisposable
    {
        public string Owner { get; } = owner;
        public string Id { get; } = RandomId();
        public Bot Bot { get; } = bot;
        public DateTimeOffset Started { get; } = time.GetUtcNow();
        public CancellationTokenSource Lifetime { get; } = new(TimeSpan.FromMinutes(10), time);
        public volatile string? Token = token;
        public string Nonce = RandomId();
        public long? Offset;
        public long? UserId;
        public object? PrivateResult;
        public object? GroupResult;

        public void Dispose()
        {
            Token = null;
            Lifetime.Dispose();
        }
    }

    internal async Task<IResult> StartAsync(string owner, string token, SetupService setup, CancellationToken ct)
    {
        if (token.Length > 256 || !SetupService.IsBotTokenFormat(token))
            return Error(400, "invalid_token");
        if (!await _gate.WaitAsync(0, ct)) return Error(409, "pairing_busy");
        try
        {
            if (_attempt is { } previous && !Expired(previous)
                && previous.Owner != owner) return Error(409, "pairing_busy");
            Clear();
            var (ok, bot, _) = await SetupService.CallTelegramGetMeAsync(Http, token, ct);
            if (!ok || bot is null || bot.Id <= 0 || !Regex.IsMatch(bot.Username, @"\A[A-Za-z0-9_]{1,32}\z"))
                return Error(400, "invalid_token");
            if (await setup.IsConfiguredTelegramBotAsync(bot.Id, ct))
                return Error(409, "bot_in_use");

            ct.ThrowIfCancellationRequested();
            var attempt = _attempt = new(owner, token, bot, _time);
            attempt.Lifetime.Token.Register(() => attempt.Token = null);
            return Results.Ok(new { attempt.Id, botUsername = bot.Username,
                privateUrl = $"https://t.me/{bot.Username}?start=pair_{attempt.Nonce}", expiresAt = attempt.Started.AddMinutes(10) });
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return Error(502, "pairing_unavailable"); }
        finally { _gate.Release(); }
    }

    internal async Task<IResult> PollAsync(string owner, string id, string stage, SetupService setup, CancellationToken ct)
    {
        // Do not queue polling requests: only the active request may touch the Telegram offset.
        if (Find(owner, id) is null) return Results.NotFound();
        if (!await _gate.WaitAsync(0, ct)) return Error(409, "pairing_busy");
        try
        {
            if (Find(owner, id) is not { } attempt || attempt.Token is not { } token)
                return Results.NotFound();
            var group = stage == "group";
            if (group && attempt.UserId is null) return Error(400, "pair_private_first");
            // A retried HTTP response may read the result, but must not poll or acknowledge again.
            if ((group ? attempt.GroupResult : attempt.PrivateResult) is { } completed)
                return Results.Ok(completed);

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, attempt.Lifetime.Token);
            if (await setup.IsConfiguredTelegramBotAsync(attempt.Bot.Id, stop.Token))
                return StopForConfiguredBot();
            using var updates = await UpdatesAsync(token, attempt.Offset, 4, stop.Token);
            var latest = attempt.Offset;
            foreach (var update in updates.RootElement.GetProperty("result").EnumerateArray())
            {
                var next = checked(update.GetProperty("update_id").GetInt64() + 1);
                if (attempt.Offset is long lower && next <= lower) continue;
                latest = latest is long current ? Math.Max(current, next) : next;
                if (!TryMatch(attempt, update, group, out var chatId, out var name)) continue;

                // Confirm only through the matching command; never process or advance over the ACK response.
                if (await setup.IsConfiguredTelegramBotAsync(attempt.Bot.Id, stop.Token))
                    return StopForConfiguredBot();
                using var ack = await UpdatesAsync(token, next, 0, stop.Token);
                stop.Token.ThrowIfCancellationRequested();
                attempt.Offset = next;
                if (group)
                    return Results.Ok(attempt.GroupResult = new { groupChatId = IdText(chatId), title = name });
                attempt.UserId = chatId;
                attempt.Nonce = RandomId();
                return Results.Ok(attempt.PrivateResult = new { userId = IdText(chatId), displayName = name,
                    groupUrl = $"https://t.me/{attempt.Bot.Username}?startgroup=pair_{attempt.Nonce}" });
            }
            attempt.Offset = latest;
            return Results.Ok(new { pending = true });
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            Clear();
            return Error(409, "bot_in_use");
        }
        catch (OperationCanceledException) when (_attempt?.Lifetime.IsCancellationRequested == true)
        {
            Clear();
            return Results.NotFound();
        }
        catch (Exception)
        {
            Clear();
            return Error(502, "pairing_unavailable");
        }
        finally { _gate.Release(); }
    }

    internal async Task<bool> CancelAsync(string owner, string id, CancellationToken ct)
    {
        if (Find(owner, id) is not { } attempt) return false;
        try { await attempt.Lifetime.CancelAsync(); }
        catch (ObjectDisposedException) { /* The in-flight poll already closed it. */ }
        await _gate.WaitAsync(ct);
        try
        {
            if (ReferenceEquals(_attempt, attempt)) Clear();
            return true;
        }
        finally { _gate.Release(); }
    }

    private bool Expired(Attempt a) => a.Lifetime.IsCancellationRequested
        || _time.GetUtcNow() >= a.Started.AddMinutes(10);

    private Attempt? Find(string owner, string id) =>
        _attempt is { } a && a.Owner == owner && a.Id == id && !Expired(a) ? a : null;

    private IResult StopForConfiguredBot()
    {
        Clear();
        return Error(409, "bot_in_use");
    }

    private void Clear()
    {
        _attempt?.Dispose();
        _attempt = null;
    }

    private async Task<JsonDocument> UpdatesAsync(string token, long? offset, int timeout, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://api.telegram.org/bot{token}/getUpdates")
            { Content = JsonContent.Create(new { timeout, offset = offset ?? 0 }) };
        using var response = await Http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException("Telegram pairing request failed", null, response.StatusCode);
        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if (json.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True
            && json.RootElement.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Array)
            return json;
        json.Dispose();
        throw new JsonException("Invalid Telegram response");
    }

    private static bool TryMatch(Attempt a, JsonElement update, bool group, out long chatId, out string name)
    {
        chatId = 0;
        name = "";
        if (!update.TryGetProperty("message", out var m) || m.TryGetProperty("forward_origin", out _)
            || m.TryGetProperty("sender_chat", out _) || !m.TryGetProperty("text", out var text)
            || !m.TryGetProperty("date", out var date) || date.GetInt64() < a.Started.ToUnixTimeSeconds()
            || !m.TryGetProperty("from", out var from) || from.GetProperty("is_bot").GetBoolean()
            || !m.TryGetProperty("chat", out var chat)) return false;

        var command = group ? $"/start@{a.Bot.Username}" : "/start";
        if (text.GetString() != $"{command} pair_{a.Nonce}") return false;
        var sender = from.GetProperty("id").GetInt64();
        var type = chat.GetProperty("type").GetString();
        chatId = chat.GetProperty("id").GetInt64();
        if (sender <= 0 || (group
            ? type is not ("group" or "supergroup") || chatId >= 0 || sender != a.UserId
            : type != "private" || chatId != sender)) return false;

        name = group ? Value(chat, "title") ?? IdText(chatId)
            : Value(from, "username") is { } username ? "@" + username
            : string.Join(' ', new[] { Value(from, "first_name"), Value(from, "last_name") }.OfType<string>());
        return true;
    }

    private static string? Value(JsonElement obj, string key) => obj.TryGetProperty(key, out var value) ? value.GetString() : null;
    private static string IdText(long id) => id.ToString(CultureInfo.InvariantCulture);
    private static IResult Error(int status, string error) => Results.Json(new { error }, statusCode: status);

    public void Dispose()
    {
        Clear();
        _http.Dispose();
        _gate.Dispose();
    }
}
