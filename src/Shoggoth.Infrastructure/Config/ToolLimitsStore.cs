using System.Text.Json;
using Shoggoth.Core.IO;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;

namespace Shoggoth.Infrastructure.Config;

/// <summary>
/// Хранилище лимитов тулз (config/tools.json). Битый файл → дефолты с
/// предупреждением (та же политика, что у servers/repos/profiles: конфиг
/// пользователя не затирается молча, но и не роняет хост).
/// </summary>
public static class ToolLimitsStore
{
    /// <summary>Загрузить лимиты; отсутствующий/битый файл → дефолты ToolLimitsOptions.</summary>
    public static ToolLimitsOptions Load(string path, Action<string>? warning = null)
    {
        if (!File.Exists(path))
        {
            return new ToolLimitsOptions();
        }

        try
        {
            var options = JsonSerializer.Deserialize<ToolLimitsOptions>(
                              File.ReadAllText(path), DomainJson.Options)
                          ?? new ToolLimitsOptions();
            options.Sanitize(); // W5-10: отрицательные/нулевые значения → дефолты
            return options;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // D-15 (волна 4): битый файл ИЛИ сбой IO — дефолтные лимиты,
            // старт хоста не роняем.
            var reason = ex is JsonException
                ? "битый JSON"
                : $"сбой чтения ({ex.GetType().Name})";
            warning?.Invoke($"tools.json: {reason} — дефолтные лимиты ({ex.Message})");
            return new ToolLimitsOptions();
        }
    }

    /// <summary>Сохранить (читаемый вид: отступы — файл правят и люди, и UI).</summary>
    public static void Save(string path, ToolLimitsOptions options) =>
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(options, JsonFileStore.Options));
}