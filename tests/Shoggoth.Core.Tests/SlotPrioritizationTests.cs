using System.Runtime.CompilerServices;
using Shoggoth.Core.Agents;
using Shoggoth.Core.BoardV2;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Management;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Приоритетный шлюз слотов (DESIGN.md §5.2): ёмкость, порядок выдачи
/// (приоритет → FIFO), отмена в очереди не потребляет слот.
/// </summary>
public class PriorityGateTests
{
    [Fact]
    public async Task UnderCapacity_AcquiresImmediately()
    {
        var gate = new PriorityGate(2);

        await gate.AcquireAsync(0);
        await gate.AcquireAsync(0);

        Assert.Equal(2, gate.Active);
        Assert.Equal(0, gate.WaitCount);
    }

    [Fact]
    public async Task OverCapacity_WaitsUntilRelease()
    {
        var gate = new PriorityGate(1);
        await gate.AcquireAsync(0);

        var waiting = gate.AcquireAsync(0);
        Assert.False(waiting.IsCompleted);
        Assert.Equal(1, gate.WaitCount);

        gate.Release();
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, gate.Active); // выданная аренда удерживается

        gate.Release();
        Assert.Equal(0, gate.Active);
    }

    [Fact]
    public async Task HigherPriority_GrantedFirst()
    {
        var gate = new PriorityGate(1);
        await gate.AcquireAsync(0);

        var low = gate.AcquireAsync(1);
        var high = gate.AcquireAsync(10);

        gate.Release();
        await high.WaitAsync(TimeSpan.FromSeconds(5)); // слот ушёл высокоприоритетному
        Assert.False(low.IsCompleted);                // низкий всё ещё ждёт

        gate.Release();
        await low.WaitAsync(TimeSpan.FromSeconds(5));
        gate.Release();
    }

    [Fact]
    public async Task SamePriority_Fifo()
    {
        var gate = new PriorityGate(1);
        await gate.AcquireAsync(0);

        var first = gate.AcquireAsync(5);
        var second = gate.AcquireAsync(5);

        gate.Release();
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(second.IsCompleted);

        gate.Release();
        await second.WaitAsync(TimeSpan.FromSeconds(5));
        gate.Release();
    }

    [Fact]
    public async Task CancelledWaiter_DoesNotConsumeSlot()
    {
        var gate = new PriorityGate(1);
        await gate.AcquireAsync(0);

        using var cts = new CancellationTokenSource();
        var waiting = gate.AcquireAsync(5, cts.Token);
        Assert.Equal(1, gate.WaitCount);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(0, gate.WaitCount);

        gate.Release(); // освобождаем исходный слот
        await gate.AcquireAsync(0); // отменившийся ничего не потребил
        gate.Release();
    }
}

/// <summary>
/// SlotManager реально ограничивает параллельные стримы (MaxParallel)
/// и выдаёт слоты по приоритету агентов.
/// </summary>
public class SlotLeaseIntegrationTests
{
    [Fact]
    public async Task Resolve_EnforcesMaxParallel()
    {
        var stub = new GatedStubClient();
        var manager = new SlotManager(
            [new ServerEndpoint { Id = "only", BaseUrl = "http://only/v1", MaxParallel = 1 }],
            _ => stub);
        var client = manager.Resolve(null);

        var first = ConsumeAsync(client);
        await stub.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)); // первый внутри стрима, держит слот

        var second = ConsumeAsync(client);
        await Task.Delay(150);
        Assert.False(second.IsCompleted); // второй ждёт слот

        stub.ReleaseFirst.TrySetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        await second.WaitAsync(TimeSpan.FromSeconds(5)); // слот освободился → второй доехал
    }

    [Fact]
    public async Task Resolve_HighPriorityAgent_GetsSlotFirst()
    {
        var stub = new GatedStubClient();
        var manager = new SlotManager(
            [new ServerEndpoint { Id = "only", BaseUrl = "http://only/v1", MaxParallel = 1 }],
            _ => stub);

        // Низкий приоритет занимает слот и держит его до сигнала.
        var low = ConsumeAsync(manager.Resolve(null, slotPriority: 1));
        await stub.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Высокий приоритет встаёт в очередь и ждёт.
        var high = ConsumeAsync(manager.Resolve(null, slotPriority: 10));
        await Task.Delay(150);
        Assert.False(high.IsCompleted);

        // Освобождаем слот — но очередь уже занята высоким приоритетом:
        // как только низкий отпустит, слот уйдёт высокому.
        stub.ReleaseFirst.TrySetResult();
        await low.WaitAsync(TimeSpan.FromSeconds(5));

        // high должен получить слот сразу после освобождения (второй вызов стрима
        // у стаба не блокируется — дождёмся его завершения).
        await high.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void UpdateEndpoint_UpdatesGateCapacity()
    {
        var manager = new SlotManager(
            [new ServerEndpoint { Id = "a", BaseUrl = "http://a/v1", MaxParallel = 1 }],
            _ => new ScriptedLlmClient());

        Assert.Equal(1, manager.GetGate("a")!.Capacity);

        manager.UpdateEndpoint("a", "http://a/v1", "model", 4);

        Assert.Equal(4, manager.GetGate("a")!.Capacity);
    }

    private static async Task ConsumeAsync(ILlmClient client)
    {
        await foreach (var _ in client.StreamAsync(new LlmRequest { Messages = [] }))
        {
        }
    }

    /// <summary>Стаб: первый стрим держит слот до сигнала теста, остальные проходят сразу.</summary>
    private sealed class GatedStubClient : ILlmClient
    {
        private int _calls;

        public TaskCompletionSource FirstEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseFirst { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                FirstEntered.TrySetResult();
                await ReleaseFirst.Task.WaitAsync(cancellationToken);
            }

            yield return new LlmChunk { Kind = LlmChunkKind.Final, FinishReason = "stop" };
        }
    }
}

