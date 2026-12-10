using System.Text.Json;
using Shoggoth.Core.Background;
using Shoggoth.Core.IO;
using Shoggoth.Core.Serialization;
using Shoggoth.Infrastructure.Storage;

namespace Shoggoth.Infrastructure.Config;

/// <summary>
/// Хранилище настроек фоновых джоб (config/background.json, BACKGROUND_JOBS.md).
/// Битый/отсутствующий файл → дефолты (политика settings/servers/tools: конфиг
/// пользователя не затирается молча, но и старт хоста не роняем).
/// </summary>
public static class BackgroundConfigStore
{
    public static BackgroundJobOptions Load(string path, Action<string>? warning = null)
    {
        if (!File.Exists(path))
        {
            return new BackgroundJobOptions();
        }

        try
        {
            return JsonSerializer.Deserialize<BackgroundJobOptions>(
                       File.ReadAllText(path), DomainJson.Options)
                   ?? new BackgroundJobOptions();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            var reason = ex is JsonException
                ? "битый JSON"
                : $"сбой чтения ({ex.GetType().Name})";
            warning?.Invoke($"background.json: {reason} — дефолтные настройки ({ex.Message})");
            return new BackgroundJobOptions();
        }
    }

    /// <summary>Сохранить (читаемый вид: отступы — файл правят и люди, и UI).</summary>
    public static void Save(string path, BackgroundJobOptions options) =>
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(options, JsonFileStore.Options));
}