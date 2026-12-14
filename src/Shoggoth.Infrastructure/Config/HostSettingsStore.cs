using System.Text.Json;
using Shoggoth.Core.IO;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Serialization;
using Shoggoth.Infrastructure.Storage;

namespace Shoggoth.Infrastructure.Config;

/// <summary>
/// Хранилище настроек рантайма хоста (config/settings.json). Битый файл →
/// дефолты с предупреждением (та же политика, что у servers/repos/profiles/
/// tools: конфиг пользователя не затирается молча, но и не роняет хост).
/// </summary>
public static class HostSettingsStore
{
    /// <summary>Загрузить настройки; отсутствующий/битый файл → дефолты HostRuntimeOptions.</summary>
    public static HostRuntimeOptions Load(string path, Action<string>? warning = null)
    {
        if (!File.Exists(path))
        {
            return new HostRuntimeOptions();
        }

        try
        {
            var options = JsonSerializer.Deserialize<HostRuntimeOptions>(
                              File.ReadAllText(path), DomainJson.Options)
                          ?? new HostRuntimeOptions();
            options.Sanitize(); // W5-10-паттерн: мусор из ручной правки → дефолты
            return options;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // D-15 (волна 4): битый файл ИЛИ сбой IO — дефолты, старт хоста не роняем.
            var reason = ex is JsonException
                ? "битый JSON"
                : $"сбой чтения ({ex.GetType().Name})";
            warning?.Invoke($"settings.json: {reason} — дефолтные настройки ({ex.Message})");
            return new HostRuntimeOptions();
        }
    }

    /// <summary>Сохранить (читаемый вид: отступы — файл правят и люди, и UI).</summary>
    public static void Save(string path, HostRuntimeOptions options) =>
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(options, JsonFileStore.Options));
}
