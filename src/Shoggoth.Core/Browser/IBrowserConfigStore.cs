namespace Shoggoth.Core.Browser;

/// <summary>
/// Хранилище браузерного конфига (абстракция над BrowserConfigStore).
/// Нужна для тулзы browser_config: агент читает/меняет настройки браузера.
/// </summary>
public interface IBrowserConfigStore
{
    /// <summary>Загрузить текущий конфиг.</summary>
    BrowserConfig Load();

    /// <summary>Сохранить конфиг (атомарная запись).</summary>
    void Save(BrowserConfig config);
}