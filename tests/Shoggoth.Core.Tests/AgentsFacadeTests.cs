using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Events;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Scripts;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Todo;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Фасад agents (SCRIPT_BUNDLES волна 1): V2-поверхность паритетна V1-тулзам —
/// tool-политика профиля вызывающего + доменные guardrails (иерархия ролей,
/// лока нод). Матрица «кто что может» — механически, не в промпте.
/// </summary>
public class AgentsFacadeTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_scripts_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly JsonFileStore _store;
    private readonly FileEventLog _events;
    private readonly KanbanService _kanban;
    private readonly InMemoryToolRegistry _tools = new();
    private readonly ScriptedLlmClient _llm = new();
    private readonly AgentSupervisor _supervisor;
    private readonly TodoService _todos;

    public AgentsFacadeTests()
    {
        _store = new JsonFileStore(_root);
        _events = new FileEventLog(_store);
        _kanban = new KanbanService(new JsonTaskBoard(_store), _events);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => _llm);
        _supervisor = new AgentSupervisor(_tools, _events, _kanban, slots);
        _todos = new TodoService(new FileAgentStore(_store), _events);
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker", Name = "Worker", SystemPrompt = "w", Role = AgentRole.Worker,
        });
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "director", Name = "Director", SystemPrompt = "d", Role = AgentRole.Director,
        });
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "manager", Name = "Manager", SystemPrompt = "m", Role = AgentRole.Manager,
        });
    }

    private AgentHandle Caller(string profileId) =>
        new(_supervisor.Spawn(profileId, profileId + "-caller"));

    private AgentsFacade Facade(AgentHandle caller) =>
        new(_supervisor, _todos, caller.Id);

    [Fact]
    public async Task Spawn_DirectorCaller_CreatesWorker()
    {
        var caller = Caller("director");
        var handle = await Facade(caller).Spawn(new SpawnSpec { ProfileId = "worker", Name = "W1" });

        var session = _supervisor.Sessions.First(s => s.Agent.Id == handle.Id);
        Assert.Equal("W1", session.Agent.Name);
        Assert.Equal(caller.Id, session.Agent.SpawnedBy);
    }

    [Fact]
    public async Task Spawn_ManagerCaller_CreatesWorker()
    {
        var caller = Caller("manager");
        var handle = await Facade(caller).Spawn(new SpawnSpec { ProfileId = "worker" });
        Assert.True(_supervisor.IsAgentAlive(handle.Id));
    }

    [Fact]
    public async Task Spawn_WorkerCaller_DeniedByHierarchy()
    {
        var caller = Caller("worker");
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Facade(caller).Spawn(new SpawnSpec { ProfileId = "worker" }));
    }

    [Fact]
    public async Task Spawn_DeniedByToolPolicy_ParityWithV1()
    {
        // Паритет с V1: DeniedTools профиля блокируют V2-поверхность так же,
        // как блокируют тулзу spawn_agent.
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "dir2", Name = "Dir2", SystemPrompt = "d", Role = AgentRole.Director,
            DeniedTools = [ToolNames.SpawnAgent],
        });
        var caller = new AgentHandle(_supervisor.Spawn("dir2", "dir2-caller"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Facade(caller).Spawn(new SpawnSpec { ProfileId = "worker" }));
    }

    [Fact]
    public void SetTodo_Self_Allowed()
    {
        var caller = Caller("worker");
        Facade(caller).SetTodo(caller, ["херачим", "ещё херачим"]);

        var list = _todos.Get(caller.Id);
        Assert.NotNull(list);
        Assert.Equal(2, list!.Items.Count);
    }

    [Fact]
    public void SetTodo_Other_WorkerDenied()
    {
        var caller = Caller("worker");
        var other = Caller("worker");

        Assert.Throws<InvalidOperationException>(() => Facade(caller).SetTodo(other, ["x"]));
    }

    [Fact]
    public void SetTodo_Other_DirectorAllowed()
    {
        var caller = Caller("director");
        var other = Caller("worker");

        Facade(caller).SetTodo(other, ["план от директора"]);
        Assert.NotNull(_todos.Get(other.Id));
    }

    [Fact]
    public async Task Kill_Locked_Denied_ParityWithTool()
    {
        var caller = Caller("director");
        var target = Caller("worker");
        _supervisor.Sessions.First(s => s.Agent.Id == target.Id).Agent.Locked = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => Facade(caller).Kill(target));
    }

    [Fact]
    public async Task ListAndGet_SnapshotAgents()
    {
        var caller = Caller("director");
        var handle = await Facade(caller).Spawn(new SpawnSpec { ProfileId = "worker", Name = "W1" });

        var facade = Facade(caller);
        Assert.Contains(facade.List(), info => info.Id == handle.Id && info.Name == "W1");
        Assert.Equal("Worker", facade.Get(handle)!.Role);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // temp-каталог может быть занят антивирусом — не роняем тест-прогон
        }
    }
}