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