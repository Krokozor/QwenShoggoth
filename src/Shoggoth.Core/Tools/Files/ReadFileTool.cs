using System.Text;
using Shoggoth.Core.Llm;

namespace Shoggoth.Core.Tools.Files;

/// <summary>
/// Чтение файла с защитой контекста (порт QP ReadFileTool, лимиты — ToolLimitsOptions):
/// нумерованные строки, капы строки/вывода, отказ читать большой файл целиком без
/// offset/limit, подсказка продолжения при обрезке. Бинарники отсекаются (NUL в первых
/// 8 КБ) — мусор в контексте дороже отказа.
///
/// Исключение из автокаппинга AgentLoop: вывод тулзы — сам файл проекта, копия в
/// attachment бессмысленна (урок QP: «безопасное чтение» уводило копию в артефакты).
/// </summary>
public sealed class ReadFileTool : ITool
{
    private readonly ToolLimitsOptions _limits;

    public ReadFileTool(ToolLimitsOptions limits) => _limits = limits;

    public ToolDefinition Definition { get; } = new()
    {
        Name = ToolNames.ReadFile,
        Description =
            "Прочитать текстовый файл (относительно рабочей директории агента или абсолютный путь). " +
            "Возвращает нумерованные строки. Файл больше 8 КБ (настраивается) целиком НЕ читается: " +
            "укажи offset/limit. Длинные строки обрезаются; при обрезке ответ подсказывает, " +
            "с какой строки продолжать. Искать файлы по имени/содержимому — grep.",
        ParametersJsonSchema =
            """{"type":"object","properties":{"path":{"type":"string","description":"Путь к файлу"},"offset":{"type":"integer","description":"Первая строка (1-based)"},"limit":{"type":"integer","description":"Максимум строк"}},"required":["path"]}""",
    };

    public async Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        using var document = ToolArguments.Parse(argumentsJson);
        var path = ToolArguments.GetString(document, "path");
        var (fullPath, error) = ToolPaths.Resolve(context, path);
        if (fullPath is null)
        {
            return error!;
        }

        var limits = _limits.ReadFile;
        if (!File.Exists(fullPath))
        {
            return $"Error: файл не найден: {ToolPaths.Display(context, fullPath)}";
        }

        var size = new FileInfo(fullPath).Length;
        if (size > limits.MaxFileBytes)
        {
            return $"Error: файл слишком большой ({size / 1024 / 1024} МБ > лимита " +
                   $"{limits.MaxFileBytes / 1024 / 1024} МБ). Режь через shell " +
                   "(Get-Content -TotalCount / -Tail), целиком не читаем.";
        }

        var offset = ToolArguments.GetInt(document, "offset", 0);
        var limit = ToolArguments.GetInt(document, "limit", 0);
        var hasRange = offset > 0 || limit > 0;

        if (!hasRange && size > limits.MaxWholeFileBytes)
        {
            return TooLargeToReadWhole(context, fullPath, size, limits);
        }

        string[] lines;
        try
        {
            await using var stream = File.OpenRead(fullPath);
            var head = new byte[Math.Min(8192, stream.Length)];
            var read = await stream.ReadAsync(head, cancellationToken);
            if (head.AsSpan(0, read).IndexOf((byte)0) >= 0)
            {
                return "Error: бинарный файл — не читаем как текст.";
            }

            lines = await File.ReadAllLinesAsync(fullPath, cancellationToken);
        }
        catch (IOException ex)
        {
            return $"Error: не удалось прочитать файл: {ex.Message}";
        }

        if (lines.Length == 0)
        {
            return $"{ToolPaths.Display(context, fullPath)} — пустой файл (0 строк)";
        }

        var start = Math.Max(hasRange ? offset : 1, 1);
        if (start > lines.Length)
        {
            return $"{ToolPaths.Display(context, fullPath)} — offset {start} за концом файла " +
                   $"({lines.Length} строк); читать нечего.";
        }

        var count = Math.Max(limit > 0 ? limit : limits.DefaultLimit, 1);
        var end = Math.Min(start + count - 1, lines.Length);

        var builder = new StringBuilder();
        builder.Append(ToolPaths.Display(context, fullPath))
            .Append(" — строки ").Append(start).Append('-').Append(end)
            .Append(" из ").Append(lines.Length).Append('\n');

        var truncated = false;
        var nextOffset = 0;
        for (var i = start - 1; i < end; i++)
        {
            var line = lines[i];
            var rendered = line.Length > limits.MaxLineChars
                ? line[..limits.MaxLineChars] + $"… [+{line.Length - limits.MaxLineChars} симв.]"
                : line;
            if (i > start - 1 && builder.Length + rendered.Length > limits.MaxOutputChars)
            {
                truncated = true;
                nextOffset = i + 1;
                break;
            }

            builder.Append(i + 1).Append(": ").Append(rendered).Append('\n');
        }

        if (truncated)
        {
            builder.Append("… (лимит вывода — перечитай с offset=").Append(nextOffset).Append(")");
        }

        return builder.ToString();
    }

    private static string TooLargeToReadWhole(
        ToolContext context, string fullPath, long size, ReadFileLimits limits)
    {
        var lines = 0;
        try
        {
            foreach (var _ in File.ReadLines(fullPath))
            {
                lines++;
            }
        }
        catch (IOException)
        {
            // Не удалось посчитать строки — не критично, ответ ниже без них.
        }

        var tail = lines > limits.DefaultLimit
            ? $", offset={lines - limits.DefaultLimit + 1} limit={limits.DefaultLimit} для хвоста"
            : string.Empty;
        return $"{ToolPaths.Display(context, fullPath)} — {size / 1024} КБ, {lines} строк: " +
               "слишком большой, чтобы читать целиком. Ничего не прочитано — укажи offset/limit " +
               $"(например offset=1 limit={limits.DefaultLimit} для начала{tail}).";
    }
}