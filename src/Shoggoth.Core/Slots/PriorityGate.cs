namespace Shoggoth.Core.Slots;

/// <summary>
/// Приоритетный шлюз «серверных слотов» (DESIGN.md §5.2): ограниченное число
/// одновременных аренд (ёмкость = MaxParallel endpoint'а). Ожидающие становятся
/// в очередь по приоритету: выше <see cref="Waiter.Priority"/> — раньше, при
/// равном — FIFO (поSEQ). Когда слотов не хватает, агенты с большим SlotPriority
/// обслуживаются первыми (решение владельца, 2026-12-10).
/// </summary>
public sealed class PriorityGate
{
    private readonly object _sync = new();
    private readonly List<Waiter> _waiters = [];
    private int _active;
    private int _capacity;
    private int _nextSeq;

    public PriorityGate(int capacity) => _capacity = Math.Max(1, capacity);

    /// <summary>
    /// Максимум одновременных аренд (меняется на горячую). Рост ёмкости
    /// немедленно будит ожидающих — иначе агенты висят в очереди, пока
    /// кто-нибудь случайно не освободит слот.
    /// </summary>
    public int Capacity
    {
        get { lock (_sync) return _capacity; }
        set
        {
            lock (_sync)
            {
                _capacity = Math.Max(1, value);
                while (_active < _capacity && _waiters.Count > 0)
                {
                    CompleteNext();
                }
            }
        }
    }

    /// <summary>Сколько аренд сейчас занято.</summary>
    public int Active
    {
        get { lock (_sync) return _active; }
    }

    /// <summary>Сколько агентов ждут слот.</summary>
    public int WaitCount
    {
        get { lock (_sync) return _waiters.Count; }
    }

    /// <summary>
    /// Забрать аренду. Если ёмкость исчерпана — ждать в очереди приоритета
    /// (до отмены cancellationToken). Отмена в очереди аренду не потребляет;
    /// гонка «отмена vs выдача» обрабатывается возвратом аренды.
    /// </summary>
    public async Task AcquireAsync(int priority, CancellationToken cancellationToken = default)
    {
        // Уже отменённый токен — аренду не потребляет (v2/W3-15): fast-path
        // раньше игнорировал это и выдавал слот отменённому ходу.
        cancellationToken.ThrowIfCancellationRequested();

        Waiter waiter;
        lock (_sync)
        {
            if (_active < Capacity)
            {
                _active++;
                return;
            }

            waiter = new Waiter(priority, _nextSeq++);
            _waiters.Add(waiter);
        }

        try
        {
            await waiter.TaskSource.Task.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            lock (_sync)
            {
                if (_waiters.Remove(waiter))
                {
                    // Не выдан — уходим из очереди, аренда не потреблена.
                }
                else
                {
                    // Выдача успела обогнать отмену: аренда потреблена — вернуть её.
                    _active--;
                    CompleteNext();
                }
            }

            throw;
        }
    }

    /// <summary>Отпустить аренду (передана следующему ожидающему, если есть).</summary>
    public void Release()
    {
        lock (_sync)
        {
            // Аудит: защита от двойного освобождения. Без guard'а лишний Release
            // уводит _active в минус, и endpoint «никогда не насыщается»
            // (ёмкость кажется безграничной). Release допустим только после Acquire.
            if (_active <= 0)
            {
                return;
            }

            _active--;
            CompleteNext();
        }
    }

    /// <summary>
    /// Выдать аренду лучшему ожидающему (наибольший приоритет, затем старейший).
    /// Вызывается под _sync; continuations — асинхронные (не под локом).
    /// </summary>
    private void CompleteNext()
    {
        if (_waiters.Count == 0)
        {
            return;
        }

        var best = _waiters[0];
        foreach (var waiter in _waiters)
        {
            if (waiter.Priority > best.Priority
                || (waiter.Priority == best.Priority && waiter.Seq < best.Seq))
            {
                best = waiter;
            }
        }

        _waiters.Remove(best);
        _active++; // аренда передана выдающемуся
        best.TaskSource.TrySetResult();
    }

    private sealed class Waiter(int priority, int seq)
    {
        public int Priority { get; } = priority;

        public int Seq { get; } = seq;

        public TaskCompletionSource TaskSource { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}