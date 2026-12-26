using Fleet.Agent.Configuration;
using Fleet.Agent.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Fleet.Agent.Tests;

/// <summary>
/// Issue #899: single-line avatar path hint on prompt assembly when /app/skills/avatar.{png,jpg,webp}
/// exists, omitted when absent or deleted, checked dynamically without restarting the agent.
/// </summary>
public sealed class AgentAvatarTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    private string SkillsDir => Path.Combine(_root, "skills");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("claude", "avatar.png")]
    [InlineData("codex", "avatar.jpg")]
    [InlineData("gemini", "avatar.webp")]
    public void Prompt_IncludesSingleLineHint_WhenAvatarFileExists(string provider, string fileName)
    {
        Directory.CreateDirectory(SkillsDir);
        File.WriteAllBytes(Path.Combine(SkillsDir, fileName), [1, 2, 3]);

        var prompt = Builder(new AgentAvatar(SkillsDir), provider).BuildSystemPrompt();

        Assert.Contains($"Your avatar image is at /app/skills/{fileName}.", prompt, StringComparison.Ordinal);
        Assert.Single(prompt.Split('\n'), line => line.TrimEnd() == $"Your avatar image is at /app/skills/{fileName}.");
    }

    [Fact]
    public void Prompt_OmitsHint_WhenAvatarFileOrDirectoryIsAbsent()
    {
        var avatar = new AgentAvatar(Path.Combine(_root, "missing"));

        Assert.Equal(Builder(null).BuildSystemPrompt(), Builder(avatar).BuildSystemPrompt());
        Assert.DoesNotContain("avatar", Builder(avatar).BuildSystemPrompt(), StringComparison.OrdinalIgnoreCase);

        Directory.CreateDirectory(SkillsDir);
        Assert.Equal(Builder(null).BuildSystemPrompt(), Builder(new AgentAvatar(SkillsDir)).BuildSystemPrompt());
    }

    [Fact]
    public void Prompt_ChecksAvatarDynamically_WithoutRestart_AndKeepsResumeIdentityStable()
    {
        Directory.CreateDirectory(SkillsDir);
        var avatar = new AgentAvatar(SkillsDir);
        var builder = Builder(avatar);

        // 1. Absent initially.
        var promptBefore = builder.BuildSystemPrompt(out var resumeBefore);
        Assert.DoesNotContain("Your avatar image is at", promptBefore, StringComparison.Ordinal);

        // 2. Upload PNG while running -> next BuildSystemPrompt picks it up immediately.
        var pngPath = Path.Combine(SkillsDir, "avatar.png");
        File.WriteAllBytes(pngPath, [1, 2, 3]);
        var promptPng = builder.BuildSystemPrompt(out var resumePng);
        Assert.Contains("Your avatar image is at /app/skills/avatar.png.", promptPng, StringComparison.Ordinal);
        Assert.Equal(resumeBefore, resumePng);

        // 3. Switch format to WebP -> next BuildSystemPrompt points to avatar.webp only.
        var webpPath = Path.Combine(SkillsDir, "avatar.webp");
        File.WriteAllBytes(webpPath, [4, 5, 6]);
        File.Delete(pngPath);
        var promptWebp = builder.BuildSystemPrompt(out var resumeWebp);
        Assert.Contains("Your avatar image is at /app/skills/avatar.webp.", promptWebp, StringComparison.Ordinal);
        Assert.DoesNotContain("avatar.png", promptWebp, StringComparison.Ordinal);
        Assert.Equal(resumeBefore, resumeWebp);

        // 4. Delete -> next BuildSystemPrompt omits the hint completely.
        File.Delete(webpPath);
        var promptAfterDelete = builder.BuildSystemPrompt(out var resumeAfterDelete);
        Assert.Equal(promptBefore, promptAfterDelete);
        Assert.Equal(resumeBefore, resumeAfterDelete);
    }

    private PromptBuilder Builder(AgentAvatar? avatar, string provider = "claude") => new(
        Options.Create(new AgentOptions { Name = "agent1", Role = "test", WorkDir = _root, Provider = provider }),
        NullLogger<PromptBuilder>.Instance, avatar: avatar) { ContentRoot = _root };
}
