using Shoggoth.Core.Chat;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Рендер снапшота промпта (волна 3): честно соответствует тому, что
/// OpenAiLlmClient.BuildMessage отправляет модели — role/content/tool_calls;
/// reasoning в запрос не пересылается и в снапшот не попадает.
/// </summary>
public class PromptSnapshotTests
{
    [Fact]
    public void Render_RolesContentToolCalls()
    {
        var messages = new List<ChatMessage>
        {
            new() { Id = 0, Role = ChatRole.System, Content = "Ты — агент." },
            new() { Id = 1, Role = ChatRole.User, Content = "Привет!" },
            new()
            {
                Id = 2,
                Role = ChatRole.Assistant,
                Content = "",
                Reasoning = "Скрытые мысли — в запрос не уходят",
                ToolCalls =
                [
                    new ToolCall { Id = "call_1", Name = "shell", ArgumentsJson = "{\"cmd\":\"ls\"}" },
                ],
            },
            new() { Id = 3, Role = ChatRole.Tool, Content = "ok", ToolCallId = "call_1" },
        };

        var snapshot = PromptSnapshot.Render(messages);

        Assert.Contains("=== system ===\nТы — агент.", snapshot);
        Assert.Contains("=== user ===\nПривет!", snapshot);
        Assert.Contains("[tool_call shell] {\"cmd\":\"ls\"}", snapshot);
        Assert.Contains("=== tool (call_1) ===\nok", snapshot);

        // Reasoning модель в запросе не видит (BuildMessage его не включает) —
        // снапшот честен и его не содержит.
        Assert.DoesNotContain("Скрытые мысли", snapshot);
    }

    [Fact]
    public void Render_EmptyConversation_EmptyString()
    {
        Assert.Equal("", PromptSnapshot.Render([]));
    }

    [Fact]
    public void Render_AssistantWithEmptyContent_OnlyHeader()
    {
        var messages = new List<ChatMessage>
        {
            new() { Id = 1, Role = ChatRole.Assistant, Content = "" },
        };

        var snapshot = PromptSnapshot.Render(messages);

        Assert.Equal("=== assistant ===\n\n", snapshot);
    }
}
