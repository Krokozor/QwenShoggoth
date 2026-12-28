using Shoggoth.Core.Roslyn;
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
        var options = JsonConfigStore.Load(
            path, "roslyn.json", () => new RoslynOptions(), warning, "дефолтные настройки Roslyn");
        options.Sanitize();
        return options;
    }

    /// <summary>Сохранить (читаемый вид: отступы — файл правят и люди, и UI).</summary>
    public static void Save(string path, RoslynOptions options) =>
        JsonConfigStore.Save(path, options);
}
