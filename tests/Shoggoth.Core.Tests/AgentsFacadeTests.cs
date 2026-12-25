using Shoggoth.Core.Agents;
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
    private readonly InMemoryToolRegistry _tools = new();
    private readonly ScriptedLlmClient _llm = new();
    private readonly AgentSupervisor _supervisor;
    private readonly TodoService _todos;

    public AgentsFacadeTests()
    {
        _store = new JsonFileStore(_root);
        _events = new FileEventLog(_store);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => _llm);
        _supervisor = new AgentSupervisor(_tools, _events, slots);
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
    public async Task Find_By_Id_And_Name_CaseInsensitive()
    {
        var caller = Caller("director");
        var facade = Facade(caller);
        var handle = await facade.Spawn(new SpawnSpec { ProfileId = "worker", Name = "W1" });

        Assert.Equal(handle.Id, facade.Find(handle.Id.Value)!.Id);
        Assert.Equal(handle.Id, facade.Find("w1")!.Id);
        Assert.Null(facade.Find("nobody"));
    }

    [Fact]
    public async Task SetTodo_ByStringId_DirectorAllowed_ParityWithHandle()
    {
        var caller = Caller("director");
        var other = Caller("worker");
        var facade = Facade(caller);

        facade.SetTodo(other.Id.Value, ["план по id"]);
        Assert.Equal("план по id", _todos.Get(other.Id)!.Items[0].Content);

        // имя (профиль worker спавнится как «worker-caller») — та же семантика, что у V1 send_agent
        facade.SetTodo("WORKER-CALLER", ["план по имени"]);
        Assert.Equal("план по имени", _todos.Get(other.Id)!.Items[0].Content);
    }

    [Fact]
    public void Send_ByStringId_ReachesInbox()
    {
        var caller = Caller("director");
        var target = Caller("worker");

        Facade(caller).Send(target.Id.Value, "hello");

        var session = _supervisor.Sessions.First(s => s.Agent.Id == target.Id);
        Assert.Contains(session.Inbox, m => m.Text == "hello");
    }

    [Fact]
    public async Task Get_ByStringId_ReturnsInfo_AndNullWhenNotFound()
    {
        var caller = Caller("director");
        var facade = Facade(caller);
        var handle = await facade.Spawn(new SpawnSpec { ProfileId = "worker", Name = "W1" });

        Assert.Equal("W1", facade.Get(handle.Id.Value)!.Name);
        Assert.Null(facade.Get("nobody"));
    }

    [Fact]
    public async Task Kill_ByStringId_Kills()
    {
        var caller = Caller("director");
        var target = Caller("worker");

        Assert.True(await Facade(caller).Kill(target.Id.Value));
        Assert.False(_supervisor.IsAgentAlive(target.Id));
    }

    [Fact]
    public void StringOverloads_NotFound_ThrowClearError()
    {
        var caller = Caller("director");
        var facade = Facade(caller);

        var ex = Assert.Throws<InvalidOperationException>(() => facade.Send("nobody", "hi"));
        Assert.Contains("nobody", ex.Message);
    }

    [Fact]
    public void AgentHandle_ImplicitConversion_FromAgentId()
    {
        AgentHandle handle = new AgentId("1d60c680");
        Assert.Equal("1d60c680", handle.Id.Value);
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