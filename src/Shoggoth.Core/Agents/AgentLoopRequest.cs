using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Agents;

/// <summary>
/// Запрос агентного цикла. Конфигурация снапшотится на старте хода
/// (DESIGN.md §16.1): смена настроек действует со следующего хода.
/// </summary>
public sealed class AgentLoopRequest
{
    /// <summary>Разговор; цикл мутирует его (добавляет assistant- и tool-сообщения).</summary>
    public required List<ChatMessage> Conversation { get; init; }

    /// <summary>
    /// Gate мутаций разговора (волна 2, P1-3): UI-читатели берут снимок под тем
    /// же локом. Null — мутации без лока (тесты/прямой запуск цикла).
    /// </summary>
    public object? ConversationGate { get; init; }

    /// <summary>Счётчик id сообщений (монотонный, id не переиспользуются — §16.16).</summary>
    public MessageIdState MessageIds { get; init; } = new();

    /// <summary>LLM-клиент (уже разрешён через SlotManager).</summary>
    public required ILlmClient Llm { get; init; }

    /// <summary>Тулзы, рекламируемые модели (реестр + терминальные).</summary>
    public IReadOnlyList<ToolDefinition> Tools { get; init; } = [];

    /// <summary>Исполнитель тулз для не-терминальных вызовов.</summary>
    public IToolRegistry? ToolRegistry { get; init; }

    /// <summary>Контекст исполнения тулз (агент, рабочая директория, задача).</summary>
    public required ToolContext Context { get; init; }

    /// <summary>Жёсткий лимит итераций цикла за ход.</summary>
    public int MaxIterations { get; init; } = 50;

    /// <summary>Жёсткий лимит tool-вызовов за ход.</summary>
    public int MaxToolCalls { get; init; } = 50;

    public double Temperature { get; init; } = 0.2;

    public int MaxTokens { get; init; } = 4096;

    // ── Семплер и thinking (профиль → цикл → LlmRequest; null = дефолт сервера) ──

    public double? TopP { get; init; }

    public int? TopK { get; init; }

    public double? PresencePenalty { get; init; }

    public double? FrequencyPenalty { get; init; }

    public double? RepetitionPenalty { get; init; }

    public double? MinP { get; init; }

    public int? Seed { get; init; }

    public string? ReasoningEffort { get; init; }

    public bool? EnableThinking { get; init; }

    public bool? PreserveThinking { get; init; }
}

/// <summary>Мутабельный счётчик id сообщений (общий между сессией и циклом).</summary>
public sealed class MessageIdState
{
    public int Next { get; set; } = 1;
}