namespace Shoggoth.Core.Roslyn;

/// <summary>
/// Настройки Roslyn-диагностики (config/roslyn.json,
/// docs/internal/plans/ROSLYN.md). Глобальные на всё приложение: мутабельный
/// синглтон, тулзы/цикл читают значения при каждом вызове — правка из UI
/// действует без рестарта (тот же паттерн, что у <c>ToolLimitsOptions</c>).
/// Битый/отсутствующий файл → дефолты этого класса («просрать настройки
/// невозможно», паттерн профилей QP §16.15).
/// </summary>
public sealed class RoslynOptions
{
    /// <summary>
    /// Мастер-тумблер фичи. <c>false</c> → workspace не грузится (и разгружается,
    /// если уже был загружен), тулзы молча пропускают диагностику. Рубильник на
    /// случай «билды выжирают ресурсы на крупном проекте» (решение владельца).
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Жёсткий таймаут одного прогона диагностики (секунды). Урок QP: оценка
    /// MSBuild умеет висеть намертво — по таймауту диагностика пропускается, батч
    /// завершается штатно (паттерн <c>Task.Run</c> + <c>WaitAsync</c>, как
    /// CollectRoslynErrors в RebuildSelfTool).
    /// </summary>
    public int TimeoutSeconds { get; set; } = 60;

    /// <summary>
    /// Выгрузка workspace по простою (минуты). <c>0</c> = не выгружать (дефолт
    /// волны 1: ленивой загрузки при первой .cs-правке + мастер-тумблера достаточно
    /// для ресурсного контроля). Выгрузка — опция «если память начнёт давить».
    /// Реализация — бэклог (решение владельца: «не обязательна для волны 1»,
    /// ROSLYN.md): поле пока ни на что не влияет.
    /// </summary>
    public int IdleUnloadMinutes { get; set; }

    /// <summary>
    /// Pre-check через Roslyn-диагностику перед publish в RebuildService
    /// (DESIGN.md §17.3, ROSLYN.md волна 2): ошибки компиляции домашнего
    /// солюшена отстреливают самосборку до дорогого publish+тест-гейта.
    /// Действует только при <see cref="Enabled"/>. Дефолт <c>false</c>.
    /// </summary>
    public bool PreCheck { get; set; }

    /// <summary>Клампинг мусорных значений из конфига (паттерн BrowserConfig.Sanitize).</summary>
    public void Sanitize()
    {
        TimeoutSeconds = Clamp(TimeoutSeconds, 5, 600);
        IdleUnloadMinutes = Math.Max(0, IdleUnloadMinutes);
    }

    private static int Clamp(int value, int min, int max) =>
        value < min ? min : value > max ? max : value;
}
