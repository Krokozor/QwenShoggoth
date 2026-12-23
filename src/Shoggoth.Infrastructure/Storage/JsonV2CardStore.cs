using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Shoggoth.Core.BoardV2;
using Shoggoth.Core.IO;

namespace Shoggoth.Infrastructure.Storage;

/// <summary>
/// Хранилище карточек V2 на папках (KANBAN_V2.md §5). Прямой файловый IO
/// поверх <see cref="AtomicFile"/>: `JsonFileStore.Read` при битом файле
/// каранетирует его и возвращает `null` — для V2 повреждение карточки должно
/// быть видно, а не стирать карточку.
/// </summary>
public sealed class JsonV2CardStore : IV2CardStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    private static readonly JsonSerializerOptions CompactOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    private readonly string _root;
    private readonly List<int> _damagedIds = [];
    private readonly HashSet<string> _warnedCorrupt = new(StringComparer.Ordinal);

    public JsonV2CardStore(string root) => _root = Path.GetFullPath(root);

    public IReadOnlyList<int> DamagedIds => _damagedIds.ToArray();

    /// <summary>
    /// Вызывается при обнаружении битого assignments.json (путь + описание).
    /// Хост подключает к логированию; исключение из хука не должно ломать чтение.
    /// </summary>
    public Action<string>? CorruptFile { get; set; }

    private string CardDir(int id) => Path.Combine(_root, "cards", id.ToString(CultureInfo.InvariantCulture));

    private string CardFile(int id) => Path.Combine(CardDir(id), "card.json");

    public V2Card? Load(int id)
    {
        var path = CardFile(id);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<V2Card>(File.ReadAllText(path), JsonOptions)
                   ?? throw new DamagedCardException(id);
        }
        catch (JsonException)
        {
            throw new DamagedCardException(id);
        }
    }

    public void Save(V2Card card)
    {
        Directory.CreateDirectory(CardDir(card.Id));
        AtomicFile.WriteAllText(CardFile(card.Id), JsonSerializer.Serialize(card, JsonOptions));
    }

    public IReadOnlyList<V2Card> List(bool includeDeleted = false)
    {
        _damagedIds.Clear();
        var result = new List<V2Card>();
        var cardsDir = Path.Combine(_root, "cards");
        if (!Directory.Exists(cardsDir))
        {
            return result;
        }

        foreach (var dir in Directory.EnumerateDirectories(cardsDir))
        {
            if (!int.TryParse(Path.GetFileName(dir), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
            {
                continue; // не папка карточки (например, trash) — не наша забота
            }

            try
            {
                if (Load(id) is { } card && (includeDeleted || !card.IsDeleted))
                {
                    result.Add(card);
                }
            }
            catch (DamagedCardException)
            {
                _damagedIds.Add(id);
            }
        }

        return result.OrderBy(card => card.CreatedAt).ThenBy(card => card.Id).ToList();
    }

    public int AllocateId()
    {
        var path = Path.Combine(_root, "id-counter.json");
        var counterNext = 0;
        var counterUsable = false;
        try
        {
            if (File.Exists(path))
            {
                counterNext = JsonSerializer.Deserialize<IdCounter>(File.ReadAllText(path), JsonOptions)?.Next ?? 0;
                counterUsable = counterNext >= 1;
            }
        }
        catch (JsonException)
        {
            // Битый счётчик — самолечение ниже.
        }

        int next;
        if (counterUsable)
        {
            // Обычный путь — O(1): инкремент сохранённого числа. Счётчик —
            // единственный владелец выданных ID и всегда опережает max по карточкам
            // (пишется до создания карточки), поэтому скан доски не нужен.
            next = counterNext;
        }
        else
        {
            // Счётчик пропал/битый: самолечение по максимуму существующих карточек
            // (паттерн MessageIdState, KANBAN_V2.md §5). Скан — только здесь.
            var maxExisting = List(includeDeleted: true).Select(card => card.Id).DefaultIfEmpty(0).Max();
            next = Math.Max(maxExisting + 1, 1);
        }

        Directory.CreateDirectory(_root);
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(new IdCounter { Next = next + 1 }, JsonOptions));
        return next;
    }

    public IReadOnlyList<CardAssignment> LoadAssignments()
    {
        var path = Path.Combine(_root, "assignments.json");
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<CardAssignment>>(File.ReadAllText(path), JsonOptions) ?? [];
        }
        catch (JsonException ex)
        {
            // D-2 (аудит 2026-12-23): битый файл — не «пустой список», а карантин
            // + предупреждение. Иначе следующий Assign/Unassign перечитает
            // пустой список и перезапишет файл одной карточкой — остальные
            // назначения потеряются безвозвратно.
            ReportCorrupt(path, ex);
            QuarantineCorrupt(path);
            return [];
        }
    }

    private void ReportCorrupt(string path, JsonException ex)
    {
        if (!_warnedCorrupt.Add(path))
        {
            return; // уже предупредили — не спамим лог на повторных чтениях
        }

        try
        {
            CorruptFile?.Invoke($"{path}: битый JSON ({ex.Message})");
        }
        catch
        {
            // хук логирования не должен ломать чтение
        }
    }

    private static void QuarantineCorrupt(string path)
    {
        try
        {
            var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
            File.Move(path, path + ".corrupt-" + stamp);
        }
        catch (IOException)
        {
            // файл занят (антивирус, другой процесс) — оставляем на месте;
            // следующее чтение повторит попытку.
        }
    }

    public void SaveAssignments(IReadOnlyList<CardAssignment> assignments)
    {
        Directory.CreateDirectory(_root);
        AtomicFile.WriteAllText(Path.Combine(_root, "assignments.json"),
            JsonSerializer.Serialize(assignments.ToList(), JsonOptions));
    }

    public void AppendJournal(int id, JournalEntry entry)
    {
        Directory.CreateDirectory(CardDir(id));
        var line = JsonSerializer.Serialize(entry, CompactOptions) + Environment.NewLine;
        using var stream = new FileStream(
            Path.Combine(CardDir(id), "journal.jsonl"),
            FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        using var writer = new StreamWriter(stream);
        writer.Write(line);
    }

    public IReadOnlyList<JournalEntry> ReadJournal(int id)
    {
        var path = Path.Combine(CardDir(id), "journal.jsonl");
        if (!File.Exists(path))
        {
            return [];
        }

        var result = new List<JournalEntry>();
        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            try
            {
                if (JsonSerializer.Deserialize<JournalEntry>(line, CompactOptions) is { } entry)
                {
                    result.Add(entry);
                }
            }
            catch (JsonException)
            {
                // Битая строка журнала — пропускаем, история цела.
            }
        }

        return result;
    }

    public string? ReadDescription(int id, string file) =>
        File.Exists(Path.Combine(CardDir(id), "versions", file))
            ? File.ReadAllText(Path.Combine(CardDir(id), "versions", file))
            : null;

    public void WriteVersion(int id, string file, string text)
    {
        var path = Path.Combine(CardDir(id), "versions", file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // CreateNew: версии не перезаписываются (KANBAN_V2.md §5).
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        using var writer = new StreamWriter(stream);
        writer.Write(text);
    }

    public IReadOnlyList<DescriptionVersion> ReadVersionIndex(int id)
    {
        var path = Path.Combine(CardDir(id), "versions", "index.json");
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<DescriptionVersion>>(File.ReadAllText(path), JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public void SaveVersionIndex(int id, IReadOnlyList<DescriptionVersion> versions)
    {
        var dir = Path.Combine(CardDir(id), "versions");
        Directory.CreateDirectory(dir);
        AtomicFile.WriteAllText(Path.Combine(dir, "index.json"),
            JsonSerializer.Serialize(versions.ToList(), JsonOptions));
    }

    private string AttachmentsDir(int id) => Path.Combine(CardDir(id), "attachments");

    public void WriteAttachment(int id, string fileName, byte[] bytes)
    {
        var dir = AttachmentsDir(id);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, fileName), bytes);
    }

    public void DeleteAttachment(int id, string fileName)
    {
        var path = Path.Combine(AttachmentsDir(id), fileName);
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    public IReadOnlyList<AttachmentInfo> ListAttachments(int id)
    {
        var dir = AttachmentsDir(id);
        if (!Directory.Exists(dir))
        {
            return [];
        }

        var result = new List<AttachmentInfo>();
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            var info = new FileInfo(file);
            result.Add(new AttachmentInfo(info.Name, info.Length, info.LastWriteTimeUtc));
        }

        return result.OrderBy(a => a.Name, StringComparer.Ordinal).ToList();
    }

    public byte[]? ReadAttachment(int id, string fileName)
    {
        var path = Path.Combine(AttachmentsDir(id), fileName);
        return File.Exists(path) ? File.ReadAllBytes(path) : null;
    }

    public TodoList? ReadTodo(int id)
    {
        var path = Path.Combine(CardDir(id), "todo.json");
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<TodoList>(File.ReadAllText(path), JsonOptions);
        }
        catch (JsonException)
        {
            // Битый todo.json — не повреждение карточки, просто пустой список.
            return null;
        }
    }

    public void WriteTodo(int id, TodoList todo)
    {
        Directory.CreateDirectory(CardDir(id));
        AtomicFile.WriteAllText(Path.Combine(CardDir(id), "todo.json"),
            JsonSerializer.Serialize(todo, JsonOptions));
    }

    public string GetCardDir(int id) => CardDir(id);

    private sealed class IdCounter
    {
        public int Next { get; set; } = 1;
    }
}
