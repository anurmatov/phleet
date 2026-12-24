namespace Fleet.Consultation.Configuration;

public sealed class RabbitMqOptions
{
    public const string Section = "RabbitMq";

    public string Host { get; set; } = "";
    public string Exchange { get; set; } = RelayBroker.Exchange;
}

public sealed class TelegramOptions
{
    public const string Section = "Telegram";

    public string BotToken { get; set; } = "";
}
