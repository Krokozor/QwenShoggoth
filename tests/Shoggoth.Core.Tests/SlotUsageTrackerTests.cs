using System.Runtime.CompilerServices;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// CHAT_SLOTS (волна 3): SlotUsageTracker — учёт «кто какой слот занимает»
/// (§16.2). Юнит-тесты трекера + интеграция через SlotManager: аренда видна
/// во время стрима и снимается после (в т.ч. при ошибке стрима).
/// </summary>
public class SlotUsageTrackerTests
{
    private static ServerEndpoint Endpoint(string id = "test") =>
        new() { Id = id, BaseUrl = $"http://{id}/v1" };

    // — Юнит: трекер —

    [Fact]
    public void Acquire_List_Release()
    {
        var tracker = new SlotUsageTracker();
        tracker.Acquire("a1", "srv", 2);

        var list = tracker.List();
        Assert.Single(list);
        Assert.Equal("a1", list[0].AgentId);
        Assert.Equal("srv", list[0].ServerId);
        Assert.Equal(0, list[0].SlotIndex); // наименьший свободный
        Assert.Equal(2, list[0].Capacity);

        tracker.Release("a1", "srv");
        Assert.Empty(tracker.List());
    }

    [Fact]
    public void Release_Unknown_NoOp()
    {
        var tracker = new SlotUsageTracker();
        tracker.Release("nobody", "srv"); // не бросает: путь завершения стрима не роняем
        Assert.Empty(tracker.List());
    }

    [Fact]
    public void MultipleLeases_SameAgent_ReleaseOneAtATime()
    {
        var tracker = new SlotUsageTracker();
        tracker.Acquire("a1", "srv", 2);
        tracker.Acquire("a1", "srv", 2); // ход + компакция на одном endpoint
        Assert.Equal(2, tracker.List().Count);

        tracker.Release("a1", "srv");
        Assert.Single(tracker.List());
    }

    [Fact]
    public void List_DifferentEndpoints()
    {
        var tracker = new SlotUsageTracker();
        tracker.Acquire("a1", "srv1", 1);
        tracker.Acquire("a2", "srv2", 1);

        var list = tracker.List();
        Assert.Equal(2, list.Count);
        Assert.Contains(list, l => l.AgentId == "a1" && l.ServerId == "srv1");
        Assert.Contains(list, l => l.AgentId == "a2" && l.ServerId == "srv2");
    }

    [Fact]
    public void Acquire_AssignsDistinctIndexes_ReleasesReuseThem()
    {
        var tracker = new SlotUsageTracker();
        tracker.Acquire("a1", "srv", 2);
        tracker.Acquire("a2", "srv", 2);

        var indexes = tracker.List().Select(l => l.SlotIndex).OrderBy(i => i).ToArray();
        Assert.Equal([0, 1], indexes); // занят слот 0 и слот 1 — разные агенты

        // Освободили слот 0 — следующий арендатор получает его же.
        tracker.Release("a1", "srv");
        tracker.Acquire("a3", "srv", 2);
        Assert.Contains(tracker.List(), l => l.AgentId == "a3" && l.SlotIndex == 0);
    }

    [Fact]
    public void Acquire_NoFreeIndex_MinusOne()
    {
        var tracker = new SlotUsageTracker();
        tracker.Acquire("a1", "srv", 2);
        tracker.Acquire("a2", "srv", 2);
        tracker.Acquire("a3", "srv", 2); // ёмкость кончилась (через шлюз так не бывает)

        Assert.Contains(tracker.List(), l => l.AgentId == "a3" && l.SlotIndex == -1);
    }

    // — Интеграция: SlotManager —

    [Fact]
    public async Task Lease_VisibleDuringStream_ReleasedAfter()
    {
        var blocking = new BlockingLlmClient();
        var manager = new SlotManager([Endpoint()], _ => blocking);
        var client = manager.Resolve(null, 0, agentId: "agent-1");

        var enumerator = client
            .StreamAsync(new LlmRequest { Messages = [] })
            .GetAsyncEnumerator();
        var move = enumerator.MoveNextAsync();

        // Стрим стартовал внутри клиента — значит аренда уже взята (Acquire
        // происходит до первого чанка, как и гвард).
        await blocking.Entered;
        var active = manager.Usage.List();
        Assert.Single(active);
        Assert.Equal("agent-1", active[0].AgentId);
        Assert.Equal("test", active[0].ServerId);
        Assert.Equal(0, active[0].SlotIndex); // первый слот endpoint'а (ёмкость 4)

        blocking.Complete();
        Assert.True(await move); // финальный чанк
        Assert.False(await enumerator.MoveNextAsync()); // конец стрима → finally → Release

        Assert.Empty(manager.Usage.List());
    }

    [Fact]
    public async Task Lease_ReleasedOnStreamError()
    {
        var manager = new SlotManager([Endpoint()], _ => new ThrowingLlmClient());
        var client = manager.Resolve(null, 0, agentId: "agent-1");

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in client.StreamAsync(new LlmRequest { Messages = [] }))
            {
            }
        });

        // Ошибка стрима не должна оставлять «застывшего» держателя.
        Assert.Empty(manager.Usage.List());
    }

    [Fact]
    public async Task NoAgentId_NoLeaseRecorded()
    {
        var llm = new ScriptedLlmClient().EnqueueText("ок");
        var manager = new SlotManager([Endpoint()], _ => llm);
        var client = manager.Resolve(null); // без agentId — учёт не ведётся

        await foreach (var _ in client.StreamAsync(new LlmRequest { Messages = [] }))
        {
        }

        Assert.Empty(manager.Usage.List());
    }

    /// <summary>Клиент, блокирующий стрим до ручного Complete (детерминированные ассерты «во время»).</summary>
    private sealed class BlockingLlmClient : ILlmClient
    {
        private readonly TaskCompletionSource _entered = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;

        public void Complete() => _release.TrySetResult();

        public async IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            _entered.TrySetResult();
            await _release.Task;
            yield return new LlmChunk
            {
                Kind = LlmChunkKind.Final,
                FinishReason = "stop",
                Usage = new LlmUsage(0, 0),
            };
        }
    }

    /// <summary>Клиент, роняющий стрим после первого чанка (проверка finally-пути).</summary>
    private sealed class ThrowingLlmClient : ILlmClient
    {
        public async IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new LlmChunk { Kind = LlmChunkKind.ContentDelta, Text = "частично" };
            await Task.Yield();
            throw new InvalidOperationException("стрим порван");
        }
    }
}
