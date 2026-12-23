namespace Shoggoth.Core.Browser;

/// <summary>
/// Хранилище браузерного конфига (абстракция над BrowserConfigStore).
/// Нужна для тулзы browser_config: агент читает/меняет настройки браузера.
/// </summary>
public interface IBrowserConfigStore
{
    /// <summary>Загрузить текущий конфиг (битый файл → дефолты).</summary>
    BrowserConfig Load();

    /// <summary>Сохранить конфиг (атомарная запись).</summary>
    void Save(BrowserConfig config);

    /// <summary>
    /// Атомарная операция «строгая загрузка → мутация → сохранение» (аудит
    /// #146: два параллельных частичных патча не должны терять правки друг
    /// друга). Существующий битый/нечитаемый файл →
    /// <see cref="BrowserConfigReadException"/>, файл не тронут (аудит #147:
    /// частичный патч не затирает битый конфиг дефолтами). Отсутствующий файл
    /// → старт с дефолтной конфигурации.
    /// </summary>
    void Update(Action<BrowserConfig> mutate);
}

/// <summary>
/// Существующий browser.json повреждён или не читается: вызывающий не имеет
/// права его перезаписать — частичное обновление отменяется (аудит #147).
/// </summary>
public sealed class BrowserConfigReadException(string message) : Exception(message);