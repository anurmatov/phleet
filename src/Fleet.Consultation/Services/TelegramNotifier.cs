using Fleet.Consultation.Configuration;
using Microsoft.Extensions.Options;
using Telegram.Bot;

namespace Fleet.Consultation.Services;

public sealed class TelegramNotifier
{
    public const string ClientName = "consultation-telegram";
    private readonly IHttpClientFactory _http;
    private readonly ILogger<TelegramNotifier> _logger;
    private volatile TelegramBotClient? _bot;

    public TelegramNotifier(IOptions<TelegramOptions> options, IHttpClientFactory http, ILogger<TelegramNotifier> logger)
    {
        _http = http;
        _logger = logger;
        UpdateBotToken(options.Value.BotToken);
    }

    public void UpdateBotToken(string? token) =>
        _bot = string.IsNullOrWhiteSpace(token) ? null : new TelegramBotClient(token, _http.CreateClient(ClientName));

    public async Task MirrorAsync(long? chatId, string agentName, string? project, string message, CancellationToken ct)
    {
        var bot = _bot;
        if (chatId is null or 0 || bot is null) return;
        try
        {
            var header = string.IsNullOrEmpty(project) ? $"[consultation:{agentName}]" : $"[consultation:{agentName} | {project}]";
            var text = $"{header}\n{message}";
            await bot.SendMessage(chatId.Value, text.Length > 4000 ? text[..4000] : text, cancellationToken: ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Consultation Telegram mirroring failed.");
        }
    }
}
