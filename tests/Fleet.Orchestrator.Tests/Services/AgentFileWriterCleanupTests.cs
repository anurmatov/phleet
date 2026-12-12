using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleet.Orchestrator.Tests.Services;

public sealed class AgentFileWriterCleanupTests : IDisposable
{
    private readonly string _baseDir = Path.Combine(Path.GetTempPath(), $"phleet-afw-{Guid.NewGuid():N}");
    private readonly AgentFileWriter _writer = new(NullLogger<AgentFileWriter>.Instance);

    public AgentFileWriterCleanupTests()
    {
        Directory.CreateDirectory(_baseDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_baseDir))
            Directory.Delete(_baseDir, recursive: true);
    }

    private static Agent MakeAgent() => new()
    {
        Name = "agent-a",
        DisplayName = "Agent A",
        ContainerName = "fleet-agent-a",
        Role = "developer",
        Model = "sonnet",
    };

    [Fact]
    public async Task WriteProjectContextFilesAsync_removes_unassigned_project_directories_and_stale_full_md()
    {
        var agent = MakeAgent();
        var projectsDir = Path.Combine(_baseDir, "workspaces", agent.ContainerName, ".generated", "projects");
        Directory.CreateDirectory(Path.Combine(projectsDir, "kept"));
        Directory.CreateDirectory(Path.Combine(projectsDir, "removed"));
        await File.WriteAllTextAsync(Path.Combine(projectsDir, "kept", "full.md"), "legacy");
        await File.WriteAllTextAsync(Path.Combine(projectsDir, "removed", "context.md"), "secret");

        var plan = new ProjectContextPlan([new ProjectContextAssignment("kept", "## kept\ncurrent")]);
        await _writer.WriteProjectContextFilesAsync(agent, _baseDir, plan);

        Assert.True(File.Exists(Path.Combine(projectsDir, "kept", "context.md")));
        Assert.False(File.Exists(Path.Combine(projectsDir, "kept", "full.md")));
        Assert.False(Directory.Exists(Path.Combine(projectsDir, "removed")));
    }

    [Fact]
    public async Task WriteProjectContextFilesAsync_clears_all_directories_when_plan_is_empty()
    {
        var agent = MakeAgent();
        var projectsDir = Path.Combine(_baseDir, "workspaces", agent.ContainerName, ".generated", "projects");
        Directory.CreateDirectory(Path.Combine(projectsDir, "old-proj"));
        await File.WriteAllTextAsync(Path.Combine(projectsDir, "old-proj", "context.md"), "stale");

        await _writer.WriteProjectContextFilesAsync(agent, _baseDir, ProjectContextPlan.Empty);

        Assert.False(Directory.Exists(Path.Combine(projectsDir, "old-proj")));
    }

    [Fact]
    public async Task WriteInstructionFilesAsync_removes_unassigned_instruction_directories()
    {
        var agent = MakeAgent();
        var rolesDir = Path.Combine(_baseDir, "workspaces", agent.ContainerName, ".generated", "roles");
        Directory.CreateDirectory(Path.Combine(rolesDir, "_base"));
        Directory.CreateDirectory(Path.Combine(rolesDir, "old-role"));
        await File.WriteAllTextAsync(Path.Combine(rolesDir, "old-role", "system.md"), "stale");

        var files = new GeneratedFiles(
            "{}", "{}", "{}", null, null,
            [new RenderedInstruction("_base", "base body")],
            ProjectContextPlan.Empty);

        await _writer.WriteInstructionFilesAsync(agent, _baseDir, files);

        Assert.True(File.Exists(Path.Combine(rolesDir, "_base", "system.md")));
        Assert.False(Directory.Exists(Path.Combine(rolesDir, "old-role")));
    }

    [Theory]
    [InlineData("", "roles")]
    [InlineData(".generated", "config")]
    [InlineData(".generated", "projects")]
    [InlineData(".generated/roles", "roles")]
    [InlineData(".generated/projects", "projects")]
    [InlineData(".generated/roles/stale", "roles")]
    [InlineData(".generated/projects/stale", "projects")]
    [InlineData(".generated/projects/active", "projects")]
    public async Task Generated_writer_refuses_linked_paths_without_changing_the_target(string relativeLink, string area)
    {
        var agent = MakeAgent();
        var workspace = Path.Combine(_baseDir, "workspaces", agent.ContainerName);
        var link = relativeLink.Length == 0 ? workspace : Path.Combine(workspace, relativeLink);
        var outside = Path.Combine(_baseDir, "unrelated");
        var sentinel = Path.Combine(outside, "stale", "note.md");
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        Directory.CreateDirectory(Path.GetDirectoryName(sentinel)!);
        await File.WriteAllTextAsync(sentinel, "keep");
        Directory.CreateSymbolicLink(link, outside);

        var files = new GeneratedFiles("{}", "{}", "{}", null, null, null, ProjectContextPlan.Empty);
        var plan = new ProjectContextPlan([new ProjectContextAssignment("active", "context")]);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => area switch
        {
            "config" => _writer.WriteConfigFilesAsync(agent, _baseDir, files),
            "roles" => _writer.WriteInstructionFilesAsync(agent, _baseDir, files),
            _ => _writer.WriteProjectContextFilesAsync(agent, _baseDir, plan),
        });

        Assert.Contains("symbolic link or reparse point", error.Message);
        Assert.Equal("keep", await File.ReadAllTextAsync(sentinel));
        Assert.Equal(new[] { sentinel }, Directory.GetFiles(outside, "*", SearchOption.AllDirectories));
        Assert.Equal(outside, new DirectoryInfo(link).LinkTarget);
    }
}
