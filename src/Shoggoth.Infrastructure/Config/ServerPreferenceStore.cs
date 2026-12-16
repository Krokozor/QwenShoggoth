using System.Text.Json;
using Shoggoth.Core.IO;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Slots;
using Shoggoth.Infrastructure.Storage;

namespace Shoggoth.Infrastructure.Config;

/// <summary>
/// Хранилище глобальных приоритетов серверов (config/server-preference.json,
/// SERVER_PREFERENCE). Битый/отсутствующий файл → дефолты (политика остальных
/// конфигов: старт хоста не роняем, конфиг пользователя не затираем молча).
/// </summary>
public static class ServerPreferenceStore
{
    public static ServerPreferenceOptions Load(string path, Action<string>? warning = null)
    {
        if (!File.Exists(path))
        {
            return new ServerPreferenceOptions();
        }

        try
        {
            var options = JsonSerializer.Deserialize<ServerPreferenceOptions>(
                              File.ReadAllText(path), DomainJson.Options)
                          ?? new ServerPreferenceOptions();
            // «allowedEndpoints»: null в ручном JSON — System.Text.Json ставит
            // null поверх дефолта; нормализуем здесь (единственная точка входа),
            // иначе NRE у потребителей (ServerReferenceService, Settings, бейджи).
            options.AllowedEndpoints ??= [];
            return options;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            var reason = ex is JsonException
                ? "битый JSON"
                : $"сбой чтения ({ex.GetType().Name})";
            warning?.Invoke($"server-preference.json: {reason} — дефолтные настройки ({ex.Message})");
            return new ServerPreferenceOptions();
        }
    }

    /// <summary>Сохранить (читаемый вид: отступы — файл правят и люди, и UI).</summary>
    public static void Save(string path, ServerPreferenceOptions options) =>
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(options, JsonFileStore.Options));
}