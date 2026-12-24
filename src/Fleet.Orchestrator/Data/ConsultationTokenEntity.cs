using System.ComponentModel.DataAnnotations;

namespace Fleet.Orchestrator.Data;

public sealed class ConsultationTokenEntity
{
    public Guid Id { get; set; }
    [MaxLength(64)]
    public required string Hash { get; set; }
    [MaxLength(120)]
    public required string Label { get; set; }
    public required string AgentIdsJson { get; set; }
    public bool MirrorTelegram { get; set; }
    public long? TelegramChatId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
    public DateTime? RevokedAt { get; set; }
}
