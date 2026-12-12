using Fleet.Agent.Configuration;
using Fleet.Agent.Services;
using Fleet.Shared;
using Microsoft.Extensions.Configuration;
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
        CreateBuilder(new AgentOptions
        {
            Name = "agent1",
            Role = "developer",
            WorkDir = _root,
            Projects = projects,
            AllowedTools = allowedTools ?? ["Read", "Bash"],
        });

    private PromptBuilder CreateBuilder(AgentOptions options) =>
        new(Options.Create(options), NullLogger<PromptBuilder>.Instance,
            harness: new AgentHarness(options, _ => null, NullLogger<AgentHarness>.Instance))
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

    [Theory]
    [InlineData("claude", null, true)]
    [InlineData("claude", "--disallowedTools Read,Bash", false)]
    [InlineData("claude", "--disallowed-tools Read,Bash", false)]
    [InlineData("claude", "--disallowedTools Read\n--disallowed-tools Bash", false)]
    [InlineData("claude", "--settings settings.json", false)]
    [InlineData("claude", "--settings=settings.json", false)]
    [InlineData("claude", "--disallowedTools Bash Read", false)]
    [InlineData("claude", "--tools Glob\n--disallowedTools Read,Bash", false)]
    [InlineData("claude", "--tools Glob", true)] // The effective --tools list keeps the bound built-ins.
    [InlineData("claude", "--disallowedTools Bash", true)] // Read is still available.
    [InlineData("claude", "--disallowedTools Read(*)", false)] // Scoped permissions are conservative.
    [InlineData("claude", "--max-turns 50", true)] // Unrelated harness flags keep indexing enabled.
    [InlineData("codex", null, true)]
    [InlineData("codex", "features.shell_tool=true", true)]
    [InlineData("codex", "features.shell_tool=false", false)]
    [InlineData("codex", "features.shell_tool=FaLsE", false)]
    [InlineData("gemini", null, true)] // Gemini (agy) always has built-in file-read access.
    public void Large_project_contexts_use_the_bound_effective_harness(string provider, string? extra, bool indexed)
    {
        var bigA = "## alpha — first\n" + new string('a', 5_000);
        var bigB = "## beta — second\n" + new string('b', 5_000);
        WriteProject("alpha", bigA);
        WriteProject("beta", bigB);

        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Agent:Name"] = "agent1",
            ["Agent:Role"] = "developer",
            ["Agent:WorkDir"] = _root,
            ["Agent:Projects:0"] = "alpha",
            ["Agent:Projects:1"] = "beta",
            ["Agent:Provider"] = provider,
            ["Agent:AllowedTools:0"] = "mcp__example__search",
            ["Agent:HarnessExtra"] = extra,
        }).Build();
        var options = settings.GetRequiredSection(AgentOptions.Section).Get<AgentOptions>()!;
        Assert.All(HarnessDefaults.AgentDefaultAllowedTools, tool => Assert.Contains(tool, options.AllowedTools));

        var prompt = CreateBuilder(options).BuildSystemPrompt();

        if (indexed)
        {
            Assert.Contains("## Assigned Projects", prompt);
            Assert.DoesNotContain(bigA, prompt);
            Assert.DoesNotContain(bigB, prompt);
        }
        else
        {
            Assert.DoesNotContain("## Assigned Projects", prompt);
            Assert.Contains(bigA, prompt);
            Assert.Contains(bigB, prompt);
        }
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
