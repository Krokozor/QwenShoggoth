using Shoggoth.Core.Chat;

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
    /// Глобальный потолок tool-вызовов за ход агента (AgentLoop.MaxToolCalls) —
    /// единственный источник потолка (пер-профильных капов нет, решение
    /// владельца 2026-12-14). -1 = лимит отключён полностью.
    /// </summary>
    public int MaxToolCallsPerTurn { get; set; } = 50;

    public ReadFileLimits ReadFile { get; set; } = new();

    public GrepLimits Grep { get; set; } = new();

    public ShellLimits Shell { get; set; } = new();

    /// <summary>webfetch (TOOL_EXPANSION волна W): бюджет ответа, таймаут, редиректы.</summary>
    public WebFetchLimits WebFetch { get; set; } = new();

    /// <summary>Автокаппинг вывода тулз в AgentLoop (&gt;порога → attachment + превью).</summary>
    public AutoCapLimits AutoCap { get; set; } = new();

    /// <summary>load_image: картинок за вызов (кап контекста).</summary>
    public LoadImageLimits LoadImage { get; set; } = new();

    /// <summary>pty_read: дефолт max_bytes, когда модель его не передала.</summary>
    public PtyLimits Pty { get; set; } = new();

    /// <summary>browser_extract (пагинация строк) и browser_wait (таймауты ожидания).</summary>
    public BrowserLimits Browser { get; set; } = new();

    /// <summary>
    /// Лимиты мультимодальности (вложения 📎, load_image, оценка компакции).
    /// Тот же файл и тот же UI («Настройки → Инструменты»): хост берёт мутабельный
    /// синглтон MultimodalOptions отсюда — правка действует немедленно.
    /// </summary>
    public MultimodalOptions Multimodal { get; set; } = new();

    /// <summary>
    /// W5-10 (волна 5): значения из config/tools.json могли быть правки руками
    /// (отрицательные/нулевые) — UI их не пропускает, файл — да. Нелегитимные
    /// значения заменяются дефолтами класса, чтобы тулзы не падали на
    /// line[..-5] и пустых превью.
    /// -1 = «без лимита» легален для капов контекста (read_file, grep, бюджет
    /// и таймаут webfetch) — тулзы не режут вывод, ответственность на юзере.
    /// Не легален для memory-страховок (MaxFileBytes: ReadAllLines держит файл
    /// в памяти), ReDoS-таймаута grep (хэнг не отменяется токеном), потолка
    /// редиректов и длины URL, потолка записей detach — там 0 и значения &lt; -1
    /// тоже в дефолты.
    /// Таймауты shell и idle-таймаут LLM-стрима: -1 легален («без таймаута»).
    /// Лимиты load_image/pty_read/browser_extract/browser_wait следуют той же
    /// развилке: капы контекста допускают -1, страховки — только положительные.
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

        // load_image: кап контекста — -1 (без лимита) легален.
        if (LoadImage.MaxImagesPerCall is 0 or < -1) { LoadImage.MaxImagesPerCall = defaults.LoadImage.MaxImagesPerCall; }

        // pty_read: дефолт вывода — -1 («без лимита», читать весь новый вывод) легален.
        if (Pty.ReadDefaultMaxBytes is 0 or < -1) { Pty.ReadDefaultMaxBytes = defaults.Pty.ReadDefaultMaxBytes; }

        // browser: extract — капы контекста (-1 = все строки/без потолка легальны);
        // wait — дефолт и нижняя граница только положительные, потолок -1 = без потолка.
        if (Browser.ExtractDefaultLines is 0 or < -1) { Browser.ExtractDefaultLines = defaults.Browser.ExtractDefaultLines; }
        if (Browser.ExtractMaxLines is 0 or < -1) { Browser.ExtractMaxLines = defaults.Browser.ExtractMaxLines; }
        if (Browser.WaitDefaultTimeoutMs <= 0) { Browser.WaitDefaultTimeoutMs = defaults.Browser.WaitDefaultTimeoutMs; }
        if (Browser.WaitMinTimeoutMs <= 0) { Browser.WaitMinTimeoutMs = defaults.Browser.WaitMinTimeoutMs; }
        if (Browser.WaitMaxTimeoutMs is 0 or < -1) { Browser.WaitMaxTimeoutMs = defaults.Browser.WaitMaxTimeoutMs; }
        // min выше max (обе положительные — рассинхрон ручной правки): потолок
        // — страховка, граница подстраивается под него (Math.Clamp в тулзе при
        // min > max кинул бы исключение; UI-валидация SaveToolLimits тоже режет).
        if (Browser.WaitMaxTimeoutMs > 0 && Browser.WaitMinTimeoutMs > Browser.WaitMaxTimeoutMs)
        {
            Browser.WaitMinTimeoutMs = Browser.WaitMaxTimeoutMs;
        }

        // shell: потолок записей detach — гигиеническая страховка (история в
        // памяти и processes.json), -1 не разрешён.
        if (Shell.MaxDetachedRecords <= 0) { Shell.MaxDetachedRecords = defaults.Shell.MaxDetachedRecords; }

        // Мультимодальность: свой Sanitize (MaxUploadBytes/ImageTokenEstimate —
        // только положительные, whitelist не может быть пустым).
        Multimodal.Sanitize();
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
    /// Таймаут для is_build=true, когда модель не передала timeout_seconds.
    /// Сборки и тесты (dotnet build/test) могут идти минутами — 60с дефолта
    /// недостаточно, процесс убивается по таймауту и оставляет testhost-сирот.
    /// </summary>
    public int DefaultBuildTimeoutSeconds { get; set; } = 300;

    /// <summary>
    /// Потолок, который модель может запросить сама. -1 = потолка нет: модель
    /// может запросить любой таймаут, включая -1 (без таймаута).
    /// </summary>
    public int MaxTimeoutSeconds { get; set; } = 600;

    /// <summary>Одна сборка или проверка за раз на весь хост. Обычные команды идут параллельно.</summary>
    public bool SerializeBuilds { get; set; }
    /// <summary>
    /// Потолок записей detach-процессов на агента (история для action=list и
    /// панели «Процессы»): вытесняем старые. Гигиеническая страховка (записи
    /// живут в памяти и processes.json) — только положительное.
    /// </summary>
    public int MaxDetachedRecords { get; set; } = 50;
}

