using System.Text;
using Shoggoth.Core.IO;
using Shoggoth.Core.Llm;

namespace Shoggoth.Core.Tools.Files;

/// <summary>
/// Точечная замена текста (порт QP EditFileTool) — самая ценная файловая тулза:
/// через shell надёжно не делается (sed/PowerShell -replace — боль с многострочными
/// строками, кавычками, regex-экранинением).
///
/// Контракт: old_string должен совпасть с содержимым файла РОВНО ОДИН РАЗ.
/// Толерантность к EOL: при промахе точного матча обе стороны нормализуются к LF
/// (CRLF/микс-окончания — реальная беда на Windows); результат пишется с
/// доминирующим EOL файла. Запись атомарная.
///
/// Кодировка (W5-9, волна 5): BOM/UTF-16 исходного файла сохраняются — правка
/// .csproj с BOM не снимает его молча (шум в git-diff), UTF-16 не конвертируется
/// в UTF-8.
/// </summary>
[Tool(
    ToolNames.EditFile,
    "Replace exact text in a file. old_string must match the file content exactly once " +
    "(otherwise the error reports the match count - extend the context to make it unique). " +
    "Line endings are tolerated: CRLF/LF/mixed all work. To create a new file use write_file.")]
public sealed class EditFileTool : ITool
{
    // Потолок размера файла для правки (аудит, OOM-защита): edit_file держит
    // файл целиком в памяти (ReadAllBytes), без капа гигантский лог/бинарь
    // уронил бы хост — та же беда, от которой капы есть у read_file/grep.
    // Лимиты мутабельны (правка из UI действует немедленно), null — дефолт.
    private readonly ToolLimitsOptions? _limits;
    private static readonly ReadFileLimits DefaultLimits = new();

    public EditFileTool(ToolLimitsOptions? limits = null) => _limits = limits;

    private long MaxEditBytes => _limits?.ReadFile.MaxFileBytes ?? DefaultLimits.MaxFileBytes;

    public ToolDefinition Definition { get; } = ToolSchema.From<EditFileTool>();

    /// <summary>Схема — из атрибутов (единый стиль QP); парсинг — в ExecuteAsync.</summary>
    public sealed class Args
    {
        [ToolParameter("File path", Required = true)]
        public string Path { get; set; } = "";

        [ToolParameter("Exact text to replace (must match exactly once)", Required = true)]
        public string OldString { get; set; } = "";

        [ToolParameter("Replacement text", Required = true)]
        public string NewString { get; set; } = "";
    }

    public async Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        // #123: ловля гонки — корень на старте вызова; сверяем после чтения
        // файла (до любой записи). Сменился → ничего не пишем, честный отказ.
        var root = context.CaptureRoot();
        using var document = ToolArguments.Parse(argumentsJson);
        var path = ToolArguments.GetString(document, "path");
        var (fullPath, error) = ToolPaths.Resolve(context, path);
        if (fullPath is null)
        {
            return context.Fail(error!);
        }

        var oldString = ToolArguments.GetString(document, "old_string");
        var newString = ToolArguments.GetString(document, "new_string");
        if (string.IsNullOrEmpty(oldString))
        {
            return context.Fail("Error: old_string обязателен и не может быть пустым");
        }

        // new_string — обязательный параметр: null/отсутствие → внятная ошибка,
        // а не ArgumentNullException из string.Replace (реестр превратил бы её
        // в «Error: Value cannot be null» без указания, какой параметр).
        if (newString is null)
        {
            return context.Fail("Error: обязателен параметр 'new_string' (пустая строка — легальное удаление)");
        }

        if (!File.Exists(fullPath))
        {
            return context.Fail($"Error: файл не найден: {ToolPaths.Display(context, fullPath)}");
        }

        // OOM-защита (аудит): до ReadAllBytesAsync сверяем размер — иначе одна
        // «безобидная» правка гигантского файла материализовала бы его в памяти.
        var size = new FileInfo(fullPath).Length;
        if (size > MaxEditBytes)
        {
            return context.Fail($"Error: файл слишком большой ({size / 1024 / 1024} МБ > лимита " +
                   $"{MaxEditBytes / 1024 / 1024} МБ) — edit_file держит файл в памяти. " +
                   "Правь крупный файл точечно через shell или режь его.");
        }

