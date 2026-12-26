using Shoggoth.Core.Chat;
using Shoggoth.Core.Runtime;

namespace Shoggoth.Core.Scripts;

/// <summary>
/// Сообщение истории агента для скриптов (волна 5 SCRIPT_BUNDLES).
/// В отличие от PR #152: экспонирует Arguments и Timestamp, без лимита записей.
/// </summary>
public sealed record AgentMessage(
    int Id,
    string Role,
    string Content,
    string? Tool,
    string? Arguments,
    string? Outcome,
    DateTimeOffset? Timestamp,
    long? DurationMs,
    int? PromptTokens,
    int? CompletionTokens)
{
    public override string ToString() =>
        $"#{Id} {Role}{(Tool is null ? "" : $" {Tool}")}{(Outcome is null ? "" : $" [{Outcome}]")} ({Content.Length} chars)";
}

/// <summary>
/// Снимок истории разговора агента (волна 5 SCRIPT_BUNDLES).
/// Без лимита записей: история очищается при компакции, query сам фильтрует.
/// LINQ по Messages — достаточно, helper methods не нужны.
/// </summary>
public sealed class AgentHistory
{
    public IReadOnlyList<AgentMessage> Messages { get; }

    /// <summary>
    /// Была ли компакция: ранние сообщения заменены сводкой и в снапшот не
    /// попадают (CompactionCount сессии).
    /// </summary>
    public bool HasEarlierMessages { get; }

    private AgentHistory(List<AgentMessage> messages, bool hasEarlierMessages)
    {
        Messages = messages.AsReadOnly();
        HasEarlierMessages = hasEarlierMessages;
    }

    internal static AgentHistory Capture(AgentSession session)
    {
        lock (session.ConversationGate)
        {
            var source = session.Conversation;
            var rows = new List<AgentMessage>(source.Count);

            // Парим tool-вызовы с результатами по позиции в пакете
            ChatMessage? currentAssistant = null;
            var callPosition = 0;

            foreach (var message in source)
            {
                if (message.Role == ChatRole.System)
                    continue;

                string? tool = null;
                string? arguments = null;

                if (message.Role == ChatRole.Assistant)
                {
                    currentAssistant = message;
                    callPosition = 0;
                }
                else if (message.Role == ChatRole.Tool)
                {
                    callPosition++;
                    if (currentAssistant?.ToolCalls is { } calls && callPosition <= calls.Count)
                    {
                        var call = calls[callPosition - 1];
                        // ToolCallId может быть null (старая история) — тогда верим
                        // позиции; id есть, но не совпал с вызовом — битая история,
                        // лучше оставить null, чем приписать результат не тому вызову
                        // (конвенция ToolMessagePair).
                        if (message.ToolCallId is null || message.ToolCallId == call.Id)
                        {
                            tool = call.Name;
                            arguments = call.ArgumentsJson;
                        }
                    }
                }

                var outcome = message.Evidence is { } evidence && evidence.Valid()
                    ? evidence.Outcome.ToString()
                    : null;

                rows.Add(new AgentMessage(
                    message.Id,
                    message.Role.ToString(),
                    message.Content,
                    tool,
                    arguments,
                    outcome,
                    message.Timestamp,
                    message.DurationMs,
                    message.Usage?.ReportedPrompt,
                    message.Usage?.ReportedCompletion));
            }

            // Компакция заменяет разговор сводкой — более ранние сообщения уже
            // не восстановить из снапшота; директор видит этот факт по флагу.
            return new AgentHistory(rows, session.CompactionCount > 0);
        }
    }

    public string Statistics()
    {
        var toolMessages = Messages.Where(m => m.Role == nameof(ChatRole.Tool)).ToList();
        var toolCounts = toolMessages
            .GroupBy(m => m.Tool ?? "?")
            .OrderByDescending(g => g.Count())
            .Select(g => $"{g.Key}={g.Count()}");

        return $"messages={Messages.Count} toolResults={toolMessages.Count}" +
            (toolCounts.Any() ? "\n" + string.Join(", ", toolCounts) : "");
    }

    public IEnumerable<AgentMessage> Search(string text) =>
        Messages.Where(m => m.Content.Contains(text, StringComparison.OrdinalIgnoreCase));

    public string? Read(int id) =>
        Messages.FirstOrDefault(m => m.Id == id)?.Content;

    public override string ToString() => Statistics();
}