/// <summary>
/// Приоритет внутри слота: спавн с приоритетом, персистентность, восстановление,
/// горячая смена, тулзы spawn_agent / set_slot_priority.
/// </summary>
public class SlotPrioritySupervisorTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), $"shoggoth-slot-{Guid.NewGuid():N}");
    private readonly JsonFileStore _store;
    private readonly FileAgentStore _agentStore;
    private readonly FileEventLog _events;
    private readonly V2KanbanService _kanbanV2;
    private readonly InMemoryToolRegistry _tools = new();
    private readonly ScriptedLlmClient _llm = new();
    private readonly AgentSupervisor _supervisor;

    public SlotPrioritySupervisorTests()
    {
        Directory.CreateDirectory(_root);
        _store = new JsonFileStore(_root);
        _agentStore = new FileAgentStore(_store);
        _events = new FileEventLog(_store);
        _kanbanV2 = new V2KanbanService(new JsonV2CardStore(Path.Combine(_root, "board-v2")));
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => _llm);
        _supervisor = new AgentSupervisor(_tools, _events, slots, _agentStore);
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
    }

    [Fact]
    public void Spawn_WithSlotPriority_SetsAndPersists()
    {
        var id = _supervisor.Spawn("worker", "W-1", slotPriority: 7);

        Assert.Equal(7, _supervisor.GetSession(id).Agent.SlotPriority);
        var record = _agentStore.LoadState(id.Value);
        Assert.NotNull(record);
        Assert.Equal(7, record!.SlotPriority);
    }

    [Fact]
    public void RestoreSessions_RestoresSlotPriority()
    {
        var id = _supervisor.Spawn("worker", "W-1", slotPriority: 5);

        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => _llm);
        var supervisor2 = new AgentSupervisor(_tools, _events, slots, _agentStore);
        supervisor2.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
        supervisor2.RestoreSessions();

        Assert.Equal(5, supervisor2.GetSession(id).Agent.SlotPriority);
    }

    [Fact]
    public void SetSlotPriority_UpdatesAndPersists()
    {
        var id = _supervisor.Spawn("worker", "W-1");

        Assert.True(_supervisor.SetSlotPriority(id, 3));
        Assert.Equal(3, _supervisor.GetSession(id).Agent.SlotPriority);
        Assert.Equal(3, _agentStore.LoadState(id.Value)!.SlotPriority);

        Assert.False(_supervisor.SetSlotPriority(AgentId.New(), 1));
    }

    [Fact]
    public async Task SpawnAgentTool_PassesSlotPriority()
    {
        var tool = new SpawnAgentTool(_supervisor, _kanbanV2);
        var context = new ToolContext { AgentId = AgentId.New() };

        var result = await tool.ExecuteAsync(
            """{"profile_id":"worker","name":"W-tool","slot_priority":9}""",
            context);

        Assert.Contains("приоритет слотов 9", result);
        var session = Assert.Single(_supervisor.Sessions, s => s.Agent.Name == "W-tool");
        Assert.Equal(9, session.Agent.SlotPriority);
    }

    [Fact]
    public async Task SetSlotPriorityTool_UpdatesAgent()
    {
        var id = _supervisor.Spawn("worker", "W-1");
        var tool = new SetSlotPriorityTool(_supervisor);
        var context = new ToolContext { AgentId = AgentId.New() };

        var result = await tool.ExecuteAsync(
            $$"""{"agent":"{{id.Value}}","priority":4}""",
            context);

        Assert.Contains("→ 4", result);
        Assert.Equal(4, _supervisor.GetSession(id).Agent.SlotPriority);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* best effort */ }
    }
}