        var bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken);
        var (encoding, headerLength) = DetectEncoding(bytes);
        var content = encoding.GetString(bytes, headerLength, bytes.Length - headerLength);
        var display = ToolPaths.Display(context, fullPath);

        // #123: корень ушёл во время вызова — не пишем в старую папку.
        var mismatch = context.RootMismatch(root);
        if (mismatch is not null)
        {
            return context.Fail(mismatch);
        }

        var matches = CountOccurrences(content, oldString);
        if (matches == 1)
        {
            AtomicFile.WriteAllText(
                fullPath, content.Replace(oldString, newString, StringComparison.Ordinal), encoding);
            context.MarkCsEdit(fullPath); // ROSLYN.md: диагностика один раз на батч (AgentLoop)
            return $"Отредактировано {display}";
        }

        if (matches > 1)
        {
            return context.Fail($"Error: old_string встречается {matches} раз — расширь контекст, чтобы совпадение стало единственным");
        }

        // Точного совпадения нет: вероятно, файл с CRLF (или смешанные окончания),
        // а old_string передан с LF. Повторяем с нормализацией к LF; запись —
        // с доминирующим EOL файла (единые окончания в итоге).
        var eol = DominantEol(content);
        var normalizedContent = content.Replace("\r\n", "\n");
        var normalizedOld = oldString.Replace("\r\n", "\n");
        var normalizedNew = newString.Replace("\r\n", "\n");

        var normalizedMatches = CountOccurrences(normalizedContent, normalizedOld);
        if (normalizedMatches == 0)
        {
            var hint = context.AllowEditHint ? FindEditHint(normalizedContent, normalizedOld) : "";
            return context.Fail("Error: old_string не найден в файле" + hint);
        }

        if (normalizedMatches > 1)
        {
            return context.Fail($"Error: old_string (после нормализации окончаний) встречается {normalizedMatches} раз — расширь контекст");
        }

        var replaced = normalizedContent.Replace(normalizedOld, normalizedNew, StringComparison.Ordinal);
        if (eol == "\r\n")
        {
            replaced = replaced.Replace("\n", "\r\n");
        }

        AtomicFile.WriteAllText(fullPath, replaced, encoding);
        context.MarkCsEdit(fullPath); // ROSLYN.md: диагностика один раз на батч (AgentLoop)
        return $"Отредактировано {display} (нормализация окончаний строк)";
    }

    // Подсказка только по уникальному началу строки. Даже при близком
    // совпадении замена требует следующего точного вызова.
    private static string FindEditHint(string content, string oldString)
    {
        var prefix = oldString.AsSpan().TrimStart();
        prefix = prefix[..Math.Min(prefix.Length, 8)];
        while (prefix.Length >= 4)
        {
            var start = content.AsSpan().IndexOf(prefix, StringComparison.Ordinal);
            if (start >= 0)
            {
                if (content.AsSpan(start + 1).Contains(prefix, StringComparison.Ordinal)) break;
                var sample = content.AsSpan(start, Math.Min(200, content.Length - start));
                var end = sample.IndexOf('\n');
                if (end >= 0) sample = sample[..end];
                return $"\nПохожий фрагмент (только для сверки): {sample}";
            }

            prefix = prefix[..^1];
        }

        return "";
    }

    /// <summary>
    /// Кодировка файла по BOM: UTF-8 BOM, UTF-16 LE/BE; иначе UTF-8 без BOM.
    /// Возвращает кодировку и длину заголовка BOM (сколько байт пропустить).
    /// </summary>
    internal static (Encoding Encoding, int HeaderLength) DetectEncoding(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return (new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), 3);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return (Encoding.Unicode, 2); // UTF-16 LE
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return (Encoding.BigEndianUnicode, 2); // UTF-16 BE
        }

        return (new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 0);
    }

    /// <summary>Доминирующее окончание строки: CRLF, если CRLF-строк не меньше одиночных LF.</summary>
    private static string DominantEol(string content)
    {
        var crlf = CountOccurrences(content, "\r\n");
        var lf = content.Length - content.Replace("\n", string.Empty).Length;
        var bareLf = lf - crlf;
        return crlf >= bareLf ? "\r\n" : "\n";
    }

    private static int CountOccurrences(string text, string value)
    {
        if (value.Length == 0)
        {
            return 0;
        }

        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }
}
