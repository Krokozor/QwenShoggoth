namespace Shoggoth.Core.Tools;

/// <summary>
/// Лимиты вывода тулз (config/tools.json, DESIGN.md §18). Мутабельный синглтон:
/// тулзы держат ссылку и читают значения при каждом вызове — правка из UI
/// (Настройки → Инструменты) действует немедленно, без рестарта.
///
/// Философия капов (урок QP): ценность тулзы не в операции (её повторит shell),
/// а в защите контекста — капы, артефакты, подсказки продолжения. Без капов
/// один «безобидный» cat гигантского файла взрывает окно модели.
///
/// Битый/отсутствующий tools.json → дефолты этого класса («просрать лимиты
/// невозможно», паттерн профилей QP §16.15).
/// </summary>
public sealed class ToolLimitsOptions
{
    /// <summary>
    /// Глобальный потолок tool-вызовов за ход агента (AgentLoop.MaxToolCalls).
    /// -1 = лимит отключён полностью (перекрывает профиль агента); иначе —
    /// потолок: значение профиля не может быть выше (профиль -1 → это значение).
    /// Пер-профильный кап — AgentLimits.MaxToolCallsPerTurn («Профили агентов»).
    /// </summary>
    public int MaxToolCallsPerTurn { get; set; } = 50;

    public ReadFileLimits ReadFile { get; set; } = new();

    public GrepLimits Grep { get; set; } = new();

    public ShellLimits Shell { get; set; } = new();

    /// <summary>webfetch (TOOL_EXPANSION волна W): бюджет ответа, таймаут, редиректы.</summary>
    public WebFetchLimits WebFetch { get; set; } = new();

    /// <summary>Автокаппинг вывода тулз в AgentLoop (&gt;порога → attachment + превью).</summary>
    public AutoCapLimits AutoCap { get; set; } = new();

