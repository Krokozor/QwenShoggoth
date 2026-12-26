using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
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
/// Волна 5 SCRIPT_BUNDLES: AgentRef (live-обёртка над AgentSession), AgentHistory
/// (снапшот разговора с arguments/timestamp), ListAgents/GetTodos фасада и гвард
/// явного parent-спавна (родитель — живая сессия не выше вызывающего по иерархии).
/// </summary>
public class AgentRefHistoryTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_ref_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly JsonFileStore _store;
    private readonly AgentSupervisor _supervisor;
    private readonly TodoService _todos;

    public AgentRefHistoryTests()
    {
        _store = new JsonFileStore(_root);
        var events = new FileEventLog(_store);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => new ScriptedLlmClient());
        _supervisor = new AgentSupervisor(new InMemoryToolRegistry(), events, slots);
        _todos = new TodoService(new FileAgentStore(_store), events);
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

    /// <summary>Сессия с заданным разговором — для прямых тестов AgentHistory.Capture.</summary>
    private static AgentSession Session(params ChatMessage[] messages) => new()
    {
        Agent = new Agent { Id = AgentId.New(), Name = "W1", ProfileId = "worker" },
        Profile = new AgentProfile
        {
            Id = "worker", Name = "Worker", SystemPrompt = "w", Role = AgentRole.Worker,
        },
        Conversation = [.. messages],
    };

    private static ChatMessage Assistant(params ToolCall[] calls) => new()
    {
        Role = ChatRole.Assistant,
        Content = "",
        ToolCalls = [.. calls],
    };

    private static ChatMessage ToolResult(string callId, string content) => new()
    {
        Role = ChatRole.Tool,
        Content = content,
        ToolCallId = callId,
    };

    // === AgentHistory.Capture ===

    [Fact]
    public void Capture_PairsToolCallsWithResults_ExposesArguments()
    {
        var session = Session(
            new ChatMessage { Role = ChatRole.System, Content = "sys" },
            Assistant(new ToolCall { Id = "c1", Name = "shell", ArgumentsJson = "{\"cmd\":\"ls\"}" }),
            ToolResult("c1", "file1"));

        var history = AgentHistory.Capture(session);

        // system пропускается; assistant + tool попадают в снапшот.
        Assert.Equal(2, history.Messages.Count);
        var toolRow = history.Messages.Single(m => m.Role == nameof(ChatRole.Tool));
        Assert.Equal("shell", toolRow.Tool);
        Assert.Equal("{\"cmd\":\"ls\"}", toolRow.Arguments);
        Assert.Equal("file1", toolRow.Content);
    }

    [Fact]
    public void Capture_MultipleCalls_PairsByPosition()
    {
        var session = Session(
            Assistant(
                new ToolCall { Id = "c1", Name = "shell", ArgumentsJson = "{}" },
                new ToolCall { Id = "c2", Name = "read_file", ArgumentsJson = "{}" }),
            ToolResult("c1", "r1"),
            ToolResult("c2", "r2"));

        var history = AgentHistory.Capture(session);
        var tools = history.Messages.Where(m => m.Role == nameof(ChatRole.Tool)).ToList();

        Assert.Equal(2, tools.Count);
        Assert.Equal("shell", tools[0].Tool);
        Assert.Equal("read_file", tools[1].Tool);
    }

    [Fact]
    public void Capture_MismatchedToolCallId_LeavesToolNull()
    {
        // Битая история: id результата не совпадает ни с одним вызовом — лучше
        // null, чем приписать результат не тому вызову.
        var session = Session(
            Assistant(new ToolCall { Id = "c1", Name = "shell" }),
            ToolResult("c99", "r1"));

        var history = AgentHistory.Capture(session);
        var toolRow = history.Messages.Single(m => m.Role == nameof(ChatRole.Tool));

        Assert.Null(toolRow.Tool);
        Assert.Null(toolRow.Arguments);
    }

    [Fact]
    public void Capture_NullToolCallId_TrustsPosition()
    {
        // Старая история без ToolCallId — верим позиции.
        var session = Session(
            Assistant(new ToolCall { Id = "c1", Name = "shell", ArgumentsJson = "{\"a\":1}" }),
            new ChatMessage { Role = ChatRole.Tool, Content = "r1", ToolCallId = null });

        var history = AgentHistory.Capture(session);
        var toolRow = history.Messages.Single(m => m.Role == nameof(ChatRole.Tool));

        Assert.Equal("shell", toolRow.Tool);
        Assert.Equal("{\"a\":1}", toolRow.Arguments);
    }

    [Fact]
    public void Capture_SnapshotIsIsolated_FromLaterMutation()
    {
        var session = Session(new ChatMessage { Role = ChatRole.User, Content = "hi" });
        var history = AgentHistory.Capture(session);

        session.Conversation.Add(new ChatMessage { Role = ChatRole.User, Content = "late" });

        Assert.Single(history.Messages); // снапшот не меняется после захвата
    }

    [Fact]
    public void Capture_HasEarlierMessages_FollowsCompactionCount()
    {
        var session = Session(new ChatMessage { Role = ChatRole.User, Content = "hi" });
        Assert.False(AgentHistory.Capture(session).HasEarlierMessages);

        session.CompactionCount = 1;
        Assert.True(AgentHistory.Capture(session).HasEarlierMessages);
    }

    [Fact]
    public void Capture_ExposesTimestampDurationTokens()
    {
        var stamp = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        var session = Session(new ChatMessage
        {
            Role = ChatRole.Assistant,
            Content = "thought",
            Timestamp = stamp,
            DurationMs = 1500,
            Usage = new LlmUsage(PromptTokens: 100, CompletionTokens: 50),
        });

        var row = Assert.Single(AgentHistory.Capture(session).Messages);
        Assert.Equal(stamp, row.Timestamp);
        Assert.Equal(1500, row.DurationMs);
        Assert.Equal(100, row.PromptTokens);
        Assert.Equal(50, row.CompletionTokens);
    }

    [Fact]
    public void Statistics_CountsMessagesAndTools()
    {
        var session = Session(
            Assistant(new ToolCall { Id = "c1", Name = "shell" }),
            ToolResult("c1", "r1"),
            Assistant(new ToolCall { Id = "c2", Name = "shell" }),
            ToolResult("c2", "r2"),
            new ChatMessage { Role = ChatRole.User, Content = "q" });

        var stats = AgentHistory.Capture(session).Statistics();

        Assert.Contains("messages=5", stats);
        Assert.Contains("toolResults=2", stats);
        Assert.Contains("shell=2", stats);
    }

    [Fact]
    public void Search_IsCaseInsensitive_OverContent()
    {
        var session = Session(
            new ChatMessage { Role = ChatRole.User, Content = "Exit Code: 7" },
            new ChatMessage { Role = ChatRole.User, Content = "ok" });

        var history = AgentHistory.Capture(session);
        Assert.Single(history.Search("exit code"));
        Assert.Empty(history.Search("nope"));
    }

    [Fact]
    public void Read_ReturnsContentById()
    {
        var session = Session(
            new ChatMessage { Id = 10, Role = ChatRole.User, Content = "ten" },
            new ChatMessage { Id = 11, Role = ChatRole.User, Content = "eleven" });

        var history = AgentHistory.Capture(session);
        Assert.Equal("ten", history.Read(10));
        Assert.Null(history.Read(999));
    }

    // === AgentRef через фасад ===

    [Fact]
    public async Task Get_ReturnsAgentRef_WithLiveIdentity()
    {
        var caller = Caller("director");
        var facade = Facade(caller);
        var handle = await facade.Spawn(new SpawnSpec { ProfileId = "worker", Name = "W1" });

        var agent = facade.Get(handle);

        Assert.NotNull(agent);
        Assert.Equal(handle.Id, agent!.Id);
        Assert.Equal("W1", agent.Name);
        Assert.Equal("Worker", agent.Role);
        Assert.False(agent.Persistent);
        Assert.False(agent.IsRunning); // только что заспавнен, ход не идёт
        Assert.Equal("W1", agent.Info().Name);
    }

    [Fact]
    public void ListAgents_ReturnsAllRefsSortedByName()
    {
        var caller = Caller("director");
        var facade = Facade(caller);
        _supervisor.Spawn("worker", "B");
        _supervisor.Spawn("worker", "A");

        var names = facade.ListAgents().Select(a => a.Name).ToList();

        Assert.Contains("A", names);
        Assert.Contains("B", names);
        Assert.Equal(names.OrderBy(n => n, StringComparer.Ordinal), names);
    }

    [Fact]
    public void AgentRef_Boss_And_Subordinates_TraverseTree()
    {
        var directorId = _supervisor.Spawn("director", "D");
        var managerId = _supervisor.Spawn("manager", "M", spawnedBy: directorId);
        var workerId = _supervisor.Spawn("worker", "W", spawnedBy: managerId);

        var facade = Facade(new AgentHandle(directorId));
        var manager = facade.Get(managerId)!;
        var worker = facade.Get(workerId)!;

        Assert.Equal(directorId, manager.Boss!.Id);
        Assert.Equal(managerId, worker.Boss!.Id);
        Assert.Null(facade.Get(directorId)!.Boss); // корень

        var directorSubs = facade.Get(directorId)!.Subordinates;
        Assert.Contains(directorSubs, s => s.Id == managerId);
        var managerSubs = manager.Subordinates;
        Assert.Contains(managerSubs, s => s.Id == workerId);
    }

    [Fact]
    public void AgentRef_Send_ReachesInbox()
    {
        var directorId = _supervisor.Spawn("director", "D");
        var workerId = _supervisor.Spawn("worker", "W");
        var facade = Facade(new AgentHandle(directorId));

        facade.Get(workerId)!.Send("hello");

        var session = _supervisor.GetSession(workerId);
        Assert.Contains(session.Inbox, m => m.Text == "hello");
    }

    [Fact]
    public void AgentRef_Todos_And_SetTodo_RoundTrip()
    {
        var directorId = _supervisor.Spawn("director", "D");
        var workerId = _supervisor.Spawn("worker", "W");
        var facade = Facade(new AgentHandle(directorId));
        var worker = facade.Get(workerId)!;

        Assert.Empty(worker.Todos());
        worker.SetTodo(["план", "отчёт"]);
        Assert.Equal(["план", "отчёт"], worker.Todos());
    }

    [Fact]
    public void AgentRef_Spawn_CreatesChildUnderThatAgent()
    {
        var directorId = _supervisor.Spawn("director", "D");
        var managerId = _supervisor.Spawn("manager", "M");
        var facade = Facade(new AgentHandle(directorId));
        var manager = facade.Get(managerId)!;

        // Директор делегирует: менеджер — родитель нового воркера.
        var child = manager.Spawn(new SpawnSpec { ProfileId = "worker", Name = "W" });

        Assert.Equal("W", child.Name);
        Assert.Equal("Worker", child.Role);
        Assert.Equal(managerId, _supervisor.GetSession(child.Id).Agent.SpawnedBy);
        Assert.Contains(manager.Subordinates, s => s.Id == child.Id);
    }

    [Fact]
    public void GetTodos_ReadsViaFacade()
    {
        var directorId = _supervisor.Spawn("director", "D");
        var workerId = _supervisor.Spawn("worker", "W");
        var facade = Facade(new AgentHandle(directorId));
        facade.SetTodo(workerId, ["a", "b"]);

        Assert.Equal(["a", "b"], facade.GetTodos(workerId));
    }

    [Fact]
    public void AgentRef_History_CapturesConversation()
    {
        var directorId = _supervisor.Spawn("director", "D");
        var workerId = _supervisor.Spawn("worker", "W");
        var session = _supervisor.GetSession(workerId);
        session.Conversation.Add(Assistant(new ToolCall { Id = "c1", Name = "shell" }));
        session.Conversation.Add(ToolResult("c1", "done"));

        var history = Facade(new AgentHandle(directorId)).Get(workerId)!.History();

        Assert.Equal(2, history.Messages.Count);
        Assert.Equal("shell", history.Messages.Single(m => m.Tool is not null).Tool);
    }

    [Fact]
    public void AgentRef_History_RecordsAttentionLink()
    {
        var directorId = _supervisor.Spawn("director", "D");
        var workerId = _supervisor.Spawn("worker", "W");
        var facade = Facade(new AgentHandle(directorId));

        facade.Get(workerId)!.History();

        // Чтение чужой истории — таргетированное событие: на графе /workspace
        // появляется ребро «читатель → прочитанный» (паритет с V1 read_agent,
        // CHAT_STYLE_EDGES волна 4).
        Assert.Contains(
            _supervisor.Links.List(),
            l => l.FromAgentId == directorId.Value && l.ToAgentId == workerId.Value);
    }

    // === Гвард явного parent-спавна ===

    [Fact]
    public async Task Spawn_DirectorDelegatesToManager_Allowed()
    {
        var directorId = _supervisor.Spawn("director", "D");
        var managerId = _supervisor.Spawn("manager", "M");
        var facade = Facade(new AgentHandle(directorId));

        // Директор указывает родителем менеджера — легальная делегация.
        var handle = await facade.Spawn(
            new SpawnSpec { ProfileId = "worker", Name = "W" }, parent: managerId);

        var session = _supervisor.GetSession(handle.Id);
        Assert.Equal(managerId, session.Agent.SpawnedBy);
    }

    [Fact]
    public async Task Spawn_DeadParent_Throws()
    {
        var directorId = _supervisor.Spawn("director", "D");
        var facade = Facade(new AgentHandle(directorId));

        // Мёртвый/фиктивный родитель — гвард иерархии молча бы пропустил;
        // явный parent требует живой сессии.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => facade.Spawn(new SpawnSpec { ProfileId = "worker" }, parent: AgentId.New()));
    }

    [Fact]
    public async Task Spawn_ParentAboveCaller_Throws()
    {
        var directorId = _supervisor.Spawn("director", "D");
        var managerId = _supervisor.Spawn("manager", "M");
        var facade = Facade(new AgentHandle(managerId));

        // Менеджер не может назвать родителем директора (иначе спавнит менеджера).
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => facade.Spawn(new SpawnSpec { ProfileId = "manager" }, parent: directorId));
    }

    [Fact]
    public async Task Spawn_NoParent_FallsBackToCaller()
    {
        var directorId = _supervisor.Spawn("director", "D");
        var facade = Facade(new AgentHandle(directorId));

        var handle = await facade.Spawn(new SpawnSpec { ProfileId = "worker", Name = "W" });
        Assert.Equal(directorId, _supervisor.GetSession(handle.Id).Agent.SpawnedBy);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* temp может быть занят — не роняем прогон */ }
    }
}
