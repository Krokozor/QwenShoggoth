using System.Text.Json;
using Shoggoth.Core.IO;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Toolbar;
using Shoggoth.Infrastructure.Storage;

namespace Shoggoth.Infrastructure.Config;

/// <summary>
/// Хранилище конфигурации тулбаров (config/toolbar.json, TOOLBAR_WIDGETS).
/// Битый/отсутствующий файл → дефолты дескрипторов (политика остальных конфигов:
/// старт хоста не роняем, конфиг пользователя не затираем молча).
/// </summary>
public static class ToolbarStore
{
    public static ToolbarConfig Load(string path, Action<string>? warning = null)
    {
        if (!File.Exists(path))
        {
            return new ToolbarConfig();
        }

        try
        {
            var config = JsonSerializer.Deserialize<ToolbarConfig>(
                             File.ReadAllText(path), DomainJson.Options)
                         ?? new ToolbarConfig();
            // «widgets»: null в ручном JSON — System.Text.Json ставит null
            // поверх дефолта; нормализуем здесь (единственная точка входа),
            // иначе NRE у резолва и конструктора тулбара.
            config.Widgets ??= [];
            return config;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            var reason = ex is JsonException
                ? "битый JSON"
                : $"сбой чтения ({ex.GetType().Name})";
            warning?.Invoke($"toolbar.json: {reason} — дефолтные настройки ({ex.Message})");
            return new ToolbarConfig();
        }
    }

    /// <summary>Сохранить (читаемый вид: отступы — файл правят и люди, и UI).</summary>
    public static void Save(string path, ToolbarConfig config) =>
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(config, JsonFileStore.Options));
}