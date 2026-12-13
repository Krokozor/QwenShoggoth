using System.Globalization;
using System.Text.RegularExpressions;

namespace Shoggoth.Core.SelfBuild;

/// <summary>
/// Разбор вывода <c>dotnet test</c> в счётчики прогресса тест-гейта.
///
/// Нужен, потому что гейт гоняет весь solution (<c>dotnet test Shoggoth.slnx</c>)
/// и молчит несколько минут: без счётчиков человек не отличает «тесты идут» от
/// «тесты висят». Сводка печатается по одной строке на сборку тест-проекта:
/// <c>Passed! - Failed: 0, Passed: 42, Skipped: 0, Total: 42, Duration: 1.2 s</c>
/// (при провале — <c>Failed! - …</c>); в русской локали те же ключи, но счётчики
/// через пробел, без двоеточий: <c>Пройдено! : не пройдено 0, пройдено 42, …</c>.
///
/// Локаль-зависимость учтена: помимо английского разбираем русскую сводку
/// («Провалено/Пройдено/Пропущено/Всего») — SDK переводит вывод по культуре
/// процесса. Нераспознанные строки молча игнорируются: прогресс деградирует до
/// «идёт прогон», но не ломается.
///
/// Не потокобезопасен: один экземпляр на один прогон, кормится из одного
/// колбэка чтения пайпа.
/// </summary>
public sealed class TestGateTracker
{
    /// <summary>
    /// Сводка dotnet test: по одной строке на тест-сборку. Английский формат —
    /// с двоеточиями («Failed: 0, Passed: 42»), русский — без («не пройдено 0,
    /// пройдено 42»; фактический вывод ru-локали), поэтому разделатель
    /// «двоеточие или пробелы». Порядок ключей у обеих локалей одинаковый.
    /// </summary>
    private static readonly Regex Summary = new(
        @"(Failed|Провалено|Не\s*пройдено)(?:\s*:\s*|\s+)(?<failed>\d+).*?" +
        @"(Passed|Пройдено|Успешно)(?:\s*:\s*|\s+)(?<passed>\d+).*?" +
        @"(Skipped|Пропущено)(?:\s*:\s*|\s+)(?<skipped>\d+).*?" +
        @"(Total|Всего)(?:\s*:\s*|\s+)(?<total>\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Сколько сборок тест-гейта отчитались сводкой.</summary>
    public int AssembliesDone { get; private set; }

    public int Passed { get; private set; }

    public int Failed { get; private set; }

    public int Skipped { get; private set; }

    public int Total { get; private set; }

    /// <summary>
    /// Скормить строку вывода. Возвращает true, если строка оказалась сводкой
    /// сборки (счётчики приросли) — по этому флагу наблюдатель решает,
    /// показывать ли обновлённый прогресс.
    /// </summary>
    public bool Feed(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        var match = Summary.Match(line);
        if (!match.Success)
        {
            return false;
        }

        Failed += int.Parse(match.Groups["failed"].Value, CultureInfo.InvariantCulture);
        Passed += int.Parse(match.Groups["passed"].Value, CultureInfo.InvariantCulture);
        Skipped += int.Parse(match.Groups["skipped"].Value, CultureInfo.InvariantCulture);
        Total += int.Parse(match.Groups["total"].Value, CultureInfo.InvariantCulture);
        AssembliesDone++;
        return true;
    }
}
