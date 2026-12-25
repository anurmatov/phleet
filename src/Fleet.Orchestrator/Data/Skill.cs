namespace Fleet.Orchestrator.Data;

public sealed class Skill
{
    public int Id { get; set; }
    public required string Name { get; init; }
    public int CurrentVersion { get; set; } = 1;
    public bool IsActive { get; set; } = true;
    public List<SkillVersion> Versions { get; set; } = [];
}

public sealed class SkillVersion
{
    public int SkillId { get; set; }
    public int VersionNumber { get; set; }
    public required string Description { get; init; }
    public required string Content { get; init; }
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
    public Skill Skill { get; set; } = null!;
}

public sealed class AgentSkill
{
    public int AgentId { get; init; }
    public int SkillId { get; init; }
    public Agent Agent { get; set; } = null!;
    public Skill Skill { get; set; } = null!;
}
