using System.Text.Json;
using Fleet.Contracts;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Fleet.Orchestrator.Tests.Services;

public sealed class SkillFilesTests
{
    [Theory]
    [InlineData("../outside")]
    [InlineData("skill\n")]
    [InlineData("Uppercase")]
    [InlineData("a/b")]
    public void InvalidSlugIsRejected(string value) => Assert.False(SkillFiles.IsSlug(value));

    [Fact]
    public async Task HostEditsAndDeassignmentReconcileOutsideTheWorkspace()
    {
        using var root = new TempDirectory();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new OrchestratorDbContext(new DbContextOptionsBuilder<OrchestratorDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var agent = new Agent
        {
            Name = "agent-a", DisplayName = "Agent A", Role = "test", Model = "test",
            ContainerName = "agent-a",
        };
        var skill = new Skill
        {
            Name = "test-skill",
            Versions = [new() { VersionNumber = 1, Description = "First trigger", Content = "First body" }],
        };
        db.AgentSkills.Add(new() { Agent = agent, Skill = skill });
        await db.SaveChangesAsync();

        var directory = Path.Combine(root.Path, "agent-skills", agent.ContainerName);
        var file = Path.Combine(directory, skill.Name, "SKILL.md");
        var index = Path.Combine(directory, "index.json");
        await SkillFiles.SyncAsync(db, agent, root.Path, default);
        Assert.Equal("First body", await File.ReadAllTextAsync(file));
        Assert.False(Directory.Exists(Path.Combine(root.Path, "workspaces")));
        Assert.Equal(new SkillIndexEntry("test-skill", "First trigger", 1),
            Assert.Single(JsonSerializer.Deserialize<SkillIndexEntry[]>(await File.ReadAllTextAsync(index))!));

        skill.Versions.Add(new() { VersionNumber = 2, Description = "Second trigger", Content = "Second body" });
        skill.CurrentVersion = 2;
        await db.SaveChangesAsync();
        await SkillFiles.SyncAsync(db, agent, root.Path, default);
        Assert.Equal("Second body", await File.ReadAllTextAsync(file));
        var expected = await SkillFiles.AssignedAsync(db, agent.Id);
        Assert.True(await SkillFiles.MatchesAsync(directory, expected));
        await File.WriteAllTextAsync(file, "stale body");
        Assert.False(await SkillFiles.MatchesAsync(directory, expected));
        File.Delete(file);
        Directory.CreateDirectory(file);
        await Assert.ThrowsAnyAsync<IOException>(() => SkillFiles.SyncAsync(db, agent, root.Path, default));
        Assert.False(await SkillFiles.MatchesAsync(directory, expected));
        Directory.Delete(file);
        await SkillFiles.SyncAsync(db, agent, root.Path, default);
        Assert.True(await SkillFiles.MatchesAsync(directory, expected));
        db.AgentSkills.Remove(await db.AgentSkills.SingleAsync());
        await db.SaveChangesAsync();
        await SkillFiles.SyncAsync(db, agent, root.Path, default);
        Assert.False(File.Exists(file));
        Assert.Equal("[]", await File.ReadAllTextAsync(index));
        Assert.True(await SkillFiles.MatchesAsync(directory, []));
        Assert.False(await SkillFiles.MatchesAsync(directory, [new(new("test-skill", "Second trigger", 2), "Second body")]));

        if (!OperatingSystem.IsWindows())
        {
            var writable = Directory.CreateDirectory(Path.Combine(root.Path, "workspaces", "alias")).FullName;
            Directory.CreateSymbolicLink(Path.Combine(root.Path, "agent-skills", "alias"), writable);
            agent.ContainerName = "alias";
            await Assert.ThrowsAsync<InvalidOperationException>(() => SkillFiles.SyncAsync(db, agent, root.Path, default));
            Assert.Empty(Directory.EnumerateFileSystemEntries(writable));
        }
    }

    [Fact]
    public async Task SkillSync_PreservesAvatarFilesAndUsersJson()
    {
        using var root = new TempDirectory();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new OrchestratorDbContext(new DbContextOptionsBuilder<OrchestratorDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();

        var agent = new Agent
        {
            Name = "agent-a", DisplayName = "Agent A", Role = "test", Model = "test",
            ContainerName = "agent-a",
        };
        var skill = new Skill
        {
            Name = "test-skill",
            Versions = [new() { VersionNumber = 1, Description = "Trigger", Content = "Body" }],
        };
        db.AgentSkills.Add(new() { Agent = agent, Skill = skill });
        await db.SaveChangesAsync();

        var directory = Directory.CreateDirectory(Path.Combine(root.Path, "agent-skills", agent.ContainerName)).FullName;
        var preserved = new Dictionary<string, byte[]>
        {
            ["users.json"] = "[]"u8.ToArray(),
            ["avatar.png"] = [0x89, 0x50, 0x4E, 0x47],
            ["avatar.jpg"] = [0xFF, 0xD8, 0xFF, 0xE0],
            ["avatar.webp"] = "RIFFWEBP"u8.ToArray(),
        };
        foreach (var (name, bytes) in preserved)
            await File.WriteAllBytesAsync(Path.Combine(directory, name), bytes);

        await SkillFiles.SyncAsync(db, agent, root.Path, default);
        Assert.True(await SkillFiles.MatchesAsync(directory, await SkillFiles.AssignedAsync(db, agent.Id)));
        foreach (var (name, bytes) in preserved)
            Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(directory, name)));

        // Unassigning all skills cleans up the skill directory while keeping avatar.* and users.json.
        db.AgentSkills.Remove(await db.AgentSkills.SingleAsync());
        await db.SaveChangesAsync();
        await SkillFiles.SyncAsync(db, agent, root.Path, default);
        Assert.True(await SkillFiles.MatchesAsync(directory, []));
        foreach (var (name, bytes) in preserved)
            Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(directory, name)));
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory().FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
