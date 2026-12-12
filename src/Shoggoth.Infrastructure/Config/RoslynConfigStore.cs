using System.Text.Json;
using Shoggoth.Core.IO;
using Shoggoth.Core.Roslyn;
using Shoggoth.Core.Serialization;
using Shoggoth.Infrastructure.Storage;

namespace Shoggoth.Infrastructure.Config;

/// <summary>
/// Хранилище настроек Roslyn-диагностики (config/roslyn.json, ROSLYN.md).
/// Битый файл → дефолты с предупреждением (та же политика, что у BrowserConfigStore:
/// конфиг пользователя не затирается молча, но и не роняет хост).
/// </summary>
public static class RoslynConfigStore
{
    /// <summary>Загрузить настройки; отсутствующий/битый файл → дефолты RoslynOptions.</summary>
    public static RoslynOptions Load(string path, Action<string>? warning = null)
    {
        if (!File.Exists(path))
        {
            return new RoslynOptions();
        }

        try
        {
            var options = JsonSerializer.Deserialize<RoslynOptions>(
                File.ReadAllText(path), DomainJson.Options) ?? new RoslynOptions();
            options.Sanitize();
            return options;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            var reason = ex is JsonException
                ? "битый JSON"
                : $"сбой чтения ({ex.GetType().Name})";
            warning?.Invoke($"roslyn.json: {reason} — дефолтные настройки Roslyn ({ex.Message})");
            return new RoslynOptions();
        }
    }

    /// <summary>Сохранить (читаемый вид: отступы — файл правят и люди, и UI).</summary>
    public static void Save(string path, RoslynOptions options) =>
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(options, JsonFileStore.Options));
}
