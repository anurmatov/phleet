using Fleet.Agent.Configuration;
using Fleet.Agent.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Fleet.Agent.Tests;

public sealed class PromptBuilderProjectContextTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"phleet-pb-proj-{Guid.NewGuid():N}");

    public PromptBuilderProjectContextTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private void WriteProject(string name, string content)
    {
        var dir = Path.Combine(_root, "projects", name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "context.md"), content);
    }

    private PromptBuilder CreateBuilder(List<string> projects, List<string>? allowedTools = null) =>
        new(
            Options.Create(new AgentOptions
            {
                Name = "agent-a",
                Role = "developer",
                WorkDir = _root,
                Projects = projects,
                AllowedTools = allowedTools ?? ["Read", "Bash"],
            }),
            NullLogger<PromptBuilder>.Instance)
        {
            ContentRoot = _root,
        };

    [Fact]
    public void Single_project_is_always_inlined_even_when_large()
    {
        var body = "## alpha — big single project\n\n" + new string('x', PromptBuilder.InlineProjectContextsMaxBytes + 500);
        WriteProject("alpha", body);

        var prompt = CreateBuilder(["alpha"]).BuildSystemPrompt();

        Assert.Contains("## Project Context: alpha", prompt);
        Assert.Contains(body, prompt);
        Assert.DoesNotContain("## Assigned Projects", prompt);
    }

    [Fact]
    public void Multiple_small_projects_under_threshold_are_inlined()
    {
        WriteProject("alpha", "## alpha — first\nsmall body a");
        WriteProject("beta", "## beta — second\nsmall body b");

        var prompt = CreateBuilder(["alpha", "beta"]).BuildSystemPrompt();

        Assert.Contains("## Project Context: alpha", prompt);
        Assert.Contains("small body a", prompt);
        Assert.Contains("## Project Context: beta", prompt);
        Assert.Contains("small body b", prompt);
        Assert.DoesNotContain("## Assigned Projects", prompt);
    }

    [Fact]
    public void Multiple_large_projects_with_file_read_tools_emit_compact_index()
    {
        var bigA = "<!-- comment -->\n## alpha — core platform\n\n" + new string('a', 5_000);
        var bigB = "## beta — host runbook\n\n" + new string('b', 5_000);
        WriteProject("alpha", bigA);
        WriteProject("beta", bigB);

        var prompt = CreateBuilder(["alpha", "beta"], ["Read"]).BuildSystemPrompt();

        Assert.Contains("## Assigned Projects", prompt);
        Assert.Contains("`alpha` — core platform ->", prompt);
        Assert.Contains(Path.Combine(_root, "projects", "alpha", "context.md"), prompt);
        Assert.Contains("`beta` — host runbook ->", prompt);
        Assert.Contains(Path.Combine(_root, "projects", "beta", "context.md"), prompt);
        Assert.DoesNotContain("## Project Context:", prompt);
        Assert.DoesNotContain(new string('a', 100), prompt);
        Assert.DoesNotContain(new string('b', 100), prompt);
    }

    [Fact]
    public void Multiple_large_projects_without_file_read_tools_remain_inlined()
    {
        var bigA = "## alpha — first\n" + new string('a', 5_000);
        var bigB = "## beta — second\n" + new string('b', 5_000);
        WriteProject("alpha", bigA);
        WriteProject("beta", bigB);

        var prompt = CreateBuilder(["alpha", "beta"], ["mcp__fleet-memory__memory_search"]).BuildSystemPrompt();

        Assert.Contains("## Project Context: alpha", prompt);
        Assert.Contains("## Project Context: beta", prompt);
        Assert.DoesNotContain("## Assigned Projects", prompt);
    }

    [Fact]
    public void Read_only_memory_prompt_uses_request_memory_store_instead_of_legacy_block()
    {
        var prompt = CreateBuilder(
            ["alpha"],
            ["Read", "mcp__fleet-memory__memory_search", "mcp__fleet-temporal__request_memory_store"])
            .BuildSystemPrompt();

        Assert.Contains("## Memory Access (Read-Only)", prompt);
        Assert.Contains("`request_memory_store`", prompt);
        Assert.DoesNotContain("MEMORY_REQUEST", prompt);
        Assert.DoesNotContain("## Session Start: Knowledge Loading", prompt);
    }
}
