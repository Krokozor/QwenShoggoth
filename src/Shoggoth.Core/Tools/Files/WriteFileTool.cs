using System.Text.Json;
using Shoggoth.Core.IO;
using Shoggoth.Core.Llm;

namespace Shoggoth.Core.Tools.Files;

/// <summary>
/// Полная запись файла (порт QP WriteFileTool): создание директорий по пути,
/// атомарная запись (AtomicFile — сбой посреди записи не оставляет полудокумент).
/// Многострочный контент через shell — ад с кавычками; это не «пара команд».
/// </summary>
[Tool(
    ToolNames.WriteFile,
    "Write text to a file, creating directories if needed. Overwrites the file completely. " +
    "For targeted edits of an existing file use edit_file.")]
public sealed class WriteFileTool : ITool
{
    public ToolDefinition Definition { get; } = ToolSchema.From<WriteFileTool>();

    /// <summary>Схема — из атрибутов (единый стиль QP); парсинг — в ExecuteAsync.</summary>
    public sealed class Args
    {
        [ToolParameter("File path", Required = true)]
        public string Path { get; set; } = "";

        [ToolParameter("Full new content of the file", Required = true)]
        public string Content { get; set; } = "";
    }

    public async Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        // #123: ловля гонки — корень на старте вызова; перед записью сверяем.
        // Сменился → ничего не пишем, честный отказ (агент повторит от нового корня).
        var root = context.CaptureRoot();
        using var document = ToolArguments.Parse(argumentsJson);
        var path = ToolArguments.GetString(document, "path");
        var (fullPath, error) = ToolPaths.Resolve(context, path);
        if (fullPath is null)
        {
            return context.Fail(error!);
        }

        // content — обязательный параметр: отсутствие параметра — ошибка, а не
        // «записать пустой файл» (молчаливая порча существующего файла при
        // промахе модели). Пустая строка — легальная явная перезапись.
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("content", out var contentValue)
            || contentValue.ValueKind != JsonValueKind.String)
        {
            return context.Fail("Error: обязателен параметр 'content' (пустая строка — легальная перезапись)");
        }

        var content = contentValue.GetString() ?? string.Empty;

        // #123: корень ушёл во время вызова — не делаем ничего (даже директорию
        // не создаём), честный отказ. Агент повторит операцию от нового корня.
        var mismatch = context.RootMismatch(root);
        if (mismatch is not null)
        {
            return context.Fail(mismatch);
        }

        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        AtomicFile.WriteAllText(fullPath, content);
        context.MarkCsEdit(fullPath); // ROSLYN.md: диагностика один раз на батч (AgentLoop)
        return $"Записано {content.Length} симв. в {ToolPaths.Display(context, fullPath)}";
    }
}
