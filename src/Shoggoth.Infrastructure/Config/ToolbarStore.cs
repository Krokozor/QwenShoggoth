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
        var config = JsonConfigStore.Load(path, "toolbar.json", () => new ToolbarConfig(), warning);
        // «widgets»: null в ручном JSON — System.Text.Json ставит null
        // поверх дефолта; нормализуем здесь (единственная точка входа),
        // иначе NRE у резолва и конструктора тулбара.
        config.Widgets ??= [];
        return config;
    }

    /// <summary>Сохранить (читаемый вид: отступы — файл правят и люди, и UI).</summary>
    public static void Save(string path, ToolbarConfig config) =>
        JsonConfigStore.Save(path, config);
}