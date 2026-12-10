namespace Shoggoth.Core.Chat;

public enum ChatRole
{
    System,
    User,
    Assistant,
    Tool,
}

/// <summary>Сообщение разговора (история агента, DESIGN.md §8.2 history.jsonl).</summary>
public sealed class ChatMessage
{
    /// <summary>
    /// Стабильный id в сессии (монотонный счётчик, только растёт — ID не
    /// переиспользуются, DESIGN.md §16.16).
    /// </summary>
    public int Id { get; set; }

    public ChatRole Role { get; set; }

    public string Content { get; set; } = "";

    /// <summary>
    /// Размышления модели к этому сообщению (reasoning_content). Персистятся
    /// в history.jsonl — видимость thinking после рестарта (UI_PLAN §A1).
    /// </summary>
    public string? Reasoning { get; set; }

    /// <summary>Assistant-сообщение: запрошенные моделью tool-вызовы.</summary>
    public List<ToolCall> ToolCalls { get; set; } = [];

    /// <summary>Tool-сообщение: id вызова, на который это ответ.</summary>
    public string? ToolCallId { get; set; }
}

/// <summary>Tool-вызов, запрошенный моделью.</summary>
public sealed class ToolCall
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    /// <summary>Аргументы как raw JSON.</summary>
    public string ArgumentsJson { get; init; } = "{}";
}