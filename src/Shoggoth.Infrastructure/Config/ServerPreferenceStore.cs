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
        var options = JsonConfigStore.Load(
            path, "server-preference.json", () => new ServerPreferenceOptions(), warning);
        // «allowedEndpoints»: null в ручном JSON — System.Text.Json ставит
        // null поверх дефолта; нормализуем здесь (единственная точка входа),
        // иначе NRE у потребителей (ServerReferenceService, Settings, бейджи).
        options.AllowedEndpoints ??= [];
        return options;
    }

    /// <summary>Сохранить (читаемый вид: отступы — файл правят и люди, и UI).</summary>
    public static void Save(string path, ServerPreferenceOptions options) =>
        JsonConfigStore.Save(path, options);
}