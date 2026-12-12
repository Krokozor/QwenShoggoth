using System.Security.Cryptography;
using System.Text.Json;
using Shoggoth.Core.IO;
using Shoggoth.Core.Security;

namespace Shoggoth.Core.Runtime;

public sealed record ProjectRule(Guid Id, string Text, string File, string Symbol, string Test, string Sha256);

/// <summary>One human-edited rulebook per project. The reader's files determine freshness.</summary>
public sealed class ProjectGuidance(string directory)
{
    private readonly string _file = Path.Combine(directory, "project-rules.json");
    private readonly object _gate = new();
    private bool _closed;

    public void Close() { lock (_gate) _closed = true; }

    private List<ProjectRule> Read() => File.Exists(_file)
        ? JsonSerializer.Deserialize<List<ProjectRule>>(File.ReadAllText(_file)) ?? throw new InvalidDataException()
        : [];

    public IReadOnlyList<ProjectRule> List() { lock (_gate) return Read(); }

    public ProjectRule Save(ProjectRule? previous, string root, string text, string file, string symbol, string test)
    {
        if (new[] { text, file, symbol, test }.Any(string.IsNullOrWhiteSpace) ||
            text.Length > 500 || file.Length > 300 || symbol.Length > 160 || test.Length > 300)
            throw new InvalidOperationException("Нужны правило, путь, символ и проверочный тест в пределах лимитов.");
        file = file.Trim().Replace('\\', '/');
        var hash = SourceHash(root, file);
        var rule = new ProjectRule(previous?.Id ?? Guid.NewGuid(), SecretRedactor.Redact(text.Trim()), file,
            SecretRedactor.Redact(symbol.Trim()), SecretRedactor.Redact(test.Trim()), hash);
        Change(previous, rule);
        return rule;
    }

    public void Remove(ProjectRule previous) => Change(previous, null);

    private void Change(ProjectRule? previous, ProjectRule? next)
    {
        lock (_gate)
        {
            if (_closed) throw new InvalidOperationException("Проект закрыт.");
            var rules = Read();
            if (previous != null && !rules.Remove(previous))
                throw new InvalidOperationException("Запись изменилась. Обновите список.");
            if (next != null) rules.Insert(0, next);
            AtomicFile.WriteAllText(_file, JsonSerializer.Serialize(rules));
        }
    }

    private static string SourceHash(string root, string file)
    {
        var current = Path.GetFullPath(root);
        if (Path.IsPathRooted(file) || file.Contains(':') || file.Contains('\\'))
            throw new InvalidOperationException("Нужен относительный путь в рабочей копии.");
        foreach (var part in file.Split('/'))
        {
            if (part is "" or "." or ".." || part.Equals(".git", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Недопустимый путь к источнику.");
            current = Path.Combine(current, part);
            if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException("Ссылки на внешние источники не поддерживаются.");
        }
        using var stream = File.OpenRead(current);
        if (stream.Length > 4 * 1024 * 1024) throw new InvalidOperationException("Источник больше 4 МБ.");
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    public static bool Current(ProjectRule rule, string root)
    {
        try { return SourceHash(root, rule.File) == rule.Sha256; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    public string ForReader(string root, string? filter = null)
    {
        var entries = List().Where(rule => string.IsNullOrWhiteSpace(filter) ||
            rule.File.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
            rule.Symbol.Contains(filter, StringComparison.OrdinalIgnoreCase)).Take(5);
        var lines = new List<string>();
        foreach (var rule in entries)
        {
            var advice = Current(rule, root) ? rule.Text : "Перепроверить — источник изменился или недоступен.";
            lines.Add($"{rule.File} · {rule.Symbol} · SHA256 {rule.Sha256}\nТест — {rule.Test}\n{advice}");
        }
        return lines.Count == 0 ? "Правила не найдены." : string.Join("\n\n", lines);
    }
}
