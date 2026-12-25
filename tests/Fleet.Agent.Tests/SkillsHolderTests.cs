using System.Text.Json;
using Fleet.Agent.Configuration;
using Fleet.Agent.Services;
using Fleet.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Fleet.Agent.Tests;

public sealed class SkillsHolderTests
{
    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("gemini")]
    public void FreshPromptIncludesOnlyTheSkillIndex(string provider)
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var directory = Directory.CreateDirectory(Path.Combine(root, "skills", "review")).FullName;
            File.WriteAllText(Path.Combine(directory, "SKILL.md"), "Full playbook body.");
            var path = Path.Combine(root, "skills", "index.json");
            File.WriteAllText(path, JsonSerializer.Serialize(new[] { new SkillIndexEntry("review", "Review diffs", 1) }));
            var options = Options.Create(new AgentOptions
            {
                Name = "agent-a", Role = "test", WorkDir = root, Provider = provider,
            });
            var builder = new PromptBuilder(options, NullLogger<PromptBuilder>.Instance, skills: new SkillsHolder(path))
            {
                ContentRoot = root,
            };
            var prompt = builder.BuildSystemPrompt();
            Assert.Contains("## Available Skills", prompt);
            Assert.Contains("- review — Review diffs -> /app/skills/review/SKILL.md", prompt);
            Assert.DoesNotContain("Full playbook body.", prompt);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ReadsMountedChangesAndRepeatsThemUntilDelivery()
    {
        var directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var path = Path.Combine(directory, "index.json");
            var holder = new SkillsHolder(path);
            Assert.Null(holder.Prepare().Notice);
            File.WriteAllText(path, JsonSerializer.Serialize(new[] { new SkillIndexEntry("review", "Review diffs", 1) }));
            var initial = holder.Prepare();
            Assert.Contains("review — Review diffs -> /app/skills/review/SKILL.md", initial.Notice);
            holder.Delivered(initial.Snapshot);
            Assert.Null(holder.Prepare().Notice);
            File.WriteAllText(path, JsonSerializer.Serialize(new[] { new SkillIndexEntry("review", "Review patches", 2) }));
            var changed = holder.Prepare();
            Assert.Contains("+ review — Review patches", changed.Notice);
            Assert.Equal(changed.Notice, holder.Prepare().Notice);
            holder.Delivered(changed.Snapshot);
            File.WriteAllText(path, "[]");
            Assert.Contains("- review", holder.Prepare().Notice);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
