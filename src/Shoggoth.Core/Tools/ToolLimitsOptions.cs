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
    /// Исключение: таймауты shell — там -1 легитимен («без таймаута»).
    /// </summary>
    public void Sanitize()
    {
        var defaults = new ToolLimitsOptions();

        if (ReadFile.MaxLineChars <= 0) { ReadFile.MaxLineChars = defaults.ReadFile.MaxLineChars; }
        if (ReadFile.MaxOutputChars <= 0) { ReadFile.MaxOutputChars = defaults.ReadFile.MaxOutputChars; }
        if (ReadFile.DefaultLimit <= 0) { ReadFile.DefaultLimit = defaults.ReadFile.DefaultLimit; }
        if (ReadFile.MaxWholeFileBytes <= 0) { ReadFile.MaxWholeFileBytes = defaults.ReadFile.MaxWholeFileBytes; }
        if (ReadFile.MaxFileBytes <= 0) { ReadFile.MaxFileBytes = defaults.ReadFile.MaxFileBytes; }

        if (Grep.MaxMatches <= 0) { Grep.MaxMatches = defaults.Grep.MaxMatches; }
        if (Grep.MaxOutputChars <= 0) { Grep.MaxOutputChars = defaults.Grep.MaxOutputChars; }
        if (Grep.MaxLineChars <= 0) { Grep.MaxLineChars = defaults.Grep.MaxLineChars; }
        if (Grep.MaxFileBytes <= 0) { Grep.MaxFileBytes = defaults.Grep.MaxFileBytes; }
        if (Grep.MatchTimeoutSeconds <= 0) { Grep.MatchTimeoutSeconds = defaults.Grep.MatchTimeoutSeconds; }

        // shell: -1 = «без таймаута» (легитимное значение); 0 бессмыслен,
        // значения < -1 — мусорная правка руками → дефолты.
        if (Shell.DefaultTimeoutSeconds is 0 or < -1) { Shell.DefaultTimeoutSeconds = defaults.Shell.DefaultTimeoutSeconds; }
        if (Shell.MaxTimeoutSeconds is 0 or < -1) { Shell.MaxTimeoutSeconds = defaults.Shell.MaxTimeoutSeconds; }

        if (AutoCap.ThresholdChars <= 0) { AutoCap.ThresholdChars = defaults.AutoCap.ThresholdChars; }
        if (AutoCap.PreviewChars <= 0) { AutoCap.PreviewChars = defaults.AutoCap.PreviewChars; }

        if (WebFetch.DefaultMaxBytes <= 0) { WebFetch.DefaultMaxBytes = defaults.WebFetch.DefaultMaxBytes; }
        if (WebFetch.TimeoutSeconds <= 0) { WebFetch.TimeoutSeconds = defaults.WebFetch.TimeoutSeconds; }
        if (WebFetch.MaxRedirects <= 0) { WebFetch.MaxRedirects = defaults.WebFetch.MaxRedirects; }
        if (WebFetch.MaxUrlLength <= 0) { WebFetch.MaxUrlLength = defaults.WebFetch.MaxUrlLength; }
    }
}

/// <summary>read_file: капы строк/вывода и порог «читать целиком».</summary>
public sealed class ReadFileLimits
{
    /// <summary>Максимум символов одной строки в выводе (минифицированные/сгенерированные файлы).</summary>
    public int MaxLineChars { get; set; } = 400;

    /// <summary>Максимум символов всего ответа.</summary>
    public int MaxOutputChars { get; set; } = 32_000;

    /// <summary>Строк по умолчанию при явном offset без limit.</summary>
    public int DefaultLimit { get; set; } = 400;

    /// <summary>
    /// Файл крупнее — НЕ читается целиком без явного offset/limit: ответ даёт
    /// размер, число строк и просьбу указать диапазон (копия giant-файла в
    /// контексте бессмысленна, а обрывок провоцирует угадывание).
    /// </summary>
    public long MaxWholeFileBytes { get; set; } = 8 * 1024;

    /// <summary>Жёсткий потолок: крупнее — «срежь через shell» (ReadAllLines держит файл в памяти).</summary>
    public long MaxFileBytes { get; set; } = 16 * 1024 * 1024;
}

/// <summary>grep: капы превью и защита от ReDoS.</summary>
public sealed class GrepLimits
{
    public int MaxMatches { get; set; } = 100;

    public int MaxOutputChars { get; set; } = 8_000;

    public int MaxLineChars { get; set; } = 240;

    /// <summary>Файлы крупнее — пропускаются (бинарные дампы, сгенерированный мусор).</summary>
    public long MaxFileBytes { get; set; } = 2 * 1024 * 1024;

    /// <summary>Таймаут совпадения на строку: паттерн от модели может быть патологическим (ReDoS).</summary>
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
}

/// <summary>
/// webfetch (TOOL_EXPANSION волна W, порт QP WebFetchTool): бюджет ответа —
/// agent-controlled download limit (каппинг вывода в AgentLoop — отдельный слой);
/// таймаут запроса; редиректы — только same-origin, потолок 5.
/// </summary>
public sealed class WebFetchLimits
{
    /// <summary>Бюджет ответа по умолчанию (байты). Модель может запросить больше
    /// параметром max_bytes (0 = без лимита) — осознанный download budget.</summary>
    public long DefaultMaxBytes { get; set; } = 5 * 1024 * 1024;

    /// <summary>Таймаут запроса (секунды).</summary>
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>Потолок same-origin редиректов.</summary>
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