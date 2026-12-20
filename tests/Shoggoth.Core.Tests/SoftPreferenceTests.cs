using Shoggoth.Core.Llm;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Мягкий глобальный список (SERVER_PREFERENCE, SoftGlobal): перечисленные
/// пробуются первыми, но список не ограничивает выбор — если ни один из
/// перечисленных недоступен, резолв уходит в пул остальных, а не ждёт.
/// Жёсткий список (дефолт и списки ноды/профиля) при этом ждёт (null).
/// </summary>
public class SoftPreferenceTests
{
    private static SlotManager CreateManager() =>
        new(
            [
                new ServerEndpoint { Id = "a", BaseUrl = "http://a/v1" },
                new ServerEndpoint { Id = "b", BaseUrl = "http://b/v1" },
                new ServerEndpoint { Id = "c", BaseUrl = "http://c/v1" },
            ],
            _ => new ScriptedLlmClient(),
            failureThreshold: 1);

    [Fact]
    public void Hard_ListedDown_ReturnsNull_Waits()
    {
        var slots = CreateManager();
        slots.ReportFailure("a"); // перечисленный лёг

        Assert.Null(slots.TryResolveFromPreference(["a"], soft: false));
    }

    [Fact]
    public void Soft_ListedDown_FallsBackToPool()
    {
        var slots = CreateManager();
        slots.ReportFailure("a"); // перечисленный лёг, пул жив

        // «b» — первый в пуле (свободные слоты, затем Id).
        Assert.Equal("b", slots.TryResolveFromPreference(["a"], soft: true)!.Id);
    }

    [Fact]
    public void Soft_ListedAvailable_TriedFirst()
    {
        var slots = CreateManager();

        Assert.Equal("c", slots.TryResolveFromPreference(["c", "a"], soft: true)!.Id);
        Assert.Equal("c", slots.TryResolveFromPreference(["c", "a"], soft: false)!.Id);
    }

    [Fact]
    public void Soft_AllDown_ReturnsNull()
    {
        var slots = CreateManager();
        slots.ReportFailure("a");
        slots.ReportFailure("b");
        slots.ReportFailure("c");

        Assert.Null(slots.TryResolveFromPreference(["a"], soft: true));
    }

    [Fact]
    public void AcquireSoft_ListedDown_FallsBackToPool()
    {
        var slots = CreateManager();
        slots.ReportFailure("a"); // перечисленный лёг, пул жив

        var lease = slots.AcquireTurnLeaseFromPreference(["a"], 0, soft: true);
        try
        {
            Assert.Equal("b", lease.Endpoint.Id);
        }
        finally
        {
            lease.Release();
        }
    }

    [Fact]
    public void AcquireHard_ListedDown_ThrowsServerListUnavailable()
    {
        var slots = CreateManager();
        slots.ReportFailure("a"); // перечисленный лёг, пул жив — жёсткий список ждёт

        Assert.Throws<ServerListUnavailableException>(
            () => slots.AcquireTurnLeaseFromPreference(["a"], 0, soft: false));
    }

    [Fact]
    public async Task Migrating_Soft_ListedGoesDown_MigratesToPool()
    {
        // Мягкость доходит до горячей миграции: перечисленный лёг — ход
        // уходит в пул со следующего шага, а не остаётся на мёртвом сервере.
        var llm = new ScriptedLlmClient().EnqueueText("первый").EnqueueText("второй");
        var slots = new SlotManager(
            [
                new ServerEndpoint { Id = "a", BaseUrl = "http://a/v1" },
                new ServerEndpoint { Id = "b", BaseUrl = "http://b/v1" },
            ],
            _ => llm,
            failureThreshold: 1);
        var turn = new MigratingTurnClient(
            slots,
            slots.AcquireTurnLeaseFromPreference(["a"], 0),
            () => (IReadOnlyList<string>?)["a"],
            0,
            "agent",
            softProvider: () => true);
        try
        {
            await foreach (var _ in turn.StreamAsync(new LlmRequest { Messages = [] })) { }
            Assert.Equal("a", turn.CurrentLease.Endpoint.Id);

            slots.ReportFailure("a"); // перечисленный лёг
            await foreach (var _ in turn.StreamAsync(new LlmRequest { Messages = [] })) { }
            Assert.Equal("b", turn.CurrentLease.Endpoint.Id);
        }
        finally
        {
            turn.CurrentLease.Release();
        }
    }

    [Fact]
    public async Task Migrating_Hard_ListedGoesDown_StaysOnOldLease()
    {
        // Жёсткий список посреди хода: выбора нет — MigratingTurnClient
        // сохраняет текущую аренду (честное ожидание, а не тихая подмена).
        var llm = new ScriptedLlmClient().EnqueueText("первый").EnqueueText("второй");
        var slots = new SlotManager(
            [
                new ServerEndpoint { Id = "a", BaseUrl = "http://a/v1" },
                new ServerEndpoint { Id = "b", BaseUrl = "http://b/v1" },
            ],
            _ => llm,
            failureThreshold: 1);
        var turn = new MigratingTurnClient(
            slots,
            slots.AcquireTurnLeaseFromPreference(["a"], 0),
            () => (IReadOnlyList<string>?)["a"],
            0,
            "agent",
            softProvider: () => false);
        try
        {
            await foreach (var _ in turn.StreamAsync(new LlmRequest { Messages = [] })) { }
            slots.ReportFailure("a");
            await foreach (var _ in turn.StreamAsync(new LlmRequest { Messages = [] })) { }
            Assert.Equal("a", turn.CurrentLease.Endpoint.Id);
        }
        finally
        {
            turn.CurrentLease.Release();
        }
    }

    [Fact]
    public async Task Soft_ListedBusy_FreePoolServerWinsUnderFirstWithoutCompaction()
    {
        var slots = CreateManager();
        var gate = slots.GetGate("a")!;
        for (var i = 0; i < 4; i++) await gate.AcquireAsync(1); // «a» заполнен (Busy)
        try
        {
            Assert.Equal("b", slots.TryResolveFromPreference(
                ["a"], strategy: SlotManager.CompactionStrategy.FirstWithoutCompaction,
                skipBusy: true, soft: true)!.Id);
        }
        finally
        {
            for (var i = 0; i < 4; i++) gate.Release();
        }
    }
}
