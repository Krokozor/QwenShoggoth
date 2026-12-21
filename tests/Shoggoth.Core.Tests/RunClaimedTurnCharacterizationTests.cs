using System.Runtime.CompilerServices;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Events;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Characterization-тесты исходов хода (<see cref="AgentSupervisor.RunTurnAsync"/> /
/// RunClaimedTurnAsync, CONSOLIDATION, фронт AgentSupervisor): фиксируют поведение
/// гардов, finally и классификации ошибок до всякого выноса хода.
/// </summary>
public class RunClaimedTurnCharacterizationTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_turn_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly JsonFileStore _store;
    private readonly FileEventLog _events;
    private readonly KanbanService _kanban;
    private readonly InMemoryToolRegistry _tools = new();
    private readonly ScriptedLlmClient _llm = new();
    private readonly SlotManager _slots;
    private readonly AgentSupervisor _supervisor;

    public RunClaimedTurnCharacterizationTests()
    {
        _store = new JsonFileStore(_root);
        _events = new FileEventLog(_store);
        _kanban = new KanbanService(new JsonTaskBoard(_store), _events);
        _slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1", MaxParallel = 4 }],
            _ => _llm);
        _supervisor = new AgentSupervisor(_tools, _events, _kanban, _slots, new FileAgentStore(_store));
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker", Name = "Worker", SystemPrompt = "Ты — исполнитель.",
        });
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "director", Name = "Director", SystemPrompt = "Ты — директор.",
        });
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task PreCancelledToken_ReturnsCanceledWithoutStarting()
    {
        var id = _supervisor.Spawn("worker", "W-1");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var outcome = await _supervisor.RunTurnAsync(id, cts.Token);

        Assert.True(outcome.Canceled);
        Assert.Null(outcome.Error);
        Assert.Equal(AgentState.Idle, _supervisor.GetSession(id).Agent.State);
        Assert.False(_supervisor.GetSession(id).Running);
        Assert.Empty(_llm.Requests);
    }

    [Fact]
    public async Task PausedSupervisor_ReturnsCanceled()
    {
        var id = _supervisor.Spawn("worker", "W-1");
        _llm.EnqueueText("ok");
        _supervisor.Pause();
        try
        {
            var outcome = await _supervisor.RunTurnAsync(id);

            Assert.True(outcome.Canceled);
            Assert.Empty(_llm.Requests);
        }
        finally
        {
            _supervisor.Resume();
        }
    }

    [Fact]
    public async Task KilledDuringTurn_StateStaysDead()
    {
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "block", BaseUrl = "http://block/v1" }],
            _ => new BlockingLlmClient());
        var supervisor = new AgentSupervisor(_tools, _events, _kanban, slots);
        supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker", Name = "Worker", SystemPrompt = "Ты — исполнитель.",
        });
        var id = supervisor.Spawn("worker", "W-1");
        var session = supervisor.GetSession(id);
        var turn = supervisor.RunTurnAsync(id);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (session.Agent.State != AgentState.Running
               && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.True(await supervisor.Kill(id));
        var outcome = await turn;

        Assert.True(outcome.Canceled);
        Assert.Equal(AgentState.Dead, session.Agent.State);
        Assert.Null(supervisor.FindSession(id)); // сессия удалена из словаря
    }

    [Fact]
    public async Task HttpTimeout_BecomesErrorNotCanceled()
    {
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "slow", BaseUrl = "http://slow/v1" }],
            _ => new TimeoutLlmClient());
        var supervisor = new AgentSupervisor(_tools, _events, _kanban, slots);
        supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker", Name = "Worker", SystemPrompt = "Ты — исполнитель.",
        });
        var id = supervisor.Spawn("worker", "W-1");

        var outcome = await supervisor.RunTurnAsync(id);

        Assert.False(outcome.Canceled);
        Assert.Equal("Таймаут запроса к LLM-серверу", outcome.Error);
        Assert.Equal("Таймаут запроса к LLM-серверу", supervisor.GetSession(id).LastError);
        Assert.Equal(AgentState.Idle, supervisor.GetSession(id).Agent.State);
    }

    [Fact]
    public async Task TurnError_SetsLastErrorAndNotifiesSpawner()
    {
        var director = _supervisor.Spawn("director", "Dir");
        var worker = _supervisor.Spawn("worker", "W-1", spawnedBy: director);
        // Пустая очередь ScriptedLlmClient — InvalidOperationException из клиента.
        var outcome = await _supervisor.RunTurnAsync(worker);

        Assert.Equal("ScriptedLlmClient: в очереди больше нет скриптованных ответов", outcome.Error);
        Assert.Equal(outcome.Error, _supervisor.GetSession(worker).LastError);
        var notification = Assert.Single(_supervisor.GetSession(director).Inbox);
        Assert.Contains("завершился с ошибкой", notification.Text);
        Assert.Null(_supervisor.GetSession(worker).HeldSlotLease);
    }

    [Fact]
    public async Task SuccessfulTurn_ClearsPreviousLastError()
    {
        var id = _supervisor.Spawn("worker", "W-1");
        await _supervisor.RunTurnAsync(id); // ошибка: пустая очередь
        Assert.NotNull(_supervisor.GetSession(id).LastError);

        _llm.EnqueueText("ok");
        var outcome = await _supervisor.RunTurnAsync(id);

        Assert.Null(outcome.Error);
        Assert.Null(_supervisor.GetSession(id).LastError);
    }

    /// <summary>Клиент, который блокируется до отмены токена (CancelTurn/Kill).</summary>
    private sealed class BlockingLlmClient : ILlmClient
    {
        public async IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            yield break;
        }
    }

    /// <summary>
    /// Клиент с «таймаутом HttpClient»: бросает TaskCanceledException, хотя
    /// токен хода не отменён (P3-13: это ошибка сервера, а не отмена юзера).
    /// </summary>
    private sealed class TimeoutLlmClient : ILlmClient
    {
        public IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            CancellationToken cancellationToken = default)
        {
            throw new TaskCanceledException("The request was canceled.");
        }
    }
}
