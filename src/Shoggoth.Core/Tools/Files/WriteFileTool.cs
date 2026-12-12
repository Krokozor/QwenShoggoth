using System.Text.Json;
using Shoggoth.Core.IO;
using Shoggoth.Core.Llm;

namespace Shoggoth.Core.Tools.Files;

/// <summary>
/// Полная запись файла (порт QP WriteFileTool): создание директорий по пути,
/// атомарная запись (AtomicFile — сбой посреди записи не оставляет полудокумент).
/// Многострочный контент через shell — ад с кавычками; это не «пара команд».
/// </summary>
public sealed class WriteFileTool : ITool
{
    public ToolDefinition Definition { get; } = new()
    {
        Name = ToolNames.WriteFile,
        Description =
            "Записать текст в файл (создаёт директории при необходимости; перезаписывает целиком). " +
            "Для точечных правок существующего файла — edit_file.",
        ParametersJsonSchema =
            """{"type":"object","properties":{"path":{"type":"string","description":"Путь к файлу"},"content":{"type":"string","description":"Полное новое содержимое файла"}},"required":["path","content"]}""",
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

        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        AtomicFile.WriteAllText(fullPath, content);
        return $"Записано {content.Length} симв. в {ToolPaths.Display(context, fullPath)}";
    }
}
