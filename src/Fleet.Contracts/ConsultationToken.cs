namespace Fleet.Contracts;

public static class ConsultationToken
{
    public const string ChangeKey = "CONSULTATION_TOKENS";
    public const string PeerPath = "/api/config/consultation/tokens";
}

public sealed record ConsultationTokenHash(Guid Id, string Hash, int[] AgentIds);
public sealed record ConsultationValidation(string? Target = null, bool Dispatch = false);
public sealed record ConsultationDestination(string RelayKey, long? TelegramChatId);
