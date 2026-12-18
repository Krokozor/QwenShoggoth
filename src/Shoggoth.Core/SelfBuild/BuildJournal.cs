using System.Text.Json;
using Shoggoth.Core.IO;
using Shoggoth.Core.Serialization;

namespace Shoggoth.Core.SelfBuild;

/// <summary>
/// Исход сборки (run/journal.json). Wire-формат — snake_case
/// (DomainJson.JsonStringEnumConverter): deployed / failed_build / failed_tests /
/// failed_gate / failed_pre_check — значения стабильны, журнал читается
/// лаунчером и UI.
/// </summary>
public enum BuildStatus
{
    Deployed,
    FailedBuild,
    FailedTests,
    FailedGate,

    /// <summary>
    /// Roslyn pre-check (ROSLYN.md волна 2) не пройден: ошибки компиляции
    /// домашнего солюшена — до publish не дошли.
    /// </summary>
    FailedPreCheck,
}

/// <summary>Запись журнала сборок (run/journal.json — паттерн QP: «последняя сборка»).</summary>
public sealed class BuildJournalEntry
{
    public required string Id { get; set; }

    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;

    public required BuildStatus Status { get; set; }

    /// <summary>
    /// Тесты были пропущены (RunTests=false — тумблер «🧪» в лаунчере):
    /// версия задеплоена без проверки тест-гейта. У старых записей поля
    /// нет — при чтении получается false (дефолт System.Text.Json).
    /// </summary>
    public bool TestsSkipped { get; set; }
}

/// <summary>Журнал сборок: append-only список с капом (старые записи выпадают).</summary>
public static class BuildJournal
{
    private const string FileName = "journal.json";
    private const int MaxEntries = 50;

    public static IReadOnlyList<BuildJournalEntry> Read(string runDir)
    {
        var path = Path.Combine(runDir, FileName);
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<BuildJournalEntry>>(
                File.ReadAllText(path), DomainJson.Options) ?? [];
        }
        catch (JsonException)
        {
            // Битый журнал не роняет самосборку (§16.16).
            return [];
        }
    }

    public static void Append(string runDir, BuildJournalEntry entry)
    {
        var entries = Read(runDir).ToList();
        entries.Add(entry);
        if (entries.Count > MaxEntries)
        {
            entries = entries.TakeLast(MaxEntries).ToList();
        }

        AtomicFile.WriteAllText(
            Path.Combine(runDir, FileName),
            JsonSerializer.Serialize(entries, DomainJson.Options));
    }
}