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
}
