using System.Text.Json;
using Fleet.Contracts;
using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;
using Microsoft.EntityFrameworkCore;

namespace Fleet.Orchestrator.Application;

/// <summary>Shared skill operations for authenticated REST and grant-filtered MCP.</summary>
internal static class SkillOperations
{
    private static readonly SemaphoreSlim Writes = new(1);
    internal sealed record SkillBody(string? Name, string? Description, string? Content);
    internal sealed record RollbackBody(int Version);

    internal static async Task<IResult> Run(IServiceProvider services, bool write,
        Func<OrchestratorDbContext, Task<IResult>> action, CancellationToken ct = default)
    {
        if (services.GetService<OrchestratorDbContext>() is not { } db)
            return Results.StatusCode(503);
        if (!write) return await action(db);
        await Writes.WaitAsync(ct);
        try { return await action(db); }
        finally { Writes.Release(); }
    }

    internal static async Task<IResult> List(OrchestratorDbContext db) =>
        Results.Ok(await db.Skills.AsNoTracking().OrderBy(s => s.Name)
            .Select(s => new
            {
                s.Name, s.IsActive, s.CurrentVersion,
                Description = s.Versions.Where(v => v.VersionNumber == s.CurrentVersion)
                    .Select(v => v.Description).FirstOrDefault(),
            }).ToListAsync());

    internal static async Task<IResult> Get(OrchestratorDbContext db, string slug)
    {
        var skill = await Find(db, slug);
        return skill is null ? Results.NotFound() : Results.Ok(new
        {
            skill.Name, skill.IsActive, skill.CurrentVersion,
            Versions = skill.Versions.OrderByDescending(v => v.VersionNumber)
                .Select(v => new { v.VersionNumber, v.Description, v.Content, v.CreatedAt }),
        });
    }

    internal static async Task<IResult> Create(OrchestratorDbContext db, SkillBody body)
    {
        if (!SkillFiles.IsSlug(body.Name) || !SkillFiles.Fits(body.Description, body.Content))
            return Results.BadRequest();
        if (await db.Skills.AnyAsync(s => s.Name == body.Name))
            return Results.Conflict();
        db.Skills.Add(new Skill
        {
            Name = body.Name!,
            Versions = [new() { VersionNumber = 1, Description = body.Description!, Content = body.Content! }],
        });
        await db.SaveChangesAsync();
        return Results.Created($"/api/skills/{body.Name}", new { body.Name, Version = 1 });
    }

    internal static async Task<IResult> Update(IServiceProvider services, OrchestratorDbContext db, string slug, SkillBody body)
    {
        if (!SkillFiles.Fits(body.Description, body.Content) || body.Name is not null && body.Name != slug)
            return Results.BadRequest();
        var skill = await Find(db, slug);
        if (skill is null) return Results.NotFound();
        if (!skill.IsActive) return Results.Conflict();
        AddVersion(skill, body.Description!, body.Content!);
        return await SaveAssigned(services, db, skill);
    }

    internal static async Task<IResult> Rollback(IServiceProvider services, OrchestratorDbContext db, string slug, RollbackBody body)
    {
        var skill = await Find(db, slug);
        if (skill is null) return Results.NotFound();
        if (!skill.IsActive) return Results.Conflict();
        var source = skill.Versions.Find(v => v.VersionNumber == body.Version);
        if (source is null) return Results.NotFound();
        AddVersion(skill, source.Description, source.Content);
        return await SaveAssigned(services, db, skill);
    }

    internal static async Task<IResult> Archive(IServiceProvider services, OrchestratorDbContext db, string slug)
    {
        var skill = await Find(db, slug);
        if (skill is null) return Results.NotFound();
        var links = await db.AgentSkills.Where(a => a.SkillId == skill.Id).Include(a => a.Agent).ToListAsync();
        // A retry after a failed publication can no longer recover the old assignments.
        var agents = skill.IsActive ? links.Select(a => a.Agent).ToList() : await db.Agents.ToListAsync();
        skill.IsActive = false;
        db.AgentSkills.RemoveRange(links);
        await db.SaveChangesAsync();
        return Results.Ok(new { Sync = await Publish(services, db, agents) });
    }