/// <summary>
/// load_image: кап количества картинок за один вызов. Кап контекста:
/// -1 = «без лимита» (ответственность на юзере — один вызов может утонуть
/// в картинках), 0 и значения &lt; -1 — мусор → дефолты.
/// </summary>
public sealed class LoadImageLimits
{
    public int MaxImagesPerCall { get; set; } = 8;
}

/// <summary>
/// pty_read: дефолт max_bytes, когда модель не передала параметр.
/// -1 = «без лимита» (читать весь новый вывод с прошлого чтения); модель
/// всё равно может передать свой max_bytes на вызов.
/// </summary>
public sealed class PtyLimits
{
    public int ReadDefaultMaxBytes { get; set; } = 64 * 1024;
}

/// <summary>
/// browser_extract (пагинация строк) и browser_wait (таймаут ожидания).
/// Капы extract — капы контекста: -1 = «без лимита»/«все строки» легальны.
/// Таймауты wait: дефолт и нижняя граница только положительные; потолок
/// -1 = потолка нет (модель может запросить любой таймаут).
/// </summary>
public sealed class BrowserLimits
{
    /// <summary>Строк browser_extract, когда limit не передан. -1 = все строки до конца страницы.</summary>
    public int ExtractDefaultLines { get; set; } = 100;

    /// <summary>Потолок limit, который модель может запросить сама. -1 = потолка нет.</summary>
    public int ExtractMaxLines { get; set; } = 500;

    /// <summary>Таймаут browser_wait по умолчанию (мс), когда модель не передала timeout_ms.</summary>
    public int WaitDefaultTimeoutMs { get; set; } = 10_000;

    /// <summary>Нижняя граница таймаута, который может запросить модель (мс).</summary>
    public int WaitMinTimeoutMs { get; set; } = 100;

    /// <summary>Потолок таймаута browser_wait (мс). -1 = потолка нет.</summary>
    public int WaitMaxTimeoutMs { get; set; } = 120_000;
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
