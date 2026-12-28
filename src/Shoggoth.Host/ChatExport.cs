using System.Text;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
using Shoggoth.Core.IO;

namespace Shoggoth.Host;

/// <summary>
/// Экспорт чата и форматирование событий агента: общая реализация для
/// страницы чата агента (AgentChat.razor) и нод рабочего пространства
/// (Workspace.razor) — один код, два потребителя.
/// </summary>
public static class ChatExport
{
    /// <summary>
    /// Весь чат в markdown-подобный текст (формат QP BuildChatText):
    /// role-заголовки, reasoning, контент, tool-вызовы. Общий для
    /// копирования в буфер обмена и сохранения в файл.
    /// </summary>
    public static string BuildChatText(IReadOnlyList<ChatMessage> messages)
    {
        var sb = new StringBuilder();
        foreach (var message in messages)
        {
            sb.Append("### ").Append(message.Role.ToString().ToLowerInvariant()).Append('\n');
            if (!string.IsNullOrWhiteSpace(message.Reasoning))
            {
                sb.Append("[reasoning]\n").Append(message.Reasoning).Append('\n');
            }

            if (!string.IsNullOrWhiteSpace(message.Content))
            {
                sb.Append(message.Content).Append('\n');
            }

            foreach (var call in message.ToolCalls)
            {
                sb.Append("[tool call] ").Append(call.Name).Append('\n')
                    .Append(ToolCallText.UnescapeForDisplay(call.ArgumentsJson)).Append('\n');
            }

            sb.Append('\n');
        }

        return sb.ToString();
    }

    /// <summary>
    /// Одно сообщение для буфера обмена: мысли + tool-вызовы + контент
    /// (QP CopyMessage копирует сообщение целиком, с мыслями).
    /// </summary>
    public static string BuildMessageText(ChatMessage message)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(message.Reasoning))
        {
            sb.Append("[мысли]\n").Append(message.Reasoning).Append('\n');
        }

        foreach (var call in message.ToolCalls)
        {
            sb.Append("[tool call] ").Append(call.Name).Append('\n')
                .Append(ToolCallText.UnescapeForDisplay(call.ArgumentsJson)).Append('\n');
        }

        sb.Append(message.Content);
        return sb.ToString();
    }

    /// <summary>Человекочитаемое описание события агента (лента «последние события»).</summary>
    public static string DescribeEvent(AgentEvent agentEvent) => agentEvent switch
    {
        AssistantMessageEvent m => $"assistant: {Truncate(m.Message.Content, 100)}",
        ToolCallStartedEvent t => $"→ {t.Name}({Truncate(ToolCallText.UnescapeForDisplay(t.ArgumentsJson), 60)})",
        ToolCallFinishedEvent t => $"← {t.Name}: {Truncate(t.Result, 60)}",
        // Чанки живого вывода (TOOL_VISIBILITY волна 3) в ленту не попадают
        // (фильтр LiveHub) — честный switch на случай прямого вызова.
        ToolOutputEvent => "",
        InjectedMessageEvent m => $"вложено: {Truncate(m.Message.Content, 60)} ({m.Message.Attachments?.Count ?? 0} картинок)",
        TerminalToolCalledEvent t => $"терминал: {t.Name}",
        AgentDoneEvent d => d.FinalText is null
            ? "ход завершён (терминальная тулза)"
            : $"ход завершён: {Truncate(d.FinalText, 100)}",
        AgentErrorEvent e => $"ОШИБКА: {e.Message}",
        _ => agentEvent.GetType().Name,
    };

    public static string Truncate(string text, int max) => TextTruncate.Truncate(text, max);
}