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
        var options = JsonConfigStore.Load(
            path, "tools.json", () => new ToolLimitsOptions(), warning, "дефолтные лимиты");
        options.Sanitize(); // W5-10: отрицательные/нулевые значения → дефолты
        return options;
    }

    /// <summary>Сохранить (читаемый вид: отступы — файл правят и люди, и UI).</summary>
    public static void Save(string path, ToolLimitsOptions options) =>
        JsonConfigStore.Save(path, options);
}