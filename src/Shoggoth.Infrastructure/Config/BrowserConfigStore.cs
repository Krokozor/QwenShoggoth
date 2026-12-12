using System.Text.Json;
using Shoggoth.Core.Browser;
using Shoggoth.Core.IO;
using Shoggoth.Core.Serialization;
using Shoggoth.Infrastructure.Storage;

namespace Shoggoth.Infrastructure.Config;

/// <summary>
/// Хранилище браузерного конфига (config/browser.json, BROWSER.md §4.5).
/// Битый файл → дефолты с предупреждением (та же политика, что у McpConfigStore:
/// конфиг пользователя не затирается молча, но и не роняет хост).
/// </summary>
public static class BrowserConfigStore
{
    /// <summary>Загрузить конфиг; отсутствующий/битый файл → дефолты BrowserConfig.</summary>
    public static BrowserConfig Load(string path, Action<string>? warning = null)
    {
        if (!File.Exists(path))
        {
            return new BrowserConfig();
        }

        try
        {
            var config = JsonSerializer.Deserialize<BrowserConfig>(
                File.ReadAllText(path), DomainJson.Options) ?? new BrowserConfig();
            config.Sanitize();
            return config;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            var reason = ex is JsonException
                ? "битый JSON"
                : $"сбой чтения ({ex.GetType().Name})";
            warning?.Invoke($"browser.json: {reason} — дефолтный браузерный конфиг ({ex.Message})");
            return new BrowserConfig();
        }
    }

    /// <summary>Сохранить (читаемый вид: отступы — файл правят и люди, и UI).</summary>
    public static void Save(string path, BrowserConfig config) =>
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(config, JsonFileStore.Options));
}