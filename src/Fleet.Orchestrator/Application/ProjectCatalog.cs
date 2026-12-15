using System.Text.RegularExpressions;
using Fleet.Orchestrator.Data;
using Microsoft.EntityFrameworkCore;

namespace Fleet.Orchestrator.Application;

// Only fixed messages from this exception cross the REST and MCP boundaries.
internal sealed class CatalogError(string message, int status = 400) : Exception(message)
{
    public int Status { get; } = status;
}

public sealed class ProjectCatalog(IServiceProvider services)
{
    private OrchestratorDbContext Db => services.GetService<OrchestratorDbContext>()
        ?? throw new CatalogError("Project storage is unavailable.", 503);

    public async Task<ProjectList> ListAsync(CancellationToken ct)
    {
        var db = Db;
        var projects = await db.ProjectContexts.AsNoTracking().OrderBy(p => p.Name).ToListAsync(ct);
        var members = await db.AgentProjects.Select(m => new { m.ProjectName, m.Agent.Name }).OrderBy(m => m.Name).ToListAsync(ct);
        var links = await db.ProjectRepositories.Select(l => new { l.ProjectId, l.Repository.Name }).OrderBy(l => l.Name).ToListAsync(ct);
        var repos = await db.Repositories.OrderBy(r => r.Name).Select(r => new ProjectRepo(
            r.Name, r.FullName, r.IsActive, r.GitHubAppId, r.GitHubInstallationId, r.GitHubRepositoryId)).ToArrayAsync(ct);
        var agents = await db.Agents.OrderBy(a => a.Name).Select(a => a.Name).ToArrayAsync(ct);
        return new(projects.Select(p => new ProjectSummary(p.Name, p.Description, p.IsActive, p.CurrentVersion,
            members.Where(m => m.ProjectName.Equals(p.Name, StringComparison.OrdinalIgnoreCase)).Select(m => m.Name).ToArray(),
            links.Where(l => l.ProjectId == p.Id).Select(l => l.Name).ToArray())).ToArray(), repos, agents);
    }

    public async Task ChangeAsync(ProjectChange change, WriteCaller caller, CancellationToken ct)
    {
        var db = Db;
        var name = change.Name?.Trim();
        var value = change.Value?.Trim();
        if (string.IsNullOrEmpty(name) || !Regex.IsMatch(name, @"\A[a-zA-Z0-9_-]{1,100}\z"))
            throw new CatalogError("Choose a project name with 1–100 letters, digits, underscores or hyphens.");
        if (value?.Length > 500) throw new CatalogError("Use at most 500 characters.");
        var project = await db.ProjectContexts.SingleOrDefaultAsync(p => p.Name == name, ct);
        if (change.Action == "create")
        {
            if (project is not null) throw new CatalogError("Project already exists.", 409);
            // The project can exist before its first written instructions.
            db.ProjectContexts.Add(new ProjectContext
            {
                Name = name, Description = value,
                Versions = [new ProjectContextVersion { Content = "", VersionNumber = 1, CreatedBy = caller.Tag, Reason = "Project created" }],
            });
        }
        else
        {
            if (project is null) throw new CatalogError("Project not found.", 404);
            switch (change.Action)
            {
                case "describe": project.Description = value; break;
                case "archive": project.IsActive = false; break;
                case "restore": project.IsActive = true; break;
                case "assign":
                case "unassign":
                    if (string.IsNullOrEmpty(value)) throw new CatalogError("Choose an agent.");
                    var outcome = await services.GetRequiredService<AgentConfigWriter>().UpdateAsync(value,
                        new AgentConfigPatch { Membership = (project.Name, change.Action == "assign") }, caller, ct);
                    if (!outcome.Saved) throw new CatalogError("Could not update this agent. Check its configuration.", 409);
                    if (outcome.NotDelivered is not null) throw new CatalogError("Saved, but delivery failed. Refresh agent status.", 503);
                    return;
                case "link":
                case "unlink":
                    var repo = await db.Repositories.SingleOrDefaultAsync(r => r.Name == value, ct)
                        ?? throw new CatalogError("Repository not found.", 404);
                    await LinkAsync(project, repo, change.Action == "link", ct);
                    break;
                default: throw new CatalogError("Unknown project operation.");
            }
            project.UpdatedAt = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
    }

    private async Task LinkAsync(ProjectContext project, Repository repo, bool add, CancellationToken ct)
    {
        var link = repo.Id == 0 ? null : await Db.ProjectRepositories.FindAsync([project.Id, repo.Id], ct);
        if (add && link is null) Db.ProjectRepositories.Add(new ProjectRepository { Project = project, Repository = repo });
        if (!add && link is not null) Db.ProjectRepositories.Remove(link);
    }

    // Call only with a repository verified against a fresh installation listing.
    internal async Task<ProjectRepo> ImportAsync(GitHubImport request, GitHubRepo source, CancellationToken ct)
    {
        var db = Db;
        var project = string.IsNullOrEmpty(request.Project) ? null :
            await db.ProjectContexts.SingleOrDefaultAsync(p => p.Name == request.Project && p.IsActive, ct)
                ?? throw new CatalogError("Project not found.", 404);
        var repo = await db.Repositories.SingleOrDefaultAsync(r => r.GitHubRepositoryId == source.Id, ct);
        var byName = await db.Repositories.SingleOrDefaultAsync(r => r.FullName == source.FullName, ct);
        if ((byName?.GitHubRepositoryId is long bound && bound != source.Id) ||
            (repo is not null && byName is not null && repo.Id != byName.Id))
            throw new CatalogError("This repository name belongs to a different saved repository.", 409);
        repo ??= byName;
        if (repo is null)
        {
            var alias = request.Alias?.Trim();
            if (string.IsNullOrEmpty(alias))
            {
                alias = Regex.Replace(source.FullName.Split('/')[1], @"[^A-Za-z0-9_-]", "-");
                if (await db.Repositories.AnyAsync(r => r.Name == alias, ct))
                    alias = $"{alias[..Math.Min(78, alias.Length)]}-{source.Id}";
            }
            if (!Regex.IsMatch(alias, @"\A[A-Za-z0-9_-]{1,100}\z")) throw new CatalogError("Invalid repository alias.");
            repo = new Repository { Name = alias, FullName = source.FullName };
            db.Repositories.Add(repo);
        }
        repo.FullName = source.FullName;
        repo.GitHubRepositoryId = source.Id;
        repo.GitHubInstallationId = request.InstallationId;
        repo.GitHubAppId = request.AppId;
        repo.UpdatedAt = DateTime.UtcNow;
        if (project is not null) await LinkAsync(project, repo, true, ct);
        await db.SaveChangesAsync(ct);
        return new(repo.Name, repo.FullName, repo.IsActive, repo.GitHubAppId, repo.GitHubInstallationId, repo.GitHubRepositoryId);
    }
}
