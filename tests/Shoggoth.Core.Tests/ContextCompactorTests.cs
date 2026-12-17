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
    public void EstimateTokens_CountsImageAttachments()
    {
        // MULTIMODAL (волна 4): на каждое вложение начисляется imageTokenEstimate
        // поверх chars/4 — иначе «текст маленький, картинок много» не триггерит
        // компакцию.
        var messages = new List<ChatMessage>
        {
            new()
            {
                Content = new string('a', 100),
                Attachments =
                [
                    new ChatAttachment { Path = "agents/x/uploads/a.png", Mime = "image/png", SizeBytes = 1 },
                    new ChatAttachment { Path = "agents/x/uploads/b.png", Mime = "image/png", SizeBytes = 1 },
                ],
            },
        };

        // 100 chars / 4 = 25 + 2 картинки * 1024 (дефолт).
        Assert.Equal(25 + 2 * 1024, ContextCompactor.EstimateTokens(messages));
        // Кастомная оценка на картинку.
        Assert.Equal(25 + 2 * 500, ContextCompactor.EstimateTokens(messages, 500));
    }

    [Fact]
    public void EstimateTokens_IgnoresReasoning_NotSentToServer()
    {
        // Reasoning в запрос не уходит (OpenAiLlmClient.BuildMessage его не
        // включает) — оценка должна считать только то, что попадёт в контекст.
        // Учёт размышлений завышал оценку и триггерил компакцию раньше срока.
        var messages = new List<ChatMessage>
        {
            new()
            {
                Content = "текст",
                Reasoning = new string('ы', 4000),
            },
        };

        // Считаем только content: 5 chars / 4 = 1 (reasoning — 0).
        Assert.Equal(1, ContextCompactor.EstimateTokens(messages));
    }

    [Fact]
    public void FindBoundary_TooFewMessages_NoCompaction()
    {
        var conversation = SystemConversation(3); // system + 2
        var options = new CompactionOptions { MinMessagesToCompact = 6 };

        Assert.Equal(conversation.Count, ContextCompactor.FindBoundary(conversation, options));
    }

    [Fact]
    public void FindBoundary_NoSystemPrompt_CountsAllMessages()
    {
        // D-13 (волна 4): без system на индексе 0 считаются все сообщения.
        var conversation = new List<ChatMessage>
        {
            new() { Id = 1, Role = ChatRole.User, Content = "У" },
            new() { Id = 2, Role = ChatRole.Assistant, Content = "А" },
            new() { Id = 3, Role = ChatRole.User, Content = "У" },
            new() { Id = 4, Role = ChatRole.Assistant, Content = "А" },
            new() { Id = 5, Role = ChatRole.User, Content = "У" },
        };
        var options = new CompactionOptions { MinMessagesToCompact = 2, KeepRatio = 0.3 };

        // Объёмная граница (QP): sum=10, budget=3; хвост набирается с конца,
        // сообщение, выводящее хвост за бюджет, не включается → 1 сообщение.
        Assert.Equal(4, ContextCompactor.FindBoundary(conversation, options));
    }

    [Fact]
    public async Task CompactAsync_ConversationWithoutSystem_FirstMessageGoesToSummary()
    {
        // D-13 (волна 4): профиль без SystemPrompt легально начинает разговор с
        // пользовательского хода — компакция не должна молча его терять.
        var conversation = new List<ChatMessage>
        {
            new() { Id = 1, Role = ChatRole.User, Content = "Первое сообщение" },
            new() { Id = 2, Role = ChatRole.Assistant, Content = "Ответ 2" },
            new() { Id = 3, Role = ChatRole.User, Content = "Сообщение 3" },
            new() { Id = 4, Role = ChatRole.Assistant, Content = "Ответ 4" },
            new() { Id = 5, Role = ChatRole.User, Content = "Сообщение 5" },
            new() { Id = 6, Role = ChatRole.Assistant, Content = "Ответ 6" },
        };
        var options = new CompactionOptions { MinMessagesToCompact = 2, KeepRatio = 0.3 };

        string? summarizePrompt = null;
        var result = await new ContextCompactor().CompactAsync(
            conversation,
            new AgentLayers(),
            "Системный промпт",
            (prompt, _) =>
            {
                summarizePrompt ??= prompt;
                return Task.FromResult("Сводка");
            },
            options);

        Assert.NotNull(result);
        // Первое сообщение не потеряно: попало в сегмент сводки
        Assert.Contains("Первое сообщение", summarizePrompt);
        // Объёмный хвост: budget=6, последнее сообщение (3) влезает, следующее
        // (4) — вывело бы за бюджет → boundary=5, хвост = 1 сообщение.
        Assert.Equal(2, result!.Conversation.Count); // system + 1 хвостовой
        Assert.Equal(ChatRole.System, result.Conversation[0].Role);
        Assert.Equal("Ответ 6", result.Conversation[1].Content);
    }

    [Fact]
    public void FindBoundary_KeepsTailByRatio()
    {
        var conversation = SystemConversation(10); // system + 9
        var options = new CompactionOptions { MinMessagesToCompact = 2, KeepRatio = 0.3 };

        // Объёмная граница: sum=43, budget=12; хвост = 2 сообщения (5+4≤12),
        // третье (4) вывело бы за бюджет → boundary = 8.
        Assert.Equal(8, ContextCompactor.FindBoundary(conversation, options));
    }

    [Fact]
    public void EstimateCompactedPrompt_TooFewMessages_Zero()
    {
        // Сжимать нечего (граница в конце) → 0: компакция не поможет, вердикт
        // кандидата не должен обещать сжатие (шаг 3 SERVER_PREFERENCE).
        var conversation = SystemConversation(3); // system + 2 < MinMessagesToCompact
        var options = new CompactionOptions { MinMessagesToCompact = 6 };

        Assert.Equal(0, ContextCompactor.EstimateCompactedPrompt(
            conversation, options, MultimodalOptions.DefaultImageTokenEstimate));
    }

    [Fact]
    public void EstimateCompactedPrompt_CountsVerbatimTailOnly()
    {
        // system + 10; keep = round(10 * 0.3) = 3 → boundary = 8, хвост =
        // «Сообщение 9/10/11». system и голова НЕ считаются (нижняя оценка).
        var conversation = SystemConversation(11);
        var options = new CompactionOptions { MinMessagesToCompact = 6, KeepRatio = 0.3 };

        // 11 + 12 + 12 = 35 chars → 35/4 = 8.
        Assert.Equal(8, ContextCompactor.EstimateCompactedPrompt(
            conversation, options, MultimodalOptions.DefaultImageTokenEstimate));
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

    [Fact]
    public async Task CompactAsync_FullMode_EntireConversationGoesToSummary()
    {
        // «Суммаризовать весь контекст» (QP-паттерн): вся история после system
        // уходит в слои, в разговоре остаётся только system с блоком слоёв.
        var conversation = SystemConversation(8); // system + 7

        string? summarizePrompt = null;
        var result = await new ContextCompactor().CompactAsync(
            conversation,
            new AgentLayers(),
            "Системный промпт",
            (prompt, _) =>
            {
                summarizePrompt ??= prompt;
                return Task.FromResult("Сводка");
            },
            full: true);

        Assert.NotNull(result);
        Assert.Contains("Сообщение 2", summarizePrompt); // начало сегмента
        Assert.Contains("Сообщение 8", summarizePrompt); // конец сегмента
        Assert.Single(result!.Conversation);             // хвоста нет
        Assert.Equal(ChatRole.System, result.Conversation[0].Role);
        Assert.Contains("Сводка", result.Conversation[0].Content);
        Assert.Equal("Сводка", result.Layers.L3);
    }

    [Fact]
    public async Task CompactAsync_FullMode_IgnoresMinMessagesThreshold()
    {
        // Полный режим явный (кнопка UI): MinMessagesToCompact не применяется.
        var conversation = SystemConversation(3); // system + 2 < MinMessagesToCompact=6
        var options = new CompactionOptions { MinMessagesToCompact = 6 };

        var result = await new ContextCompactor().CompactAsync(
            conversation,
            new AgentLayers(),
            "Системный промпт",
            (_, _) => Task.FromResult("Сводка"),
            options,
            full: true);

        Assert.NotNull(result);
        Assert.Single(result!.Conversation);
    }

    [Fact]
    public async Task CompactAsync_FullMode_OnlySystem_NothingToCompact()
    {
        var conversation = new List<ChatMessage>
        {
            new() { Id = 1, Role = ChatRole.System, Content = "Системный промпт" },
        };

        var result = await new ContextCompactor().CompactAsync(
            conversation,
            new AgentLayers(),
            "Системный промпт",
            (_, _) => Task.FromResult("Сводка"),
            full: true);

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