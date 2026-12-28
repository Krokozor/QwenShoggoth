using System.Text.Json;
using Shoggoth.Core.IO;
using Shoggoth.Core.Serialization;

namespace Shoggoth.Infrastructure.Storage;

/// <summary>
/// Единый каркас Load/Save для конфиг-сторов config/*.json (DRY-аудит
/// 2026-12-26 §2.1): политика «отсутствующий/битый файл → дефолты с
/// предупреждением» (D-15, волна 4) живёт в одном месте; каждый стор —
/// обёртка со своим типом, именем файла и постобработкой (Sanitize/
/// нормализация). Отличается от <see cref="JsonFileStore"/>: тот — хранилище
/// документов проекта (битый файл → карантин), этот — каркас конфигов хоста
/// (битый файл → дефолты: конфиг пользователя не затираем молча, но и старт
/// хоста не роняем).
/// </summary>
public static class JsonConfigStore
{
    /// <summary>
    /// Загрузить конфиг; отсутствующий/битый файл → <paramref name="defaultFactory"/>
    /// с предупреждением.
    /// </summary>
    /// <param name="path">Путь к JSON-файлу.</param>
    /// <param name="fileLabel">Имя файла в тексте предупреждения (например "mcp.json").</param>
    /// <param name="defaultFactory">Создать дефолт (свежий экземпляр — конфиги мутантны потребителями).</param>
    /// <param name="warning">Хук предупреждений (хост подключает к логам).</param>
    /// <param name="fallback">Хвост текста предупреждения: «дефолтные настройки», «пустой порядок», ...</param>
    public static T Load<T>(
        string path,
        string fileLabel,
        Func<T> defaultFactory,
        Action<string>? warning = null,
        string fallback = "дефолтные настройки")
    {
        if (!File.Exists(path))
        {
            return defaultFactory();
        }

        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), DomainJson.Options)
                   ?? defaultFactory();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // D-15 (волна 4): битый файл ИЛИ сбой IO — дефолты, старт хоста не роняем.
            warning?.Invoke($"{fileLabel}: {Describe(ex)} — {fallback} ({ex.Message})");
            return defaultFactory();
        }
    }

    /// <summary>
    /// Строгая загрузка (аудит #147): отсутствующий файл → дефолты (успех —
    /// вызывающий вправе создать новый конфиг); существующий, но битый или
    /// нечитаемый → false + текст ошибки. Отличает «файла нет» от «файл есть,
    /// но испорчен» — мягкий <see cref="Load"/> прятал оба случая в дефолты.
    /// </summary>
    public static bool TryLoad<T>(
        string path,
        string fileLabel,
        Func<T> defaultFactory,
        out T value,
        out string? error)
    {
        if (!File.Exists(path))
        {
            value = defaultFactory();
            error = null;
            return true;
        }

        try
        {
            value = JsonSerializer.Deserialize<T>(File.ReadAllText(path), DomainJson.Options)
                    ?? defaultFactory();
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            value = defaultFactory();
            error = $"{fileLabel}: {Describe(ex)} ({ex.Message})";
            return false;
        }
    }

    /// <summary>Сохранить (читаемый вид: отступы — файл правят и люди, и UI).</summary>
    public static void Save<T>(string path, T value) =>
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(value, JsonFileStore.Options));

    private static string Describe(Exception ex) =>
        ex is JsonException ? "битый JSON" : $"сбой чтения ({ex.GetType().Name})";
}