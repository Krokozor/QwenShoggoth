using System.Text;
using Shoggoth.Core.Llm;

namespace Shoggoth.Core.Tools;

/// <summary>
/// Внутренняя конвенция описаний настраиваемых тулз (DESIGN.md §22.5):
/// плейсхолдеры вида {{tool_смысл}} в Description/ParametersJsonSchema
/// рендерятся в ТЕКУЩИЕ значения настроек при каждом доступе к
/// <c>ITool.Definition</c>. ToolLimitsOptions — мутабельный синглтон (тулзы
/// держат ссылку и читают при каждом вызове), поэтому рендер ленивый: правка
/// из UI (Настройки → Инструменты) или файла отражается в описаниях
/// немедленно — без кэша, инвалидации и шины событий.
///
/// Правила конвенции:
/// - формат плейсхолдера: {{toolname_смысл}} (например
///   {{browser_extract_pagination}}); каталог — <see cref="Fragments"/>
///   (имя → источник в настройках → делегат-рендер);
/// - значения — смысловые фрагменты: числа и слова; -1 («без лимита»)
///   рендерится фразой («no max», «all lines by default», «none»), а не
///   сырым числом — модель не понимает -1;
/// - значения НЕ должны содержать кавычки, обратные слеши и фигурные скобки:
///   рендер в ParametersJsonSchema обязан оставлять JSON валидным
///   (BuildPayload парсит схему через JsonNode.Parse);
/// - неизвестный плейсхолдер (опечатка) остаётся как есть — видимый сигнал,
///   а не тихий баг; guard-тест ToolDescriptionConventionTests роняет сборку,
///   если имя плейсхолдера отсутствует в каталоге;
/// - рендер одним проходом по тексту (сканер {{...}} → словарь), быстрый
///   путь «нет {{» — без аллокаций;
/// - limits == null (тесты, изолированная сборка) — рендер от дефолтов класса.
/// </summary>
public static class ToolLimitTemplates
{
    /// <summary>
    /// Плейсхолдер из каталога: источник значения в настройках (тулза и поля
    /// ToolLimitsOptions) + делегат, рендерящий смысловой фрагмент.
    /// </summary>
    private sealed record Fragment(string Source, Func<ToolLimitsOptions, string> Render);

    /// <summary>
    /// Каталог конвенции: {{имя}} → (источник, рендер). Новая настраиваемая
    /// тулза = одна строка здесь + плейсхолдер в описании (guard-тест
    /// сверит имена с описанием тулз).
    /// </summary>
    private static readonly Dictionary<string, Fragment> Fragments = new(StringComparer.Ordinal)
    {
        ["browser_extract_pagination"] = new(
            "browser_extract (Browser.ExtractDefaultLines/ExtractMaxLines)",
            o => ExtractPagination(o.Browser)),
        ["browser_wait_timeout"] = new(
            "browser_wait (Browser.WaitDefaultTimeoutMs/WaitMaxTimeoutMs)",
            o => WaitTimeout(o.Browser)),
        ["pty_read_default_bytes"] = new(
            "pty_read (Pty.ReadDefaultMaxBytes)",
            o => PtyDefaultBytes(o.Pty)),
        ["load_image_cap"] = new(
            "load_image (LoadImage.MaxImagesPerCall)",
            o => LoadImageCap(o.LoadImage)),
        ["webfetch_budget"] = new(
            "webfetch (WebFetch.DefaultMaxBytes)",
            o => WebFetchBudget(o.WebFetch)),
        ["shell_timeout_policy"] = new(
            "shell (Shell.DefaultTimeoutSeconds/MaxTimeoutSeconds)",
            o => ShellTimeoutPolicy(o.Shell)),
        ["read_file_whole_policy"] = new(
            "read_file (ReadFile.MaxWholeFileBytes)",
            o => ReadFileWholePolicy(o.ReadFile)),
        ["read_file_line_policy"] = new(
            "read_file (ReadFile.MaxLineChars)",
            o => ReadFileLinePolicy(o.ReadFile)),
        ["grep_preview_policy"] = new(
            "grep (Grep.MaxMatches/MaxOutputChars)",
            o => GrepPreviewPolicy(o.Grep)),
    };

    /// <summary>Имена плейсхолдеров каталога (guard-тесты, документация).</summary>
    public static IReadOnlyCollection<string> KnownPlaceholders => Fragments.Keys;

    /// <summary>
    /// Рендерит Description и ParametersJsonSchema определения
    /// (шаблон → текущие значения настроек). Без плейсхолдеров — тот же
    /// инстанс (быстрый путь, без аллокаций).
    /// </summary>
    public static ToolDefinition Render(ToolDefinition raw, ToolLimitsOptions? limits)
    {
        if (!ContainsPlaceholder(raw.Description)
            && !ContainsPlaceholder(raw.ParametersJsonSchema))
        {
            return raw;
        }

        var options = limits ?? new ToolLimitsOptions(); // дефолты класса
        return raw with
        {
            Description = Resolve(raw.Description, options),
            ParametersJsonSchema = Resolve(raw.ParametersJsonSchema, options),
        };
    }

    private static bool ContainsPlaceholder(string text) =>
        text.Contains("{{", StringComparison.Ordinal);

