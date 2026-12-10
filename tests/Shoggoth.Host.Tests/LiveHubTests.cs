using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Todo;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Host.Tests;

/// <summary>
/// Живой статус тулза в буфере хода (волна 2, паттерн QP
/// TurnViewViewModel.OnToolStarted): ToolCallStarted выставляет CurrentTool,
/// ToolCallFinished/конец хода — снимают. SafeEvents.Invoke синхронен, поэтому
/// к моменту исполнения тулзы статус уже виден (порядок гарантирован).
/// </summary>
public class LiveHubTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_hub_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly InMemoryToolRegistry _tools = new();
    private readonly ScriptedLlmClient _llm = new();
    private readonly AgentSupervisor _supervisor;
    private readonly TodoService _todos;
    private readonly LiveHub _hub;

    public LiveHubTests()
    {
        var store = new JsonFileStore(_root);
        var events = new FileEventLog(store);
        var kanban = new KanbanService(new JsonTaskBoard(store), events);
        _todos = new TodoService(new FileAgentStore(store), events);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => _llm);
        _supervisor = new AgentSupervisor(_tools, events, kanban, slots);
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
        _hub = new LiveHub(_supervisor, kanban, _todos);
    }

    [Fact]
    public async Task CurrentTool_VisibleDuringExecution_ClearedAfterTurn()
    {
        var id = _supervisor.Spawn("worker", "Worker-1");
        var probe = new ProbeTool(() => _hub.GetCurrentTool(id));
        _tools.Register(probe);
        _llm.EnqueueToolCall("probe", "{}");
        _llm.EnqueueText("готово");

        await _supervisor.RunTurnAsync(id);

        // Во время исполнения тулза живой статус виден…
        Assert.Equal("probe", probe.SeenDuringExecution?.Name);
        // …после завершения хода снят (Finished + очистка буфера хода).
        Assert.Null(_hub.GetCurrentTool(id));
    }

    [Fact]
    public async Task ToolOutput_AccumulatesDuringExecution_ClearedAfterTurn()
    {
        // Живая консоль (TOOL_VISIBILITY волна 3): чанки ReportOutput копятся
        // в живом выводе тулза; после завершения хода статус снят (результат
        // уехал в историю разговора).
        var id = _supervisor.Spawn("worker", "Worker-4");
        var probe = new StreamingProbeTool(() => _hub.GetCurrentTool(id));
        _tools.Register(probe);
        _llm.EnqueueToolCall("streaming-probe", "{}");
        _llm.EnqueueText("готово");

        await _supervisor.RunTurnAsync(id);

        Assert.Equal("строка1\nстрока2", probe.SeenDuringExecution?.Output);
        Assert.NotNull(probe.SeenDuringExecution?.StartedAt);
        Assert.Null(_hub.GetCurrentTool(id));
    }

    [Fact]
    public async Task ToolOutput_NotInRecentEvents()
    {
        // Кольцо событий (50) не должно забиваться чанками живого вывода —
        // болтливый shell-вызов вытеснил бы осмысленные события.
        var id = _supervisor.Spawn("worker", "Worker-5");
        _tools.Register(new StreamingProbeTool(() => _hub.GetCurrentTool(id)));
        _llm.EnqueueToolCall("streaming-probe", "{}");
        _llm.EnqueueText("готово");

        await _supervisor.RunTurnAsync(id);

        var recent = _hub.RecentEvents(id);
        Assert.DoesNotContain(recent, e => e is ToolOutputEvent);
        // Сам вызов в ленте виден: Started/Finished на месте.
        Assert.Contains(recent, e => e is ToolCallStartedEvent);
        Assert.Contains(recent, e => e is ToolCallFinishedEvent);
    }

    [Fact]
    public void GetCurrentTool_UnknownAgent_Null()
    {
        Assert.Null(_hub.GetCurrentTool(new AgentId("no-such-agent")));
    }

    [Fact]
    public void GetCurrentTool_BeforeAnyTurn_Null()
    {
        var id = _supervisor.Spawn("worker", "Worker-2");
        Assert.Null(_hub.GetCurrentTool(id));
    }

    [Fact]
    public void TodoChanged_RaisesHubChanged()
    {
        // AGENT_TODO.md: правка плана (тулза/человек) → Changed хаба →
        // страницы перерисовываются (паттерн KanbanService.Changed).
        var id = _supervisor.Spawn("worker", "Worker-3");
        var raised = 0;
        _hub.Changed += () => raised++;

        Assert.True(_todos.Add(id, "цель один"));
        Assert.True(raised > 0);
    }

    public void Dispose()
    {
        _hub.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    /// <summary>Тулза-зонд: читает живой статус хабов в момент исполнения.</summary>
    private sealed class ProbeTool : ITool
    {
        private readonly Func<LiveTool?> _readCurrentTool;

        public ProbeTool(Func<LiveTool?> readCurrentTool) => _readCurrentTool = readCurrentTool;

        public LiveTool? SeenDuringExecution { get; private set; }

        public ToolDefinition Definition { get; } = new()
        {
            Name = "probe",
            Description = "Зонд состояния во время исполнения",
        };

        public Task<string> ExecuteAsync(
            string argumentsJson,
            ToolContext context,
            CancellationToken cancellationToken = default)
        {
            SeenDuringExecution = _readCurrentTool();
            return Task.FromResult("ok");
        }
    }

    /// <summary>
    /// Тулза-зонд живого вывода (TOOL_VISIBILITY волна 3): стримит чанки
    /// через ReportOutput и читает состояние хаба в момент исполнения.
    /// SafeEvents.Invoke синхронен — чанки гарантированно в буфере к моменту
    /// чтения статуса.
    /// </summary>
    private sealed class StreamingProbeTool : ITool
    {
        private readonly Func<LiveTool?> _readCurrentTool;

        public StreamingProbeTool(Func<LiveTool?> readCurrentTool) => _readCurrentTool = readCurrentTool;

        public LiveTool? SeenDuringExecution { get; private set; }

        public ToolDefinition Definition { get; } = new()
        {
            Name = "streaming-probe",
            Description = "Зонд живого вывода тулза",
        };

        public Task<string> ExecuteAsync(
            string argumentsJson,
            ToolContext context,
            CancellationToken cancellationToken = default)
        {
            context.ReportOutput?.Invoke("строка1\n");
            context.ReportOutput?.Invoke("строка2");
            SeenDuringExecution = _readCurrentTool();
            return Task.FromResult("ok");
        }
    }
}
