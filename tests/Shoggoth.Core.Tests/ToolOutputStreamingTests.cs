using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Живая консоль и длительность тулз (TOOL_VISIBILITY волна 3):
/// ToolOutputSink получает чанки с callId; DurationMs пишется в tool-сообщение
/// и в ToolCallFinishedEvent; персистится в history.jsonl (старая история
/// без поля → null).
/// </summary>
public class ToolOutputStreamingTests
{
    [Fact]
    public async Task ToolOutput_SinkReceivesChunks_WithCallId()
    {
        var client = new ScriptedLlmClient();
        client.EnqueueToolCall("stream", "{}", id: "call_42");
        client.EnqueueText("done");
        var registry = new InMemoryToolRegistry();
        registry.Register(new StreamingProbeTool());
        var conversation = new List<ChatMessage>();
        var chunks = new List<(string CallId, string Chunk)>();

        await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            ToolRegistry = registry,
            Tools = [new ToolDefinition { Name = "stream", Description = "Зонд" }],
            Context = new ToolContext { AgentId = AgentId.New() },
            ToolOutputSink = (callId, chunk) => chunks.Add((callId, chunk)),
        });

        // Чанки дошли до sink'а с callId ЭТОГО вызова (привязка в AgentLoop).
        Assert.Equal(2, chunks.Count);
        Assert.All(chunks, c => Assert.Equal("call_42", c.CallId));
        Assert.Equal("строка1\nстрока2", string.Concat(chunks.Select(c => c.Chunk)));
    }

    [Fact]
    public async Task ToolOutput_NoSink_ReportOutputNotBound()
    {
        // Sink не задан (тесты/прямой запуск цикла) → ReportOutput не
        // привязан: тулз не стримит, но и не падает.
        var client = new ScriptedLlmClient();
        client.EnqueueToolCall("stream", "{}");
        client.EnqueueText("done");
        var registry = new InMemoryToolRegistry();
        var probe = new StreamingProbeTool();
        registry.Register(probe);
        var conversation = new List<ChatMessage>();

        var events = await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            ToolRegistry = registry,
            Tools = [new ToolDefinition { Name = "stream", Description = "Зонд" }],
            Context = new ToolContext { AgentId = AgentId.New() },
        });

        Assert.Contains(events, e => e is AgentDoneEvent);
        Assert.False(probe.HadReportOutput);
    }

    [Fact]
    public async Task Duration_Measured_ToolMessageAndFinishedEvent()
    {
        var client = new ScriptedLlmClient();
        client.EnqueueToolCall("slow", "{}");
        client.EnqueueText("done");
        var registry = new InMemoryToolRegistry();
        registry.Register(new DelayTool(TimeSpan.FromMilliseconds(60)));
        var conversation = new List<ChatMessage>();

        var events = await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            ToolRegistry = registry,
            Tools = [new ToolDefinition { Name = "slow", Description = "Медленная" }],
            Context = new ToolContext { AgentId = AgentId.New() },
        });

        var finished = Assert.Single(events.OfType<ToolCallFinishedEvent>());
        Assert.NotNull(finished.DurationMs);
        // Задержка 60 мс — нижняя граница с запасом (машина может грузиться).
        Assert.True(finished.DurationMs >= 30, $"ожидалось >= 30 мс, получено {finished.DurationMs}");

        // Длительность — в tool-сообщении (персистится в историю).
        var toolMessage = Assert.Single(conversation, m => m.Role == ChatRole.Tool);
        Assert.Equal(finished.DurationMs, toolMessage.DurationMs);
    }

    [Fact]
    public async Task Duration_Null_ForRoutedPlaceholder()
    {
        // Терминальная тулза не исполняется — плейсхолдер «(call routed: …)»
        // без длительности.
        var client = new ScriptedLlmClient();
        client.EnqueueToolCall(TerminalTools.SendMessage, "{\"to\":\"x\",\"text\":\"y\"}");
        var conversation = new List<ChatMessage>();

        await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            Context = new ToolContext { AgentId = AgentId.New() },
        });

        var toolMessage = Assert.Single(conversation, m => m.Role == ChatRole.Tool);
        Assert.Contains("routed", toolMessage.Content);
        Assert.Null(toolMessage.DurationMs);
    }

    [Fact]
    public void DurationMs_HistoryRoundTrip()
    {
        var root = Path.Combine(Path.GetTempPath(), "shoggoth_dur_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var store = new FileAgentStore(new JsonFileStore(root));
            var messages = new List<ChatMessage>
            {
                new()
                {
                    Id = 1,
                    Role = ChatRole.Assistant,
                    Content = "",
                    ToolCalls = [new ToolCall { Id = "c1", Name = "shell", ArgumentsJson = "{}" }],
                },
                new() { Id = 2, Role = ChatRole.Tool, ToolCallId = "c1", Content = "exit code: 0", DurationMs = 1234 },
                new() { Id = 3, Role = ChatRole.Tool, ToolCallId = "c2", Content = "(отменено)" },
            };

            store.SaveHistory("agent-1", messages);
            var loaded = store.LoadHistory("agent-1");

            Assert.Equal(3, loaded.Count);
            Assert.Equal(1234, loaded[1].DurationMs);
            Assert.Null(loaded[2].DurationMs);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    [Fact]
    public void DurationMs_OldHistoryWithoutField_ReadsAsNull()
    {
        // Старый history.jsonl (поля не было): читается как null, не ломается.
        var root = Path.Combine(Path.GetTempPath(), "shoggoth_dur_old_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "agents", "agent-1"));
            File.WriteAllText(
                Path.Combine(root, "agents", "agent-1", "history.jsonl"),
                """{"Id":1,"Role":"tool","ToolCallId":"c1","Content":"exit code: 0"}""" + "\n");

            var loaded = new FileAgentStore(new JsonFileStore(root)).LoadHistory("agent-1");

            var message = Assert.Single(loaded);
            Assert.Null(message.DurationMs);
            Assert.Equal("exit code: 0", message.Content);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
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

    /// <summary>Стримит два чанка через ReportOutput; фиксирует, был ли колбэк привязан.</summary>
    private sealed class StreamingProbeTool : ITool
    {
        public bool HadReportOutput { get; private set; }

        public ToolDefinition Definition { get; } = new()
        {
            Name = "stream",
            Description = "Зонд живого вывода",
        };

        public Task<string> ExecuteAsync(
            string argumentsJson,
            ToolContext context,
            CancellationToken cancellationToken = default)
        {
            HadReportOutput = context.ReportOutput is not null;
            context.ReportOutput?.Invoke("строка1\n");
            context.ReportOutput?.Invoke("строка2");
            return Task.FromResult("ok");
        }
    }

    /// <summary>Тулза с задержкой исполнения (замер длительности).</summary>
    private sealed class DelayTool : ITool
    {
        private readonly TimeSpan _delay;

        public DelayTool(TimeSpan delay) => _delay = delay;

        public ToolDefinition Definition { get; } = new()
        {
            Name = "slow",
            Description = "Медленная тулза",
        };

        public async Task<string> ExecuteAsync(
            string argumentsJson,
            ToolContext context,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(_delay, cancellationToken);
            return "ok";
        }
    }
}