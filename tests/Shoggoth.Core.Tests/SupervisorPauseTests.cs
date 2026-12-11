using System.Runtime.CompilerServices;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Пауза проекта (PROJECTS.md, волна 2): CancelAllTurns отменяет идущие ходы,
/// WakePendingAgents перобуждает агентов с непустым inbox.
/// </summary>
public class SupervisorPauseTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_pause_" + Guid.NewGuid().ToString("N")[..8]);

    private readonly JsonFileStore _store;
    private readonly FileEventLog _events;
    private readonly KanbanService _kanban;
    private readonly InMemoryToolRegistry _tools = new();

    public SupervisorPauseTests()
    {
        Directory.CreateDirectory(_root);
        _store = new JsonFileStore(_root);
        _events = new FileEventLog(_store);
        _kanban = new KanbanService(new JsonTaskBoard(_store), _events);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
            // best-effort
        }
    }

    private AgentSupervisor NewSupervisor(ILlmClient llm)
    {
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => llm);
        var supervisor = new AgentSupervisor(_tools, _events, _kanban, slots);
        supervisor.RegisterProfile(new AgentProfile { Id = "worker", Name = "Worker" });
        return supervisor;
    }

    [Fact]
    public async Task CancelAllTurns_StopsRunningTurn()
    {
        var blocking = new BlockingLlmClient();
        var supervisor = NewSupervisor(blocking);
        var id = supervisor.Spawn("worker", "W");

        var turn = supervisor.RunTurnAsync(id);
        await blocking.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, supervisor.CancelAllTurns());

        var outcome = await turn.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(outcome.Canceled);
    }

    [Fact]
    public async Task CancelAllTurns_NoRunningTurns_Zero()
    {
        var scripted = new ScriptedLlmClient();
        var supervisor = NewSupervisor(scripted);
        supervisor.Spawn("worker", "W");

        Assert.Equal(0, supervisor.CancelAllTurns());
    }

    [Fact]
    public async Task WakePendingAgents_CountsAndRerunsInbox()
    {
        var scripted = new ScriptedLlmClient();
        var supervisor = NewSupervisor(scripted);
        var a = supervisor.Spawn("worker", "A");
        supervisor.Spawn("worker", "B");

        // Сообщение без wake: inbox наполнен, wake-цикл не тронут.
        supervisor.Send(a, "привет", wake: false);

        Assert.Equal(1, supervisor.WakePendingAgents());

        scripted.EnqueueText("ok");
        await supervisor.RunUntilIdleAsync(a);

        // Inbox обработан — повторный wake не нужен.
        Assert.Equal(0, supervisor.WakePendingAgents());
    }

    [Fact]
    public async Task WakePendingAgents_LoopProcessesInbox()
    {
        var scripted = new ScriptedLlmClient();
        var supervisor = NewSupervisor(scripted);
        var a = supervisor.Spawn("worker", "A");

        scripted.EnqueueText("ok");
        supervisor.Send(a, "привет", wake: false);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var loop = supervisor.RunWakeLoopAsync(cts.Token);

        Assert.Equal(1, supervisor.WakePendingAgents());

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (supervisor.GetSession(a).Inbox.Count > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.Empty(supervisor.GetSession(a).Inbox);
        cts.Cancel();
        try
        {
            await loop;
        }
        catch (OperationCanceledException)
        {
            // ReadAllAsync на отмене — штатное завершение wake-цикла.
        }
    }

    /// <summary>LLM, который «висит» на генерации до отмены (тест паузы).</summary>
    private sealed class BlockingLlmClient : ILlmClient
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            yield break; // недостижимо: отмена кидает OperationCanceledException
        }
    }
}
