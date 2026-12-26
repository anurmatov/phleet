using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Fleet.Contracts;
using Fleet.Orchestrator.Data;
using Microsoft.EntityFrameworkCore;

namespace Fleet.Orchestrator.Services;

internal static partial class SkillFiles
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Writers = new();

    [GeneratedRegex(@"\A[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?\z")]
    private static partial Regex SlugPattern();

    internal static bool IsSlug(string? value) => value is not null && SlugPattern().IsMatch(value);

    internal static bool Fits(string? description, string? content) =>
        description is { Length: > 0 and <= 160 } && !string.IsNullOrWhiteSpace(description)
        && !description.Any(char.IsControl)
        && !description.Contains('\u2028') && !description.Contains('\u2029')
        && content is not null && Encoding.UTF8.GetByteCount(content) <= 64 * 1024;

    internal static string DirectoryFor(string baseDir, string container)
    {
        // The host source must never be nested in /workspace or any other writable agent bind.
        if (container.Length == 0 || !char.IsAsciiLetterOrDigit(container[0])
            || container.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '_' and not '.' and not '-'))
            throw new InvalidOperationException("Invalid skills container directory name.");
        return Path.GetFullPath(Path.Combine(baseDir, "agent-skills", container));
    }

    internal static async Task SyncAsync(
        OrchestratorDbContext db, Agent agent, string baseDir, CancellationToken ct)
    {
        var directory = DirectoryFor(baseDir, agent.ContainerName);
        var root = Path.GetDirectoryName(directory)!;
        var gate = Writers.GetOrAdd(directory, _ => new SemaphoreSlim(1));
        await gate.WaitAsync(ct);
        try
        {
            // Query inside the lock, so a delayed writer never republishes an old snapshot.
            var versions = await AssignedAsync(db, agent.Id, ct);
            Directory.CreateDirectory(NoLink(root));
            Directory.CreateDirectory(NoLink(directory));
            var entries = new List<SkillIndexEntry>();
            foreach (var version in versions)
            {
                var entry = version.Entry;
                if (!IsSlug(entry.Name) || !Fits(entry.Description, version.Content))
                    throw new InvalidOperationException("Invalid stored skill.");
                var slugDir = NoLink(Path.Combine(directory, entry.Name));
                Directory.CreateDirectory(slugDir);
                await ReplaceAsync(Path.Combine(slugDir, "SKILL.md"), version.Content, ct);
                entries.Add(entry);
            }

            var assigned = entries.Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var child in Directory.EnumerateDirectories(directory))
            {
                if (IsSlug(Path.GetFileName(child)) && !assigned.Contains(Path.GetFileName(child)))
                {
                    File.Delete(NoLink(Path.Combine(NoLink(child), "SKILL.md")));
                    Directory.Delete(child);
                }
            }
            await ReplaceAsync(Path.Combine(directory, "index.json"), JsonSerializer.Serialize(entries), ct);
        }
        finally
        {
            gate.Release();
        }
    }

    internal sealed record Playbook(SkillIndexEntry Entry, string Content);

    internal static async Task<Playbook[]> AssignedAsync(OrchestratorDbContext db, int agentId, CancellationToken ct = default)
    {
        var rows = await (
            from link in db.AgentSkills.AsNoTracking()
            join version in db.SkillVersions.AsNoTracking()
                on new { link.SkillId, VersionNumber = link.Skill.CurrentVersion }
                equals new { version.SkillId, version.VersionNumber }
            where link.AgentId == agentId && link.Skill.IsActive
            select new { link.Skill.Name, version.Description, version.Content, version.VersionNumber }
        ).ToListAsync(ct);
        return rows.OrderBy(v => v.Name, StringComparer.Ordinal)
            .Select(v => new Playbook(new(v.Name, v.Description, v.VersionNumber), v.Content)).ToArray();
    }

    internal static async Task<bool> MatchesAsync(
        string directory, IReadOnlyList<Playbook> expected)
    {
        try
        {
            NoLink(Path.GetDirectoryName(directory)!);
            NoLink(directory);
            var index = await File.ReadAllTextAsync(NoLink(Path.Combine(directory, "index.json")));
            if (JsonSerializer.Deserialize<SkillIndexEntry[]>(index) is not { } actual
                || !expected.Select(p => p.Entry).SequenceEqual(actual))
                return false;
            foreach (var playbook in expected)
            {
                if (!IsSlug(playbook.Entry.Name)) return false;
                var slugDir = NoLink(Path.Combine(directory, playbook.Entry.Name));
                var body = await File.ReadAllTextAsync(NoLink(Path.Combine(slugDir, "SKILL.md")));
                if (body != playbook.Content) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    internal static string NoLink(string path)
    {
        if (new FileInfo(path).LinkTarget is not null || new DirectoryInfo(path).LinkTarget is not null)
            throw new InvalidOperationException("A generated skills path must not be a symbolic link.");
        return path;
    }

    internal static async Task ReplaceAsync(string path, string content, CancellationToken ct)
    {
        NoLink(path);
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(temporary, content, ct);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    internal static async Task ReplaceAsync(string path, byte[] content, CancellationToken ct)
    {
        NoLink(path);
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllBytesAsync(temporary, content, ct);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
