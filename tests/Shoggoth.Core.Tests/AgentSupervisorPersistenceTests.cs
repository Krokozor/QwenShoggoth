using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Compaction;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

public class AgentSupervisorPersistenceTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_persist_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly JsonFileStore _fileStore;
    private readonly FileAgentStore _agentStore;
    private readonly FileEventLog _events;
    private readonly KanbanService _kanban;
    private readonly InMemoryToolRegistry _tools = new();
    private readonly ScriptedLlmClient _llm = new();
    private readonly SlotManager _slots;

    public AgentSupervisorPersistenceTests()
    {
        _fileStore = new JsonFileStore(_root);
        _agentStore = new FileAgentStore(_fileStore);
        _events = new FileEventLog(_fileStore);
        _kanban = new KanbanService(new JsonTaskBoard(_fileStore), _events);
        _slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => _llm);
    }

    private AgentSupervisor CreateSupervisor(CompactionOptions? compaction = null)
    {
        var supervisor = new AgentSupervisor(
            _tools, _events, _kanban, _slots, _agentStore, compaction);
        supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
        return supervisor;
    }

    [Fact]
    public async Task Spawn_PersistsState()
    {
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "Worker-1");

        var record = _agentStore.LoadState(id.Value);
        Assert.NotNull(record);
        Assert.Equal("Worker-1", record!.Name);
        Assert.Equal("worker", record.ProfileId);
        Assert.Equal(AgentState.Idle, record.State);
    }

    [Fact]
    public async Task Turn_PersistsHistoryAndState()
    {
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "Worker-1");
        _llm.EnqueueText("Готово");

        await supervisor.RunTurnAsync(id);

        var history = _agentStore.LoadHistory(id.Value);
        Assert.True(history.Count >= 2); // system + assistant
        Assert.Equal(ChatRole.Assistant, history[^1].Role);

        var record = _agentStore.LoadState(id.Value);
        Assert.Equal(AgentState.Idle, record!.State);
        Assert.True(record.NextMessageId > 1);
    }

    [Fact]
    public async Task Send_PersistsInbox_TurnDrainsIt()
    {
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "Worker-1");
        supervisor.Send(id, "Сделай задачу");

        Assert.Single(_agentStore.LoadInbox(id.Value));

        _llm.EnqueueText("Готово");
        await supervisor.RunTurnAsync(id);

        Assert.Empty(_agentStore.LoadInbox(id.Value));
        var history = _agentStore.LoadHistory(id.Value);
        Assert.Contains(history,
            m => m.Role == ChatRole.User && m.Content.Contains("Сделай задачу"));
    }

    [Fact]
    public async Task RestoreSessions_RebuildsConversationAndState()
    {
        var supervisor = CreateSupervisor();
        var card = _kanban.Create("Задача");
        var id = supervisor.Spawn("worker", "Worker-1", taskId: card.Id);
        _llm.EnqueueToolCall(TerminalTools.ReportDone, "{\"result\":\"готово\"}");
        await supervisor.RunTurnAsync(id);

        // «рестарт»: новый супервайзер на том же сторе
        var restarted = CreateSupervisor();
        var restored = restarted.RestoreSessions();

        Assert.Equal(1, restored);
        var session = restarted.GetSession(id);
        Assert.Equal(card.Id, session.Agent.CurrentTaskId);
        Assert.Equal("готово", session.LastReport);
        Assert.True(session.Conversation.Count >= 2);
        Assert.Equal(AgentState.Idle, session.Agent.State);
    }

    [Fact]
    public async Task RestoreSessions_SkipsDead()
    {
        var supervisor = CreateSupervisor();
        var alive = supervisor.Spawn("worker", "Alive");
        var dead = supervisor.Spawn("worker", "Dead");
        await supervisor.Kill(dead);

        var restarted = CreateSupervisor();
        var restored = restarted.RestoreSessions();

        Assert.Equal(1, restored);
        Assert.NotNull(restarted.Sessions.FirstOrDefault(s => s.Agent.Id == alive));
        Assert.Null(restarted.Sessions.FirstOrDefault(s => s.Agent.Id == dead));
    }

    [Fact]
    public async Task RestoreSessions_RunningOrphan_BecomesIdle()
    {
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "Worker-1");

        // Имитация краша: руками пишем состояние Running.
        var record = _agentStore.LoadState(id.Value)!;
        record.State = AgentState.Running;
        _agentStore.SaveState(record);

        var restarted = CreateSupervisor();
        restarted.RestoreSessions();

        // Сирота сбрасывается в idle (§8.3).
        Assert.Equal(AgentState.Idle, restarted.GetSession(id).Agent.State);
    }

    [Fact]
    public async Task Compaction_TriggersOnThreshold_WritesLayers()
    {
        var supervisor = CreateSupervisor(new CompactionOptions
        {
            MaxEstimatedTokens = 50,
            MinMessagesToCompact = 2,
            KeepRatio = 0.3,
        });
        var id = supervisor.Spawn("worker", "Worker-1");

        // Ход: tool-вызов (длинный результат) → текстовый ответ;
        // компакция съест третий скриптованный ответ (сводку).
        _tools.Register(new LongEchoTool(new string('x', 300)));
        _llm.EnqueueToolCall("long_echo", "{}");
        _llm.EnqueueText("Готово");
        _llm.EnqueueText("## Задача\nТестовая сводка");

        await supervisor.RunTurnAsync(id);

        var layers = _agentStore.LoadLayers(id.Value);
        Assert.NotNull(layers);
        Assert.Contains("Тестовая сводка", layers!.L3);

        var history = _agentStore.LoadHistory(id.Value);
        Assert.Contains("Слой памяти", history[0].Content); // system с блоком слоёв
        Assert.True(history.Count < 4, $"ожидалась компакция, сообщений: {history.Count}");
    }

    private sealed class LongEchoTool : ITool
    {
        private readonly string _result;

        public LongEchoTool(string result) => _result = result;

        public ToolDefinition Definition { get; } = new()
        {
            Name = "long_echo",
            Description = "Возвращает длинную строку",
        };

        public Task<string> ExecuteAsync(
            string argumentsJson,
            ToolContext context,
            CancellationToken cancellationToken = default)
            => Task.FromResult(_result);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }
}