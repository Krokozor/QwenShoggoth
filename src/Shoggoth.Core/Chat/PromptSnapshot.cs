using System.Text;

namespace Shoggoth.Core.Chat;

/// <summary>
/// Читаемый рендер запроса к модели — «снапшот промпта» для диагностики
/// («что модель реально видела»). Включается настройкой
/// <c>HostRuntimeOptions.SavePrompts</c> (дефолт — выкл: промпт жжёт память,
/// QP-паттерн SaveGenerationPrompts).
///
/// Рендер честно соответствует тому, что отправляет OpenAiLlmClient.BuildMessage:
/// role, content, tool_calls, tool_call_id; вложения — ссылкой [image: path]
/// (MULTIMODAL волна 1; сами байты в снапшот не дублируются). Reasoning в запрос
/// НЕ пересылается (BuildMessage его не включает) — в снапшот тоже не попадает.
/// </summary>
public static class PromptSnapshot
{
    public static string Render(IReadOnlyList<ChatMessage> messages)
    {
        var sb = new StringBuilder();
        foreach (var message in messages)
        {
            sb.Append("=== ").Append(message.Role.ToString().ToLowerInvariant());
            if (message.Role == ChatRole.Tool && message.ToolCallId is { } callId)
            {
                sb.Append(" (").Append(callId).Append(')');
            }

            sb.Append(" ===\n");

            if (!string.IsNullOrEmpty(message.Content))
            {
                sb.Append(message.Content).Append('\n');
            }

            // MULTIMODAL (волна 1): вложения рендерим ссылкой (path) — честно,
            // что модель видела картинку; сами байты в снапшот не дублируем.
            // Tool-вложения — UI-only копия (load_image): на wire tool-роль
            // остаётся строкой, модель картинки не видела.
            if (message.Role != ChatRole.Tool && message.Attachments is { Count: > 0 })
            {
                foreach (var attachment in message.Attachments)
                {
                    sb.Append("[image: ").Append(attachment.Path).Append("]\n");
                }
            }

            foreach (var call in message.ToolCalls)
            {
                sb.Append("[tool_call ").Append(call.Name).Append("] ")
                    .Append(call.ArgumentsJson).Append('\n');
            }

            sb.Append('\n');
        }

        return sb.ToString();
    }
}