    internal static async Task<IResult> GetAssigned(IServiceProvider services, OrchestratorDbContext db, string agent)
    {
        var target = await db.Agents.FirstOrDefaultAsync(a => a.Name == agent);
        if (target is null) return Results.NotFound();
        var index = await db.AgentSkills.AsNoTracking()
            .Where(a => a.AgentId == target.Id && a.Skill.IsActive)
            .Select(a => new SkillIndexEntry(a.Skill.Name,
                a.Skill.Versions.Where(v => v.VersionNumber == a.Skill.CurrentVersion)
                    .Select(v => v.Description).First(), a.Skill.CurrentVersion)).ToListAsync();
        var status = await MountStatus(services, target);
        if (status == "synced" && !await SkillFiles.MatchesIndexAsync(
                SkillDirectory(services, target), index.OrderBy(s => s.Name, StringComparer.Ordinal).ToArray()))
            status = "not_synced";
        return Results.Ok(new { Assigned = index.Select(s => s.Name), Status = status });
    }
    private static Task<Skill?> Find(OrchestratorDbContext db, string slug) =>
        SkillFiles.IsSlug(slug) ? db.Skills.Include(s => s.Versions).SingleOrDefaultAsync(s => s.Name == slug)
            : Task.FromResult<Skill?>(null);

    private static void AddVersion(Skill skill, string description, string content) =>
        skill.Versions.Add(new() { VersionNumber = ++skill.CurrentVersion, Description = description, Content = content });

    private static async Task<IResult> SaveAssigned(IServiceProvider services, OrchestratorDbContext db, Skill skill)
    {
        await db.SaveChangesAsync();
        var agents = await db.AgentSkills.Where(a => a.SkillId == skill.Id).Select(a => a.Agent).ToListAsync();
        return Results.Ok(new { Version = skill.CurrentVersion, Sync = await Publish(services, db, agents) });
    }

    internal static async Task<IResult> Assign(IServiceProvider services, OrchestratorDbContext db, string agent, string slug, bool add)
    {
        var target = await db.Agents.FirstOrDefaultAsync(a => a.Name == agent);
        var skill = await Find(db, slug);
        if (target is null || skill is null) return Results.NotFound();
        if (add && !skill.IsActive) return Results.Conflict();
        var link = await db.AgentSkills.FindAsync(target.Id, skill.Id);
        if (add && link is null) db.AgentSkills.Add(new() { AgentId = target.Id, SkillId = skill.Id });
        if (!add && link is not null) db.AgentSkills.Remove(link);
        await db.SaveChangesAsync();
        return Results.Ok(new { Sync = await Publish(services, db, [target]) });
    }

    private static async Task<List<object>> Publish(IServiceProvider services, OrchestratorDbContext db, IEnumerable<Agent> agents)
    {
        var results = new List<object>();
        foreach (var agent in agents)
        {
            string status;
            try
            {
                var root = ProvisioningOptions.From(services.GetRequiredService<IConfiguration>()).RequireBaseDir();
                await SkillFiles.SyncAsync(db, agent, root, CancellationToken.None);
                if (services.GetService<AgentConfigPublisherService>() is { } publisher)
                {
                    var target = string.IsNullOrWhiteSpace(agent.ShortName) ? agent.Name : agent.ShortName;
                    await publisher.PublishDirectiveToAgentAsync(target, JsonSerializer.Serialize(new ConfigUpdateMessage
                    {
                        TargetAgent = target, SkillsChanged = true,
                    }), RelayMessageType.ConfigUpdate);
                }
                status = await MountStatus(services, agent);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                status = "not_synced";
            }
            results.Add(new { Agent = agent.Name, Status = status });
        }
        return results;
    }

    private static async Task<string> MountStatus(IServiceProvider services, Agent agent)
    {
        var inspect = await services.GetRequiredService<DockerService>().InspectContainerAsync(agent.ContainerName);
        if (inspect is null) return "not_running";
        using var json = JsonDocument.Parse(inspect);
        var expected = SkillDirectory(services, agent);
        return json.RootElement.TryGetProperty("Mounts", out var mounts) && mounts.EnumerateArray().Any(m =>
            m.TryGetProperty("Destination", out var path) && path.GetString() == "/app/skills"
            && m.TryGetProperty("Source", out var source) && source.GetString() == expected
            && m.TryGetProperty("RW", out var writable) && writable.ValueKind == JsonValueKind.False)
                ? "synced" : "rollout_required";
    }

    private static string SkillDirectory(IServiceProvider services, Agent agent) =>
        SkillFiles.DirectoryFor(ProvisioningOptions.From(services.GetRequiredService<IConfiguration>()).RequireBaseDir(),
            agent.ContainerName);
}