    /// <summary>
    /// W5-10 (волна 5): значения из config/tools.json могли быть правки руками
    /// (отрицательные/нулевые) — UI их не пропускает, файл — да. Нелегитимные
    /// значения заменяются дефолтами класса, чтобы тулзы не падали на
    /// line[..-5] и пустых превью.
    /// -1 = «без лимита» легален для капов контекста (read_file, grep, бюджет
    /// и таймаут webfetch) — тулзы не режут вывод, ответственность на юзере.
    /// Не легален для memory-страховок (MaxFileBytes: ReadAllLines держит файл
    /// в памяти), ReDoS-таймаута grep (хэнг не отменяется токеном), потолка
    /// редиректов и длины URL — там 0 и значения &lt; -1 тоже в дефолты.
    /// Таймауты shell: -1 легален («без таймаута»).
    /// </summary>
    public void Sanitize()
    {
        var defaults = new ToolLimitsOptions();

        // Потолок tool-вызовов за ход: -1 = выключен полностью; 0 и < -1 —
        // мусор (ручная правка файла) → дефолт.
        if (MaxToolCallsPerTurn is 0 or < -1) { MaxToolCallsPerTurn = defaults.MaxToolCallsPerTurn; }

        // Капы контекста: -1 = без лимита; 0 и < -1 — мусор → дефолты.
        if (ReadFile.MaxLineChars is 0 or < -1) { ReadFile.MaxLineChars = defaults.ReadFile.MaxLineChars; }
        if (ReadFile.MaxOutputChars is 0 or < -1) { ReadFile.MaxOutputChars = defaults.ReadFile.MaxOutputChars; }
        if (ReadFile.DefaultLimit is 0 or < -1) { ReadFile.DefaultLimit = defaults.ReadFile.DefaultLimit; }
        if (ReadFile.MaxWholeFileBytes is 0 or < -1) { ReadFile.MaxWholeFileBytes = defaults.ReadFile.MaxWholeFileBytes; }
        // Memory-страховка (ReadAllLines держит файл в памяти): -1 не разрешён.
        if (ReadFile.MaxFileBytes <= 0) { ReadFile.MaxFileBytes = defaults.ReadFile.MaxFileBytes; }

        if (Grep.MaxMatches is 0 or < -1) { Grep.MaxMatches = defaults.Grep.MaxMatches; }
        if (Grep.MaxOutputChars is 0 or < -1) { Grep.MaxOutputChars = defaults.Grep.MaxOutputChars; }
        if (Grep.MaxLineChars is 0 or < -1) { Grep.MaxLineChars = defaults.Grep.MaxLineChars; }
        // Memory-страховка: -1 не разрешён.
        if (Grep.MaxFileBytes <= 0) { Grep.MaxFileBytes = defaults.Grep.MaxFileBytes; }
        // ReDoS-страховка: патологический regex без таймаута вешает поток
        // насовсем (Regex не прерывается токеном отмены): -1 не разрешён.
        if (Grep.MatchTimeoutSeconds <= 0) { Grep.MatchTimeoutSeconds = defaults.Grep.MatchTimeoutSeconds; }

        // shell: -1 = «без таймаута» (легитимное значение); 0 бессмыслен,
        // значения < -1 — мусорная правка руками → дефолты.
        if (Shell.DefaultTimeoutSeconds is 0 or < -1) { Shell.DefaultTimeoutSeconds = defaults.Shell.DefaultTimeoutSeconds; }
        if (Shell.MaxTimeoutSeconds is 0 or < -1) { Shell.MaxTimeoutSeconds = defaults.Shell.MaxTimeoutSeconds; }

        if (AutoCap.ThresholdChars <= 0) { AutoCap.ThresholdChars = defaults.AutoCap.ThresholdChars; }
        if (AutoCap.PreviewChars <= 0) { AutoCap.PreviewChars = defaults.AutoCap.PreviewChars; }

        if (WebFetch.DefaultMaxBytes is 0 or < -1) { WebFetch.DefaultMaxBytes = defaults.WebFetch.DefaultMaxBytes; }
        if (WebFetch.TimeoutSeconds is 0 or < -1) { WebFetch.TimeoutSeconds = defaults.WebFetch.TimeoutSeconds; }
        // Потолок редиректов — страховка от циклов: -1 не разрешён.
        if (WebFetch.MaxRedirects <= 0) { WebFetch.MaxRedirects = defaults.WebFetch.MaxRedirects; }
        if (WebFetch.MaxUrlLength <= 0) { WebFetch.MaxUrlLength = defaults.WebFetch.MaxUrlLength; }
    }
}

/// <summary>read_file: капы строк/вывода и порог «читать целиком».
/// -1 = «без лимита» для капов контекста; MaxFileBytes — только положительный
/// (memory-страховка: ReadAllLines держит весь файл в памяти хоста).</summary>
public sealed class ReadFileLimits
{
    /// <summary>Максимум символов одной строки в выводе (минифицированные/сгенерированные файлы). -1 = строки не резать.</summary>
    public int MaxLineChars { get; set; } = 400;

    /// <summary>Максимум символов всего ответа. -1 = вывод не ограничивать.</summary>
    public int MaxOutputChars { get; set; } = 32_000;

    /// <summary>Строк по умолчанию при явном offset без limit. -1 = читать все строки до конца файла.</summary>
    public int DefaultLimit { get; set; } = 400;

    /// <summary>
    /// Файл крупнее — НЕ читается целиком без явного offset/limit: ответ даёт
    /// размер, число строк и просьбу указать диапазон (копия giant-файла в
    /// контексте бессмысленна, а обрывок провоцирует угадывание).
    /// -1 = всегда читать файл целиком.
    /// </summary>
    public long MaxWholeFileBytes { get; set; } = 8 * 1024;

    /// <summary>Жёсткий потолок: крупнее — «срежь через shell» (ReadAllLines держит файл в памяти). -1 не разрешён.</summary>
    public long MaxFileBytes { get; set; } = 16 * 1024 * 1024;
}

