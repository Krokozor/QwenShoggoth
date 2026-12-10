using Shoggoth.Core.Chat;
using Shoggoth.Core.Compaction;
using Xunit;

namespace Shoggoth.Core.Tests;

public class ContextCompactorTests
{
    [Fact]
    public void EstimateTokens_CharsOver4()
    {
        var messages = new List<ChatMessage>
        {
            new() { Content = new string('a', 100) },
            new() { Content = new string('b', 99) },
        };

        Assert.Equal(49, ContextCompactor.EstimateTokens(messages)); // 199 / 4
    }

    [Fact]
    public void FindBoundary_TooFewMessages_NoCompaction()
    {
        var conversation = SystemConversation(3); // system + 2
        var options = new CompactionOptions { MinMessagesToCompact = 6 };

        Assert.Equal(conversation.Count, ContextCompactor.FindBoundary(conversation, options));
    }

    [Fact]
    public void FindBoundary_KeepsTailByRatio()
    {
        var conversation = SystemConversation(10); // system + 9
        var options = new CompactionOptions { MinMessagesToCompact = 2, KeepRatio = 0.3 };

        // keep = round(9 * 0.3) = 3 → boundary = 10 - 3 = 7
        Assert.Equal(7, ContextCompactor.FindBoundary(conversation, options));
    }

    [Fact]
    public async Task CompactAsync_RotatesLayers_KeepsTail()
    {
        var conversation = SystemConversation(8); // system + 7
        var options = new CompactionOptions { MinMessagesToCompact = 2, KeepRatio = 0.3 };
        var layers = new AgentLayers { L3 = "Старый L3" };

        string? summarizePrompt = null;
        var result = await new ContextCompactor().CompactAsync(
            conversation,
            layers,
            "Системный промпт",
            (prompt, _) =>
            {
                summarizePrompt ??= prompt;
                return Task.FromResult("Новая сводка");
            },
            options);

        Assert.NotNull(result);
        Assert.Equal("Новая сводка", result!.Layers.L3);
        Assert.Equal("Старый L3", result.Layers.L2); // старый L3 → L2
        Assert.Null(result.Layers.L1);               // нечего сливать
        Assert.Contains("Новая сводка", result.Conversation[0].Content);
        Assert.Contains("Системный промпт", result.Conversation[0].Content);

        var boundary = ContextCompactor.FindBoundary(conversation, options);
        Assert.Equal(1 + conversation.Count - boundary, result.Conversation.Count);
        Assert.Contains("сегмент", summarizePrompt);
    }

    [Fact]
    public async Task CompactAsync_MergesOldLayers()
    {
        var conversation = SystemConversation(8);
        var options = new CompactionOptions { MinMessagesToCompact = 2, KeepRatio = 0.3 };
        var layers = new AgentLayers { L1 = "Старый L1", L2 = "Старый L2" };

        var prompts = new List<string>();
        var result = await new ContextCompactor().CompactAsync(
            conversation,
            layers,
            "Системный промпт",
            (prompt, _) =>
            {
                prompts.Add(prompt);
                return Task.FromResult(prompt.Contains("<l1>") ? "Слияние" : "Сводка");
            },
            options);

        Assert.NotNull(result);
        Assert.Equal("Слияние", result!.Layers.L1);
        Assert.Equal(2, prompts.Count); // сводка + слияние
    }

    [Fact]
    public async Task CompactAsync_EmptySummary_NoCompaction()
    {
        var conversation = SystemConversation(8);
        var options = new CompactionOptions { MinMessagesToCompact = 2 };

        var result = await new ContextCompactor().CompactAsync(
            conversation,
            new AgentLayers(),
            "Системный промпт",
            (_, _) => Task.FromResult("   "),
            options);

        Assert.Null(result);
    }

    private static List<ChatMessage> SystemConversation(int total)
    {
        var conversation = new List<ChatMessage>
        {
            new() { Id = 1, Role = ChatRole.System, Content = "Системный промпт" },
        };
        for (var i = 2; i <= total; i++)
        {
            conversation.Add(new ChatMessage
            {
                Id = i,
                Role = i % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                Content = $"Сообщение {i}",
            });
        }

        return conversation;
    }
}