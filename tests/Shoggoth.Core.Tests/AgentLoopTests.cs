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
        client.EnqueueToolCall(TerminalTools.ReportDone, "{\"result\":\"all done\"}");
        var conversation = new List<ChatMessage>();

        var events = await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            ToolRegistry = new InMemoryToolRegistry(),
            Context = NewContext(),
        });

        Assert.Contains(events, e => e is TerminalToolCalledEvent { Name: TerminalTools.ReportDone });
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
        client.EnqueueToolCall(TerminalTools.ReportDone, "{\"result\":\"all done\"}");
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
                DeniedTools = [TerminalTools.ReportDone],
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

    [Fact]
    public async Task QueuedMessageProvider_InjectedBetweenIterations()
    {
        // «Отправить при следующей возможности» (QP-паттерн): провайдер вызывается
        // на границе итераций (iteration > 0), сам добавляет сообщение в разговор;
        // следующий запрос модели его видит.
        var client = new ScriptedLlmClient();
        client.EnqueueToolCall("echo", "{\"text\":\"hi\"}");
        client.EnqueueText("Принял и продолжил.");
        var registry = new InMemoryToolRegistry();
        registry.Register(new EchoTool());
        var conversation = new List<ChatMessage>
        {
            new() { Id = 0, Role = ChatRole.System, Content = "Ты — агент." },
        };

        var providerCalls = 0;
        ChatMessage? QueuedProvider()
        {
            providerCalls++;
            var message = new ChatMessage
            {
                Id = 99,
                Role = ChatRole.User,
                Content = "[сообщение от human] mid-turn",
            };
            conversation.Add(message);
            return message;
        }

        await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            ToolRegistry = registry,
            Tools = [new ToolDefinition { Name = "echo", Description = "Echo" }],
            Context = NewContext(),
            QueuedMessageProvider = QueuedProvider,
        });

        // Вызов ровно один: итерация 1 (итерация 0 — исключение: ход только начался).
        Assert.Equal(1, providerCalls);

        // Второй запрос модели увидел внедрённое сообщение.
        Assert.Contains(client.Requests[1].Messages,
            m => m.Content == "[сообщение от human] mid-turn");

        // разговор: system, assistant(tool), tool, user(mid-turn), assistant(текст)
        Assert.Equal(5, conversation.Count);
        Assert.Equal(ChatRole.User, conversation[3].Role);
        Assert.Equal("Принял и продолжил.", conversation[4].Content);
    }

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