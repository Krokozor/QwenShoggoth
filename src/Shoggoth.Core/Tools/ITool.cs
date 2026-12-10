using Shoggoth.Core.Llm;

namespace Shoggoth.Core.Tools;

/// <summary>
/// Тулза агента (DESIGN.md §16.14): объявление (Definition) + исполнитель.
/// Новая тулза = новый класс; профили ссылаются на тулзы по имени.
/// </summary>
public interface ITool
{
    ToolDefinition Definition { get; }

    /// <summary>
    /// Результат выполнения — текст, который станет content'ом tool-сообщения.
    /// Ошибки возвращаются как текст ("Error: ..."), агент может восстановиться;
    /// отмена (OperationCanceledException) пробрасывается наверх (DESIGN.md §16.6).
    /// </summary>
    Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default);
}