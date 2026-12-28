using Shoggoth.Core.Runtime;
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
        var options = JsonConfigStore.Load(
            path, "settings.json", () => new HostRuntimeOptions(), warning);
        options.Sanitize(); // W5-10-паттерн: мусор из ручной правки → дефолты
        return options;
    }

    /// <summary>Сохранить (читаемый вид: отступы — файл правят и люди, и UI).</summary>
    public static void Save(string path, HostRuntimeOptions options) =>
        JsonConfigStore.Save(path, options);
}
