using System.Text.Json;
using System.Text.Json.Serialization;
using Shoggoth.Core.IO;

namespace Shoggoth.Infrastructure.Storage;

/// <summary>
/// Хранилище JSON-документов на диске (один файл на сущность, DESIGN.md §8).
/// Чтение: битый файл → default (не роняем рантайм, §16.16); запись — атомарно
/// через AtomicFile. Единственный писатель — рантайм-процесс (§8.1).
/// </summary>
public sealed class JsonFileStore
{
    /// <summary>Опции для одиночных документов (отступы — читаемость человеком).</summary>
    public static readonly JsonSerializerOptions Options = Create(writeIndented: true);

    /// <summary>Опции для JSONL (компактно — одна запись на строку).</summary>
    public static readonly JsonSerializerOptions CompactOptions = Create(writeIndented: false);

    private static JsonSerializerOptions Create(bool writeIndented) => new()
    {
        WriteIndented = writeIndented,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    private readonly string _root;

    public JsonFileStore(string root)
    {
        _root = Path.GetFullPath(root);
    }

    public string Root => _root;

    public string Resolve(string relativePath) => Path.GetFullPath(Path.Combine(_root, relativePath));

    public T? Read<T>(string relativePath) where T : class
    {
        var path = Resolve(relativePath);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options);
        }
        catch (JsonException)
        {
            // Битый файл — ведём себя как «файла нет»; следующая запись исправит (§16.16).
            return null;
        }
    }

    public void Write<T>(string relativePath, T value) where T : class
        => AtomicFile.WriteAllText(Resolve(relativePath), JsonSerializer.Serialize(value, Options));

    public string? ReadText(string relativePath)
    {
        var path = Resolve(relativePath);
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    public void WriteText(string relativePath, string contents)
        => AtomicFile.WriteAllText(Resolve(relativePath), contents);
}