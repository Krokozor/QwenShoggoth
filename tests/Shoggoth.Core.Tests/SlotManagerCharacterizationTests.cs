using System.Runtime.CompilerServices;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Slots;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Characterization-тесты <see cref="SlotManager"/> (CONSOLIDATION, фронт
/// SlotManager): конкурентные и граничные сценарии, не покрытые существующими
/// тестами, — до всяких выносов из менеджера.
/// </summary>
public class SlotManagerCharacterizationTests
{
    private static SlotManager CreateManager(
        TimeSpan? cooldown = null,
        int failureThreshold = 1,
        TimeSpan? probeTimeout = null) =>
        new(
        [
            new ServerEndpoint { Id = "low", BaseUrl = "http://low/v1" },
            new ServerEndpoint { Id = "high", BaseUrl = "http://high/v1" },
        ],
        _ => new MarkerLlmClient(),
        cooldown,
        failureThreshold,
        probeTimeout);

    [Fact]
    public void HalfOpen_OnlyOneProbe_SecondResolveFallsBack()
    {
        // Нулевой cooldown — «high» доступен для пробы, но только одной за раз:
        // второй выбор внутри ProbeTimeout не должен валиться на тот же сервер.
        var manager = CreateManager(cooldown: TimeSpan.Zero, probeTimeout: TimeSpan.FromMinutes(5));
        manager.ReportFailure("high");
        Assert.Equal(EndpointState.Down, manager.GetState("high"));

        Assert.Equal("high", manager.ResolveEndpoint(null).Id); // проба взята
        Assert.Equal("low", manager.ResolveEndpoint(null).Id);  // вторая — мимо
    }

    [Fact]
    public void HardPreference_Exhausted_ThrowsServerListUnavailable()
    {
        var manager = CreateManager();
        manager.ReportFailure("low");

        Assert.Null(manager.TryResolveFromPreference(["low"], soft: false));
        Assert.Throws<ServerListUnavailableException>(
            () => manager.ResolveEndpointFromPreference(["low"], soft: false));
    }

    [Fact]
    public void SoftPreference_Exhausted_FallsBackToPool()
    {
        var manager = CreateManager();
        manager.ReportFailure("low");

        // Мягкий список ранжирует, а не ограничивает: «low» лёг — идём в пул.
        Assert.Equal("high", manager.TryResolveFromPreference(["low"], soft: true)!.Id);
        Assert.Equal("high", manager.ResolveEndpointFromPreference(["low"], soft: true).Id);
    }

    [Fact]
    public async Task TurnLease_ReleaseIdempotent_ConcurrentReleasesKeepGateClean()
    {
        var manager = CreateManager();
        var lease = manager.AcquireTurnLease("high", slotPriority: 0);

        // Первый стрим берёт и удерживает слот (holdSlot-режим).
        await foreach (var _ in lease.Client.StreamAsync(new LlmRequest { Messages = [] }))
        {
        }
        Assert.True(lease.IsHeld);
        Assert.Equal(1, manager.GetGate("high")!.Active);

        // Повторные и конкурентные Release — no-op: гейт не уходит в минус.
        Parallel.Invoke(Enumerable.Repeat(() => lease.Release(), 8).ToArray());
        lease.Release();

        Assert.Equal(0, manager.GetGate("high")!.Active);
    }

    private sealed class MarkerLlmClient : ILlmClient
    {
        public async IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield return new LlmChunk { Kind = LlmChunkKind.Final, FinishReason = "stop" };
        }
    }
}
