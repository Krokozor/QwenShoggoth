using System.Collections.Concurrent;
using System.Text.Json;
using Shoggoth.Core.Browser;
using Shoggoth.Core.IO;
using Shoggoth.Core.Serialization;
using Shoggoth.Infrastructure.Storage;

namespace Shoggoth.Infrastructure.Config;

/// <summary>
/// Хранилище браузерного конфига (config/browser.json, BROWSER.md §4.5).
/// Битый файл → дефолты с предупреждением (та же политика, что у McpConfigStore:
/// конфиг пользователя не затирается молча, но и не роняет хост). Частичные
/// обновления — через <see cref="Update"/>: строгая загрузка + мутация + запись
/// под одним гейтом (аудит #146/#147).
/// </summary>
public static class BrowserConfigStore
{
    /// <summary>
    /// Гейты на файл: сериализуют цикл «чтение → изменение → запись» для одного
    /// пути (аудит #146 — LostUpdate двух параллельных browser_config).
    /// </summary>
    private static readonly ConcurrentDictionary<string, object> Gates = new(StringComparer.Ordinal);

    private static object GateFor(string path) =>
        Gates.GetOrAdd(Path.GetFullPath(path), _ => new object());

    /// <summary>Загрузить конфиг; отсутствующий/битый файл → дефолты BrowserConfig.</summary>
    public static BrowserConfig Load(string path, Action<string>? warning = null)
    {
        if (TryLoad(path, out var config, out var error))
        {
            return config;
        }

        warning?.Invoke($"{error} — дефолтный браузерный конфиг");
        return new BrowserConfig();
    }

    /// <summary>
    /// Строгая загрузка (аудит #147): отсутствующий файл → дефолты (успех,
    /// вызывающий вправе создать новый конфиг); существующий, но битый или
    /// нечитаемый → false + текст ошибки. Отличает «файла нет» от «файл есть,
    /// но испорчен» — мягкий <see cref="Load"/> прятал оба случая в дефолты.
    /// </summary>
    public static bool TryLoad(string path, out BrowserConfig config, out string? error)
    {
        if (!File.Exists(path))
        {
            config = new BrowserConfig();
            error = null;
            return true;
        }

        try
        {
            config = JsonSerializer.Deserialize<BrowserConfig>(
                File.ReadAllText(path), DomainJson.Options) ?? new BrowserConfig();
            config.Sanitize();
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            var reason = ex is JsonException
                ? "битый JSON"
                : $"сбой чтения ({ex.GetType().Name})";
            config = new BrowserConfig();
            error = $"browser.json: {reason} ({ex.Message})";
            return false;
        }
    }

    /// <summary>
    /// Атомарно: строгая загрузка → мутация → Sanitize → сохранение, под одним
    /// гейтом (аудит #146 — параллельные частичные патчи не теряют правки;
    /// аудит #147 — битый существующий файл → <see cref="BrowserConfigReadException"/>,
    /// содержимое сохранено байт-в-байт для ручного исправления).
    /// </summary>
    public static void Update(string path, Action<BrowserConfig> mutate)
    {
        lock (GateFor(path))
        {
            if (!TryLoad(path, out var config, out var error))
            {
                throw new BrowserConfigReadException(
                    $"{error} — частичное обновление отменено, файл не изменён. " +
                    "Исправьте файл и повторите.");
            }

            mutate(config);
            config.Sanitize();
            Save(path, config);
        }
    }

    /// <summary>Сохранить (читаемый вид: отступы — файл правят и люди, и UI).</summary>
    public static void Save(string path, BrowserConfig config)
    {
        lock (GateFor(path))
        {
            AtomicFile.WriteAllText(path, JsonSerializer.Serialize(config, JsonFileStore.Options));
        }
    }
}