    /// <summary>
    /// Одиночный проход: каждый {{имя}} ищется в каталоге; найденный —
    /// заменяется фрагментом, неизвестный/незакрытый — остаётся как есть.
    /// </summary>
    private static string Resolve(string text, ToolLimitsOptions options)
    {
        if (!ContainsPlaceholder(text))
        {
            return text;
        }

        var sb = new StringBuilder(text.Length);
        var cursor = 0;
        while (true)
        {
            var open = text.IndexOf("{{", cursor, StringComparison.Ordinal);
            if (open < 0)
            {
                sb.Append(text, cursor, text.Length - cursor);
                break;
            }

            var close = text.IndexOf("}}", open + 2, StringComparison.Ordinal);
            if (close < 0)
            {
                // Незакрытый плейсхолдер — хвост как есть (сигнал битого шаблона).
                sb.Append(text, cursor, text.Length - cursor);
                break;
            }

            sb.Append(text, cursor, open - cursor);
            var name = text[(open + 2)..close];
            if (Fragments.TryGetValue(name, out var fragment))
            {
                sb.Append(fragment.Render(options));
            }
            else
            {
                // Неизвестное имя — оставляем видимую опечатку.
                sb.Append(text, open, close + 2 - open);
            }

            cursor = close + 2;
        }

        return sb.ToString();
    }

    // ── Рендеры фрагментов (значения — числа и слова, без кавычек/скобок) ──

    /// <summary>
    /// read_file: порог «читать целиком» — вся фраза про offset/limit целиком
    /// зависит от настройки, поэтому плейсхолдер покрывает предложение.
    /// </summary>
    private static string ReadFileWholePolicy(ReadFileLimits r) =>
        r.MaxWholeFileBytes < 0
            ? "Without offset/limit files of any size are read whole (no threshold)"
            : $"Without offset/limit only files up to {FormatSize(r.MaxWholeFileBytes)} " +
              "are read whole: a bigger file is not read at all - the reply gives its " +
              "size and line count and asks for a range";

    /// <summary>read_file: кап длинных строк («Long lines are capped at 400 characters» / «not capped»).</summary>
    private static string ReadFileLinePolicy(ReadFileLimits r) =>
        r.MaxLineChars < 0
            ? "Long lines are not capped"
            : $"Long lines are capped at {r.MaxLineChars} characters";

    /// <summary>
    /// grep: политика превью вся фраза целиком (кап или «not capped» + судьба
    /// полного списка совпадений).
    /// </summary>
    private static string GrepPreviewPolicy(GrepLimits g)
    {
        if (g.MaxMatches < 0 && g.MaxOutputChars < 0)
        {
            return "The preview is not capped - the full match list is returned inline";
        }

        var parts = new List<string>(2);
        if (g.MaxMatches >= 0)
        {
            parts.Add($"up to {g.MaxMatches} matches");
        }
        if (g.MaxOutputChars >= 0)
        {
            parts.Add($"{g.MaxOutputChars} characters");
        }
        return $"The preview is capped: {string.Join(", ", parts)}; when capped, the " +
               "full match list is saved to a file (its path is in the reply)";
    }

    /// <summary>«100 lines by default, max 500» / «all lines by default, no max».</summary>
    private static string ExtractPagination(BrowserLimits b)
    {
        var def = b.ExtractDefaultLines < 0
            ? "all lines by default"
            : $"{b.ExtractDefaultLines} lines by default";
        var max = b.ExtractMaxLines < 0 ? "no max" : $"max {b.ExtractMaxLines}";
        return $"{def}, {max}";
    }

    /// <summary>«Default 10000 ms, max 120000 ms.» / «Default 10000 ms, no max.»</summary>
    private static string WaitTimeout(BrowserLimits b)
    {
        var max = b.WaitMaxTimeoutMs < 0 ? "no max" : $"max {b.WaitMaxTimeoutMs} ms";
        return $"Default {b.WaitDefaultTimeoutMs} ms, {max}.";
    }

    /// <summary>«65536 bytes» / «no limit (all new output)».</summary>
    private static string PtyDefaultBytes(PtyLimits p) =>
        p.ReadDefaultMaxBytes < 0
            ? "no limit (all new output)"
            : $"{p.ReadDefaultMaxBytes} bytes";

    /// <summary>«Up to 8 images per call.» / «No per-call image limit.»</summary>
    private static string LoadImageCap(LoadImageLimits l) =>
        l.MaxImagesPerCall < 0
            ? "No per-call image limit."
            : $"Up to {l.MaxImagesPerCall} images per call.";

    /// <summary>«5 MiB» / «none» (-1 = бюджета нет по умолчанию).</summary>
    private static string WebFetchBudget(WebFetchLimits w) =>
        w.DefaultMaxBytes < 0
            ? "none"
            : w.DefaultMaxBytes % (1024 * 1024) == 0
                ? $"{w.DefaultMaxBytes / (1024 * 1024)} MiB"
                : $"{w.DefaultMaxBytes} bytes";

    /// <summary>«default 60 s; timeout_seconds is clamped to 600 s.» (-1-варианты).</summary>
    private static string ShellTimeoutPolicy(ShellLimits s)
    {
        var def = s.DefaultTimeoutSeconds < 0
            ? "no timeout by default"
            : $"default {s.DefaultTimeoutSeconds} s";
        var max = s.MaxTimeoutSeconds < 0
            ? "no ceiling on timeout_seconds"
            : $"timeout_seconds is clamped to {s.MaxTimeoutSeconds} s";
        return $"{def}; {max}.";
    }

    /// <summary>Размер с единицей: 8192 → «8 KB», 1500 → «1500 bytes» (как WebFetchBudget, но KiB).</summary>
    private static string FormatSize(long bytes) =>
        bytes % 1024 == 0 ? $"{bytes / 1024} KB" : $"{bytes} bytes";
}
