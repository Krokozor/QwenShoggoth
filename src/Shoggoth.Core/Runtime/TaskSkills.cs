using System.Text.RegularExpressions;

namespace Shoggoth.Core.Runtime;

public sealed record TaskSkill(string Id, string Title, string Summary);

/// <summary>Read only local Markdown. Skill IDs resolve through the loaded catalog, never through caller paths.</summary>
public sealed class TaskSkills
{
    private readonly Dictionary<string, string> _paths = new();
    public IReadOnlyList<TaskSkill> Entries { get; }

    public TaskSkills(string directory)
    {
        var entries = new List<TaskSkill>();
        Entries = entries;
        if (!Directory.Exists(directory)) return;
        foreach (var dir in Directory.EnumerateDirectories(directory).Order(StringComparer.Ordinal))
        {
            var id = Path.GetFileName(dir);
            var file = Path.Combine(dir, "SKILL.md");
            if (!Regex.IsMatch(id, @"\A[a-z0-9_-]{1,48}\z") || !Readable(file)) continue;
            using var reader = File.OpenText(file);
            var title = reader.ReadLine();
            var summary = reader.ReadLine();
            if (title == null || !title.StartsWith("# ") || title.Length > 90 ||
                string.IsNullOrWhiteSpace(summary) || summary.Length > 240) continue;
            entries.Add(new(id, title[2..], summary));
            _paths[id] = file;
        }
    }

    private static bool Readable(string file)
    {
        var info = new FileInfo(file);
        return info.Exists && info.Length is > 0 and <= 32768 &&
            !info.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
            !info.Directory!.Attributes.HasFlag(FileAttributes.ReparsePoint);
    }

    public string Hint(string? selected)
    {
        var entry = Entries.FirstOrDefault(e => e.Id == selected);
        return entry == null ? "" :
            $"\n\nИнструкция «{entry.Title}» — {entry.Summary}\nОткрыть через project_guidance (action=skill).";
    }

    public string Read(string? selected)
    {
        if (selected == null || !_paths.TryGetValue(selected, out var file) || !Readable(file))
            return "Error: нет доступной инструкции для задачи.";
        return File.ReadAllText(file);
    }
}
