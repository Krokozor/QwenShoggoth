using Shoggoth.Core.Concurrency;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Регрессия D-11 (аудит волны 4): рефнкаунтерные гейты не дают словарю расти
/// с числом задач/агентов и держат взаимное исключение под конкуренцией.
/// </summary>
public class RefCountedGatesTests
{
    [Fact]
    public async Task CancelledWait_DropsRegistrationWithoutUnlockingCurrentOwner()
    {
        var gates = new RefCountedGates();
        var owner = await gates.AcquireAsync("T-1", CancellationToken.None);
        using var cancel = new CancellationTokenSource();
        var waiter = gates.AcquireAsync("T-1", cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);

        var next = gates.AcquireAsync("T-1", CancellationToken.None);
        Assert.False(next.IsCompleted);
        gates.Release("T-1", owner);
        var successor = await next.WaitAsync(TimeSpan.FromSeconds(5));
        gates.Release("T-1", successor);
        Assert.Equal(0, gates.Count);
    }

    [Fact]
    public async Task AlreadyCancelledWait_DoesNotLeaveKeysBehind()
    {
        var gates = new RefCountedGates();
        var cancelled = new CancellationToken(canceled: true);
        for (var i = 0; i < 32; i++)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gates.AcquireAsync($"T-{i}", cancelled));
        Assert.Equal(0, gates.Count);
    }

    [Fact]
    public void Entry_Removed_AfterLastRelease()
    {
        var gates = new RefCountedGates();

        var gate = gates.Acquire("T-1");
        Assert.Equal(1, gates.Count);

        gates.Release("T-1", gate);
        Assert.Equal(0, gates.Count);
    }

    [Fact]
    public void Entry_Survives_WhileAnotherUserHoldsIt()
    {
        var gates = new RefCountedGates();

        var first = gates.Acquire("T-1");
        var second = gates.Acquire("T-1");
        Assert.Same(first, second); // один и тот же гейт на ключ

        gates.Release("T-1", first);
        Assert.Equal(1, gates.Count); // второй пользователь ещё держит

        gates.Release("T-1", second);
        Assert.Equal(0, gates.Count);
    }

    [Fact]
    public async Task MutualExclusion_Holds_UnderConcurrency()
    {
        var gates = new RefCountedGates();
        var counter = 0;

        var tasks = Enumerable.Range(0, 50).Select(async _ =>
        {
            var gate = gates.Acquire("key");
            await gate.WaitAsync();
            try
            {
                var snapshot = counter;
                await Task.Yield();
                counter = snapshot + 1;
            }
            finally
            {
                gates.Release("key", gate);
            }
        }).ToList();

        await Task.WhenAll(tasks);

        Assert.Equal(50, counter); // ни одного потерянного инкремента
        Assert.Equal(0, gates.Count);
    }

    [Fact]
    public async Task ConcurrentAcquireRelease_DictionaryStaysBounded()
    {
        // Дёшево спавнящиеся ключи (сценарий dry-run'ов Diagnostics): после
        // освобождения записи возвращаются в словарь-нулём.
        var gates = new RefCountedGates();

        var tasks = Enumerable.Range(0, 200).Select(async i =>
        {
            var key = $"k{i % 10}";
            var gate = gates.Acquire(key);
            await gate.WaitAsync();
            await Task.Yield();
            gates.Release(key, gate);
        }).ToList();

        await Task.WhenAll(tasks);

        Assert.Equal(0, gates.Count);
    }

    [Fact]
    public async Task Acquire_AfterRemoval_CreatesFreshGate()
    {
        var gates = new RefCountedGates();

        var first = gates.Acquire("k");
        gates.Release("k", first);

        var second = gates.Acquire("k");

        // Свежая запись — новый гейт; старый уже никому не нужен.
        Assert.NotSame(first, second);
        Assert.Equal(1, gates.Count);
        gates.Release("k", second);
    }
}
