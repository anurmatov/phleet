using System.Text.Json;
using Fleet.Contracts;

namespace Fleet.Agent.Services;

/// <summary>The last good mounted index and the snapshot acknowledged by the provider.</summary>
public sealed class SkillsHolder
{
    private readonly string _path;
    private readonly object _gate = new();
    private SkillIndexEntry[]? _current;
    private SkillIndexEntry[]? _delivered;

    public SkillsHolder() : this("/app/skills/index.json") { }

    internal SkillsHolder(string path)
    {
        _path = path;
        Refresh();
    }

    public void Refresh()
    {
        lock (_gate)
        {
            try
            {
                _current = JsonSerializer.Deserialize<SkillIndexEntry[]>(File.ReadAllText(_path)) ?? [];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Old containers have no mount. Keep the last valid index on a read failure.
            }
        }
    }

    internal IReadOnlyList<SkillIndexEntry> Index()
    {
        Refresh();
        lock (_gate) return _current ?? [];
    }

    internal (string? Notice, SkillIndexEntry[]? Snapshot) Prepare()
    {
        Refresh();
        lock (_gate)
        {
            if (_current is null) return default;
            if (_delivered is null)
                return ($"[Available skills (current): {string.Join("; ", _current.Select(Describe))}{(_current.Length == 0 ? "none" : "")}]", _current);

            var changes = _current.Where(s => !_delivered.Contains(s))
                .Select(s => $"+ {Describe(s)}")
                .Concat(_delivered.Where(s => !_current.Any(c => c.Name == s.Name)).Select(s => $"- {s.Name}"))
                .ToArray();
            return (changes.Length > 0 ? $"[Skills changed: {string.Join("; ", changes)}]" : null, _current);
        }
    }

    internal void Delivered(SkillIndexEntry[]? snapshot)
    {
        if (snapshot is null) return;
        lock (_gate) _delivered = snapshot;
    }

    internal static string Describe(SkillIndexEntry skill) => $"{skill.Name} — {skill.Description} -> {skill.Path}";
}
