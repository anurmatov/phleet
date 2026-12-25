using System.Text.Json.Serialization;

namespace Fleet.Contracts;

/// <summary>One entry in a mounted skills index. Playbook bodies are never included.</summary>
public sealed record SkillIndexEntry(string Name, string Description, int Version)
{
    [JsonIgnore]
    public string Path => $"/app/skills/{Name}/SKILL.md";
}