/// <summary>grep: капы превью и защита от ReDoS. -1 = «без лимита» для
/// капов превью; MaxFileBytes и MatchTimeoutSeconds — только положительные
/// (memory- и ReDoS-страховки).</summary>
public sealed class GrepLimits
{
    /// <summary>Совпадений в превью. -1 = все совпадения.</summary>
    public int MaxMatches { get; set; } = 100;

    /// <summary>Символов всего ответа. -1 = вывод не ограничивать.</summary>
    public int MaxOutputChars { get; set; } = 8_000;

    /// <summary>Символов одной совпавшей строки. -1 = строки не резать.</summary>
    public int MaxLineChars { get; set; } = 240;

    /// <summary>Файлы крупнее — пропускаются (бинарные дампы, сгенерированный мусор). -1 не разрешён (memory-страховка).</summary>
    public long MaxFileBytes { get; set; } = 2 * 1024 * 1024;

    /// <summary>Таймаут совпадения на строку: паттерн от модели может быть патологическим (ReDoS). -1 не разрешён (хэнг не отменяется токеном).</summary>
    public int MatchTimeoutSeconds { get; set; } = 2;
}

/// <summary>
/// shell: таймауты запуска. -1 = «без таймаута» (ждать сколько нужно; внешняя
/// отмена хода всё равно убивает дерево процесса).
/// </summary>
public sealed class ShellLimits
{
    /// <summary>
    /// Таймаут, когда модель не передала timeout_seconds. -1 = без таймаута.
    /// К потолку (MaxTimeoutSeconds) не привязан: потолок — про явные запросы модели.
    /// </summary>
    public int DefaultTimeoutSeconds { get; set; } = 60;

    /// <summary>
    /// Потолок, который модель может запросить сама. -1 = потолка нет: модель
    /// может запросить любой таймаут, включая -1 (без таймаута).
    /// </summary>
    public int MaxTimeoutSeconds { get; set; } = 600;

    /// <summary>Одна сборка или проверка за раз на весь хост. Обычные команды идут параллельно.</summary>
    public bool SerializeBuilds { get; set; }
}

/// <summary>
/// webfetch (TOOL_EXPANSION волна W, порт QP WebFetchTool): бюджет ответа —
/// agent-controlled download limit (каппинг вывода в AgentLoop — отдельный слой);
/// таймаут запроса; редиректы — только same-origin, потолок 5.
/// </summary>
public sealed class WebFetchLimits
{
    /// <summary>Бюджет ответа по умолчанию (байты). Модель может запросить больше
    /// параметром max_bytes (0 = без лимита) — осознанный download budget.
    /// -1 = бюджета нет по умолчанию (то же, что max_bytes=0 у модельного вызова).</summary>
    public long DefaultMaxBytes { get; set; } = 5 * 1024 * 1024;

    /// <summary>Таймаут запроса (секунды). -1 = без таймаута (отмена хода всё равно убивает запрос).</summary>
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>Потолок same-origin редиректов. -1 не разрешён (страховка от циклов).</summary>
    public int MaxRedirects { get; set; } = 5;

    /// <summary>Максимальная длина URL (символы).</summary>
    public int MaxUrlLength { get; set; } = 2048;
}

/// <summary>
/// Автокаппинг tool-вывода в AgentLoop (паттерн QP CapToolOutput): вывод крупнее
/// порога сохраняется в attachment (data/agents/&lt;id&gt;/attachments/), в разговор
/// идёт превью + тег &lt;attachment path&gt;. read_file исключён: его вывод — сам
/// файл проекта, копия в attachment бессмысленна (капы у него свои).
/// </summary>
public sealed class AutoCapLimits
{
    public bool Enabled { get; set; } = true;

    /// <summary>Порог в символах (как в QP: text.Length, не байты).</summary>
    public int ThresholdChars { get; set; } = 8 * 1024;

    /// <summary>Размер превью в символах (режется по границе строк).</summary>
    public int PreviewChars { get; set; } = 2 * 1024;
}