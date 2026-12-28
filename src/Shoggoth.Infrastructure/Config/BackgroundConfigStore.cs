using Shoggoth.Core.Background;
using Shoggoth.Infrastructure.Storage;

namespace Shoggoth.Infrastructure.Config;

/// <summary>
/// Хранилище настроек фоновых джоб (config/background.json, BACKGROUND_JOBS.md).
/// Битый/отсутствующий файл → дефолты (политика settings/servers/tools: конфиг
/// пользователя не затирается молча, но и старт хоста не роняем).
/// </summary>
public static class BackgroundConfigStore
{
    public static BackgroundJobOptions Load(string path, Action<string>? warning = null) =>
        JsonConfigStore.Load(path, "background.json", () => new BackgroundJobOptions(), warning);

    /// <summary>Сохранить (читаемый вид: отступы — файл правят и люди, и UI).</summary>
    public static void Save(string path, BackgroundJobOptions options) =>
        JsonConfigStore.Save(path, options);
}