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
    public async Task Turn_AppendOnly_SecondTurn_NoDuplication()
    {
        // Аудит (append-only история): конец второго хода дописывает только
        // НОВЫЙ хвост — сообщения первого хода не дублируются и не теряются.
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "Worker-1");

        _llm.EnqueueText("первый");
        await supervisor.RunTurnAsync(id);
        var afterFirst = _agentStore.LoadHistory(id.Value).Count;

        supervisor.Send(id, "второй");
        _llm.EnqueueText("второй ответ");
        await supervisor.RunTurnAsync(id);
        var history = _agentStore.LoadHistory(id.Value);

        Assert.True(history.Count > afterFirst, "второй ход должен добавить сообщения");
        Assert.Equal(history.Count, history.Select(m => m.Id).Distinct().Count()); // нет дублей
        Assert.Single(history, m => m.Role == ChatRole.User && m.Content.Contains("второй"));
        Assert.Single(history, m => m.Role == ChatRole.Assistant && m.Content == "второй ответ");
        Assert.Contains(history, m => m.Role == ChatRole.Assistant && m.Content == "первый");
    }

    [Fact]
    public async Task Restart_ThenTurn_AppendsWithoutDuplication()
    {
        // Аудит: после рестарта HistoryPersistedCount восстанавливается из файла,
        // и следующий ход дописывает хвост — без дублей восстановленной истории.
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "Worker-1");
        _llm.EnqueueText("первый");
        await supervisor.RunTurnAsync(id);

        var restarted = CreateSupervisor();
        restarted.RestoreSessions();

        restarted.Send(id, "второй");
        _llm.EnqueueText("второй ответ");
        await restarted.RunTurnAsync(id);

        var history = _agentStore.LoadHistory(id.Value);
        Assert.Equal(history.Count, history.Select(m => m.Id).Distinct().Count());
        Assert.Single(history, m => m.Role == ChatRole.User && m.Content.Contains("второй"));
        Assert.Contains(history, m => m.Role == ChatRole.Assistant && m.Content == "первый");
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
        _llm.EnqueueText("готово");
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
    public void FinalAnswerToUser_PersistsAndRestores()
    {
        // DIRECTOR_PROTOCOL волна 2: тогл «кому уходит ответ» персистится
        // в state.json и восстанавливается при рестарте.
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "Worker-1");
        Assert.True(supervisor.SetFinalAnswerToUser(id, true));

        var record = _agentStore.LoadState(id.Value);
        Assert.True(record!.FinalAnswerToUser);

        // «рестарт»: новый супервайзер на том же сторе восстанавливает тогл.
        var restarted = CreateSupervisor();
        restarted.RestoreSessions();
        Assert.True(restarted.GetSession(id).FinalAnswerToUser);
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
    public void RestoreSessions_MissingProfile_SkipsAndJourneys()
    {
        // D-18 (волна 4): сессия с исчезнувшим профилем не восстанавливается
        // молча — в журнале событий остаётся след agent.restore_skipped.
        var supervisor = CreateSupervisor();
        supervisor.Spawn("worker", "Worker-1");

        var restarted = new AgentSupervisor(_tools, _events, _kanban, _slots, _agentStore);
        var restored = restarted.RestoreSessions();

        Assert.Equal(0, restored);
        Assert.Contains(_events.Read(), e => e.Type == "agent.restore_skipped");
    }

    [Fact]
    public void RestoreSessions_DirectorSelection_BySpawnOrder_NotUpdatedAt()
    {
        // D-22 (волна 4): «старший директор» — первый по SpawnOrder (то же
        // правило, что у ReelectDirector), а не по UpdatedAt (кто дольше не
        // сохранялся). При инверсии UpdatedAt старое правило выбирало после
        // рестарта другого директора.
        AgentSupervisor WithDirector()
        {
            var supervisor = CreateSupervisor();
            supervisor.RegisterProfile(new AgentProfile
            {
                Id = "director",
                Name = "Director",
                SystemPrompt = "Ты — директор.",
            });
            return supervisor;
        }

        var supervisor = WithDirector();
        var dir1 = supervisor.Spawn("director", "Dir-1"); // SpawnOrder = 1
        var dir2 = supervisor.Spawn("director", "Dir-2"); // SpawnOrder = 2

        // Dir-1 «сохранялся недавно»: UpdatedAt новее, чем у Dir-2.
        var record = _agentStore.LoadState(dir1.Value)!;
        record.UpdatedAt = DateTimeOffset.UtcNow.AddHours(1);
        _agentStore.SaveState(record);

        var restarted = WithDirector();
        restarted.RestoreSessions();

        // По SpawnOrder старший — Dir-1 (UpdatedAt-сортировка выбрала бы Dir-2).
        Assert.Equal(dir1, restarted.DirectorId);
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
    public async Task RestoreSessions_NonEmptyInbox_LeadsToTurn()
    {
        // D-6 (волна 4): поручение, поставленное в inbox до рестарта, не должно
        // висеть мёртвым грузом — wake-цикл обязан обработать восстановленный inbox.
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "Worker-1");
        supervisor.Send(id, "Поручение директора"); // inbox персистится, ход не исполнен

        var restarted = CreateSupervisor();
        restarted.RestoreSessions();

        _llm.EnqueueText("Выполнено");
        using var cts = new CancellationTokenSource();
        var loop = restarted.RunWakeLoopAsync(cts.Token);

        try
        {
            // Ждём завершения восстановленного хода (история персистится в конце).
            List<ChatMessage> history = [];
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                history = _agentStore.LoadHistory(id.Value).ToList();
                if (history.Any(m => m.Role == ChatRole.Assistant
                        && m.Content.Contains("Выполнено")))
                {
                    break;
                }

                await Task.Delay(20);
            }

            Assert.Empty(restarted.GetSession(id).Inbox);
            Assert.Contains(history,
                m => m.Role == ChatRole.User && m.Content.Contains("Поручение директора"));
            Assert.Contains(history,
                m => m.Role == ChatRole.Assistant && m.Content.Contains("Выполнено"));
        }
        finally
        {
            cts.Cancel();
            try { await loop; }
            catch (OperationCanceledException) { /* shutdown цикла — штатно */ }
        }
    }

    [Fact]
    public async Task TurnEnded_SubscriberThrows_TurnStillPersists()
    {
        // D-8 (волна 4): исключение подписчика события не должно срывать
        // критический путь хода (EndTurn, SaveHistory, SaveState) — иначе агент
        // залипает в Running, а история теряется.
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "Worker-1");
        supervisor.TurnEnded += _ => throw new InvalidOperationException("подписчик упал");
        _llm.EnqueueText("Готово");

        var outcome = await supervisor.RunTurnAsync(id);

        Assert.Null(outcome.Error);
        Assert.Equal(AgentState.Idle, supervisor.GetSession(id).Agent.State);
        var history = _agentStore.LoadHistory(id.Value);
        Assert.Contains(history,
            m => m.Role == ChatRole.Assistant && m.Content.Contains("Готово"));
        var record = _agentStore.LoadState(id.Value);
        Assert.Equal(AgentState.Idle, record!.State);
    }

    [Fact]
    public async Task SessionsChanged_SubscriberThrows_RunTurnDoesNotThrow()
    {
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "Worker-1");
        supervisor.SessionsChanged += () => throw new InvalidOperationException("UI упал");
        _llm.EnqueueText("Готово");

        var outcome = await supervisor.RunTurnAsync(id); // не бросает

        Assert.Null(outcome.Error);
        Assert.Equal(AgentState.Idle, supervisor.GetSession(id).Agent.State);
    }

    [Fact]
    public async Task OnAgentEvent_SubscriberThrows_OutcomeStaysClean()
    {
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "Worker-1");
        supervisor.OnAgentEvent += (_, _) => throw new InvalidOperationException("подписчик упал");
        _llm.EnqueueText("Готово");

        var outcome = await supervisor.RunTurnAsync(id);

        Assert.Null(outcome.Error); // исключение не протекло в исход хода
        Assert.Equal("Готово", outcome.FinalText);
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