using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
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
    private readonly LiveHub _hub;

    public LiveHubTests()
    {
        var store = new JsonFileStore(_root);
        var events = new FileEventLog(store);
        var kanban = new KanbanService(new JsonTaskBoard(store), events);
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
        _hub = new LiveHub(_supervisor, kanban);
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
        Assert.Equal("probe", probe.SeenDuringExecution);
        // …после завершения хода снят (Finished + очистка буфера хода).
        Assert.Null(_hub.GetCurrentTool(id));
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
        private readonly Func<string?> _readCurrentTool;

        public ProbeTool(Func<string?> readCurrentTool) => _readCurrentTool = readCurrentTool;

        public string? SeenDuringExecution { get; private set; }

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
}
