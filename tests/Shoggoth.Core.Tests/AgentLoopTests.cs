using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Xunit;

namespace Shoggoth.Core.Tests;

public class AgentLoopTests
{
    [Fact]
    public async Task TextAnswer_DoneWithFinalText()
    {
        var client = new ScriptedLlmClient();
        client.EnqueueText("Hello! ", "I am done.");
        var conversation = new List<ChatMessage>();

        var events = await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            Context = NewContext(),
        });

        Assert.Contains(events, e => e is AgentDoneEvent { FinalText: "Hello! I am done." });
        var assistant = Assert.Single(conversation);
        Assert.Equal(ChatRole.Assistant, assistant.Role);
        Assert.Empty(assistant.ToolCalls);
    }

    [Fact]
    public async Task ToolCall_ExecutedThenDone()
    {
        var client = new ScriptedLlmClient();
        client.EnqueueToolCall("echo", "{\"text\":\"hi\"}");
        client.EnqueueText("Got it.");
        var registry = new InMemoryToolRegistry();
        registry.Register(new EchoTool());
        var conversation = new List<ChatMessage>();

        var events = await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            ToolRegistry = registry,
            Tools = [new ToolDefinition { Name = "echo", Description = "Echo" }],
            Context = NewContext(),
        });

        Assert.Contains(events, e => e is ToolCallFinishedEvent { Name: "echo" });
        Assert.Contains(events, e => e is AgentDoneEvent { FinalText: "Got it." });

        // разговор: assistant(tool_call) + tool(результат) + assistant(текст)
        Assert.Equal(3, conversation.Count);
        Assert.Equal(ChatRole.Tool, conversation[1].Role);
        Assert.Contains("hi", conversation[1].Content);
    }

    [Fact]
    public async Task TerminalTool_RoutedNotExecuted()
    {
        var client = new ScriptedLlmClient();
        client.EnqueueToolCall(TerminalTools.SendMessage, "{\"to\":\"x\",\"text\":\"y\"}");
        var conversation = new List<ChatMessage>();

        var events = await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            ToolRegistry = new InMemoryToolRegistry(),
            Context = NewContext(),
        });

        Assert.Contains(events, e => e is TerminalToolCalledEvent { Name: TerminalTools.SendMessage });
        Assert.Contains(events, e => e is AgentDoneEvent);

        // плейсхолдер-ответ держит разговор well-formed
        var last = conversation[^1];
        Assert.Equal(ChatRole.Tool, last.Role);
        Assert.Contains("routed", last.Content);
    }

    [Fact]
    public async Task TerminalTool_DeniedByProfile_NotRouted()
    {
        // Новое finding (верификация волны 4): терминальные тулзы тоже под
        // политикой профиля — запрещённая DeniedTools не маршрутизируется
        // (H-1 закрыт полностью, а не только для тулз реестра).
        var client = new ScriptedLlmClient();
        client.EnqueueToolCall(TerminalTools.SendMessage, "{\"to\":\"x\",\"text\":\"y\"}");
        client.EnqueueText("Сделал.");
        var conversation = new List<ChatMessage>();

        var events = await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            ToolRegistry = new InMemoryToolRegistry(),
            Context = NewContext(),
            Profile = new AgentProfile
            {
                Id = "restricted",
                Name = "Restricted",
                DeniedTools = [TerminalTools.SendMessage],
            },
        });

        Assert.DoesNotContain(events, e => e is TerminalToolCalledEvent);
        Assert.Contains(events, e => e is AgentDoneEvent { FinalText: "Сделал." });

        // разговор well-formed: тул получила ответ-отказ, а не повисла
        Assert.Contains(conversation,
            m => m.Role == ChatRole.Tool && m.Content.Contains("не разрешена"));
    }

    [Fact]
    public async Task IterationLimit_ErrorEvent()
    {
        var client = new ScriptedLlmClient();
        for (var i = 0; i < 5; i++)
        {
            client.EnqueueToolCall("echo", $"{{\"n\":{i}}}");
        }

        var registry = new InMemoryToolRegistry();
        registry.Register(new EchoTool());

        var events = await CollectAsync(new AgentLoopRequest
        {
            Conversation = [],
            Llm = client,
            ToolRegistry = registry,
            MaxIterations = 3,
            Context = NewContext(),
        });

        Assert.Contains(events, e => e is AgentErrorEvent);
    }

    [Fact]
    public async Task UnknownTool_ErrorTextInConversation()
    {
        var client = new ScriptedLlmClient();
        client.EnqueueToolCall("nonexistent", "{}");
        client.EnqueueText("ok");
        var conversation = new List<ChatMessage>();

        await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            Context = NewContext(),
        });

        Assert.Contains(conversation,
            m => m.Role == ChatRole.Tool && m.Content.Contains("Error"));
    }

    [Fact]
    public async Task Reasoning_ChunksBecomeEventsAndPersistOnMessage()
    {
        var client = new ScriptedLlmClient();
        client.EnqueueReasoning("размышляю о задаче", "готово");
        var conversation = new List<ChatMessage>();

        var events = await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            Context = NewContext(),
        });

        Assert.Contains(events, e => e is ReasoningEvent { Text: "размышляю о задаче" });
        Assert.Contains(events, e => e is TokenEvent { Text: "готово" });

        var assistant = Assert.Single(conversation);
        Assert.Equal("размышляю о задаче", assistant.Reasoning);
        Assert.Equal("готово", assistant.Content);
    }

    [Fact]
    public async Task NoReasoning_MessageReasoningIsNull()
    {
        var client = new ScriptedLlmClient();
        client.EnqueueText("просто текст");
        var conversation = new List<ChatMessage>();

        await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            Context = NewContext(),
        });

        Assert.Null(Assert.Single(conversation).Reasoning);
    }

    [Fact]
    public void LoopGuard_RemovesDuplicatesKeepsFirst()
    {
        var calls = new List<ToolCall>
        {
            new() { Id = "1", Name = "echo", ArgumentsJson = "{\"a\":1}" },
            new() { Id = "2", Name = "echo", ArgumentsJson = "{\"a\":1}" },
            new() { Id = "3", Name = "echo", ArgumentsJson = "{\"a\":2}" },
        };

        var result = LoopGuard.RemoveDuplicates(calls);

        Assert.Equal(2, result.Count);
        Assert.Equal("1", result[0].Id);
        Assert.Equal("3", result[1].Id);
    }

    [Fact]
    public async Task SavePrompts_Off_NoSnapshot()
    {
        // Дефолт (QP-урок «промпт жжёт память»): снапшот не пишется.
        var client = new ScriptedLlmClient();
        client.EnqueueText("ok");
        var conversation = new List<ChatMessage>();

        await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            Context = NewContext(),
        });

        Assert.Null(Assert.Single(conversation).PromptSnapshot);
    }

    [Fact]
    public async Task SavePrompts_On_SnapshotPerIteration()
    {
        var client = new ScriptedLlmClient();
        client.EnqueueToolCall("echo", "{\"text\":\"hi\"}");
        client.EnqueueText("Готово.");
        var registry = new InMemoryToolRegistry();
        registry.Register(new EchoTool());
        var conversation = new List<ChatMessage>
        {
            new() { Id = 0, Role = ChatRole.System, Content = "Ты — агент." },
            new() { Id = 1, Role = ChatRole.User, Content = "Привет!" },
        };

        await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            ToolRegistry = registry,
            Tools = [new ToolDefinition { Name = "echo", Description = "Echo" }],
            Context = NewContext(),
            SavePrompts = true,
        });

        // разговор: system, user, assistant(tool_call), tool, assistant(текст)
        var firstAssistant = conversation[2];
        var secondAssistant = conversation[4];

        Assert.NotNull(firstAssistant.PromptSnapshot);
        Assert.Contains("=== system ===", firstAssistant.PromptSnapshot);
        Assert.Contains("Привет!", firstAssistant.PromptSnapshot);

        // Снапшот второй итерации включает ответ тулза первой.
        Assert.NotNull(secondAssistant.PromptSnapshot);
        Assert.Contains("=== tool (call_1) ===", secondAssistant.PromptSnapshot);
        Assert.Contains("echo:", secondAssistant.PromptSnapshot);
    }

    // Mid-turn инъекция убрана (DIRECTOR_PROTOCOL, волна 1): сообщение, пришедшее
    // во время хода, ждёт следующего — inbox сливается на входе хода (DrainInbox).
    // Маршрутизация очереди проверяется в AgentSupervisorTests.

    [Fact]
    public async Task AssistantMessage_CarriesUsageAndTimestamp()
    {
        // Волна 2 (QP-паттерн TokenInfo): расход генерации и время — на самом
        // assistant-сообщении, персистятся в history.jsonl.
        var client = new ScriptedLlmClient();
        client.EnqueueTextWithUsage(new LlmUsage(120, 34), "Привет!");
        var conversation = new List<ChatMessage>();

        await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            Context = NewContext(),
        });

        var assistant = Assert.Single(conversation);
        Assert.Equal(new LlmUsage(120, 34), assistant.Usage);
        Assert.NotNull(assistant.Timestamp);
    }

    [Fact]
    public async Task ToolResponse_CarriesTimestamp_NoUsage()
    {
        var client = new ScriptedLlmClient();
        client.EnqueueToolCall("echo", "{\"text\":\"hi\"}");
        client.EnqueueText("Готово.");
        var registry = new InMemoryToolRegistry();
        registry.Register(new EchoTool());
        var conversation = new List<ChatMessage>();

        await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            ToolRegistry = registry,
            Tools = [new ToolDefinition { Name = "echo", Description = "Echo" }],
            Context = NewContext(),
        });

        // assistant(tool_call) + tool(результат) + assistant(текст)
        Assert.Equal(3, conversation.Count);
        Assert.NotNull(conversation[0].Timestamp);
        Assert.NotNull(conversation[1].Timestamp);
        Assert.Null(conversation[1].Usage); // tool-ответ не генерировался
    }

    [Fact]
    public async Task AssistantMessage_StampsServerIdAndModel()
    {
        // CHAT_STYLE_EDGES (волна 2): пер-сообщенческая подпись «модель@слот» —
        // цикл пришивает слот и модель запроса к assistant-сообщению.
        var client = new ScriptedLlmClient();
        client.EnqueueText("Готово.");
        var conversation = new List<ChatMessage>();

        await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            Model = "qwen-test",
            ServerId = "slot-2",
            Context = NewContext(),
        });

        var assistant = Assert.Single(conversation);
        Assert.Equal("slot-2", assistant.ServerId);
        Assert.Equal("qwen-test", assistant.Model);
    }

    [Fact]
    public async Task AssistantMessage_DirectRun_NoServerId()
    {
        // Прямой запуск цикла (ServerId не задан) — подпись деградирует мягко.
        var client = new ScriptedLlmClient();
        client.EnqueueText("Готово.");
        var conversation = new List<ChatMessage>();

        await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            Context = NewContext(),
        });

        var assistant = Assert.Single(conversation);
        Assert.Null(assistant.ServerId);
        Assert.Null(assistant.Model);
    }

    [Fact]
    public async Task EmptyResponse_Rerolls_ThenReturnsText()
    {
        // DIRECTOR_PROTOCOL волна 4: пустой ответ (ни текста, ни тулзов) —
        // пустое assistant-сообщение в разговор НЕ добавляется, запрос
        // рероллится. После рерола модель даёт текст — ход завершился штатно.
        var client = new ScriptedLlmClient();
        client.EnqueueText("");        // 1-й: пусто → реролл
        client.EnqueueText("Готово."); // 2-й: текст
        var conversation = new List<ChatMessage>();

        var events = await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            Context = NewContext(),
        });

        Assert.Contains(events, e => e is AgentDoneEvent { FinalText: "Готово." });
        Assert.DoesNotContain(events, e => e is AgentErrorEvent);
        // В разговоре один assistant (текст), пустой не добавлен.
        var assistant = Assert.Single(conversation, m => m.Role == ChatRole.Assistant);
        Assert.Equal("Готово.", assistant.Content);
        // Два запроса к модели (пустой + текст).
        Assert.Equal(2, client.Requests.Count);
    }

    [Fact]
    public async Task EmptyResponse_Persists_ThenError()
    {
        // Волна 4: модель упорно возвращает пустой — после MaxEmptyRerolls
        // (default 2) рероллов ход завершается ошибкой (сломанная модель не
        // зациклит ход).
        var client = new ScriptedLlmClient();
        client.EnqueueText("");
        client.EnqueueText("");
        client.EnqueueText(""); // 3-й пустой — лимит исчерпан
        var conversation = new List<ChatMessage>();

        var events = await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            Context = NewContext(),
        });

        Assert.Contains(events, e => e is AgentErrorEvent);
        Assert.DoesNotContain(events, e => e is AgentDoneEvent);
        // Пустые assistant-сообщения в разговор не добавлены.
        Assert.DoesNotContain(conversation, m => m.Role == ChatRole.Assistant);
        // Три запроса (первичный + 2 рерола).
        Assert.Equal(3, client.Requests.Count);
    }

    private static ToolContext NewContext() => new() { AgentId = AgentId.New() };

    private sealed class EchoTool : ITool
    {
        public ToolDefinition Definition { get; } = new()
        {
            Name = "echo",
            Description = "Эхо аргументов",
            ParametersJsonSchema =
                "{\"type\":\"object\",\"properties\":{\"text\":{\"type\":\"string\"}}}",
        };

        public Task<string> ExecuteAsync(
            string argumentsJson,
            ToolContext context,
            CancellationToken cancellationToken = default)
            => Task.FromResult($"echo: {argumentsJson}");
    }

    private static async Task<List<AgentEvent>> CollectAsync(AgentLoopRequest request)
    {
        var events = new List<AgentEvent>();
        await foreach (var agentEvent in new AgentLoop().RunAsync(request))
        {
            events.Add(agentEvent);
        }

        return events;
    }
}