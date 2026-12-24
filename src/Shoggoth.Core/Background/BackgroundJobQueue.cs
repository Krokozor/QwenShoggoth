using Shoggoth.Core.Events;

namespace Shoggoth.Core.Background;

/// <summary>
/// Очередь фоновых джоб (BACKGROUND_QUEUE.md §7): рантайм-данные — потокобезопасный
/// список в памяти, без персиста. При рестарте пуста: незакрытые намерения
/// ре-энqueue'ит приёмщик (recovery-шаг пайплайна инициализации). Единственный
/// писатель — рантайм (§8.1 DESIGN.md).
/// </summary>
public sealed class BackgroundJobQueue
{
    private readonly object _gate = new();
    private readonly List<BackgroundJob> _jobs = [];
    private int _counter;

    /// <summary>Очередь изменилась (enqueue/complete/cancel/retry) — для live-UI.</summary>
    public event Action? Changed;

    /// <summary>
    /// Пауза: раннер перестаёт брать новые джобы (идущие доводятся до конца).
    /// Состояние в памяти — не персистится (рестарт хоста → очередь активна).
    /// </summary>
    private volatile bool _paused;

    public bool Paused
    {
        get => _paused;
        set => _paused = value;
    }

    /// <summary>Поставить джобу в очередь (queued). Возвращает созданную карточку.</summary>
    public BackgroundJob Enqueue(string type, string payloadJson, IReadOnlyList<BackgroundJobStep>? steps = null)
    {
        BackgroundJob job;
        lock (_gate)
        {
            job = new BackgroundJob
            {
                Id = $"bg-{++_counter:D4}",
                Type = type,
                PayloadJson = payloadJson,
                Steps = steps is null ? [] : [.. steps],
            };
            _jobs.Add(job);
        }

        SafeEvents.Invoke(Changed);
        return job;
    }

    /// <summary>
    /// Взять первую готовую джобу (queued, кулдаун истёк, filter допускает) и
    /// пометить running. Null — брать нечего.
    /// </summary>
    public BackgroundJob? TryDequeue(Func<BackgroundJob, bool>? filter = null)
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            var job = _jobs.FirstOrDefault(candidate =>
                candidate.Status == BackgroundJobStatus.Queued
                && (candidate.CooldownUntil is null || candidate.CooldownUntil <= now)
                && (filter is null || filter(candidate)));
            if (job is null)
            {
                return null;
            }

            job.Status = BackgroundJobStatus.Running;
            job.UpdatedAt = now;
            return job;
        }
    }

    /// <summary>Джоба успешно завершена → done.</summary>
    public void Complete(string jobId) => Mutate(jobId, job =>
    {
        job.Status = BackgroundJobStatus.Done;
        job.CooldownUntil = null;
        job.UpdatedAt = DateTimeOffset.UtcNow;
        return true;
    });

    /// <summary>
    /// Джоба провалена окончательно (кап попыток) → failed. <paramref name="note"/> —
    /// человекочитаемое решение «почему не ретраим» (видимость в UI).
    /// </summary>
    public void Fail(string jobId, string error, int attempts, string? note = null) => Mutate(jobId, job =>
    {
        job.Status = BackgroundJobStatus.Failed;
        job.Attempts = attempts;
        job.LastError = error;
        job.RetryNote = note;
        job.CooldownUntil = null;
        job.UpdatedAt = DateTimeOffset.UtcNow;
        return true;
    });

    /// <summary>
    /// Вернуть джобу в очередь (queued). <paramref name="countAttempt"/> — учесть
    /// попытку (кулдаун после отказа); false — отмена/нет ёмкости (попытка не тратится).
    /// <paramref name="note"/> — человекочитаемое решение «почему повтор» (видимость в UI).
    /// </summary>
    public void Requeue(string jobId, bool countAttempt, TimeSpan? cooldown, string? error, string? note = null) =>
        Mutate(jobId, job =>
        {
            job.Status = BackgroundJobStatus.Queued;
            if (countAttempt)
            {
                job.Attempts++;
            }

            job.CooldownUntil = cooldown is null ? null : DateTimeOffset.UtcNow + cooldown.Value;
            job.LastError = error;
            job.RetryNote = note;
            job.UpdatedAt = DateTimeOffset.UtcNow;
            return true;
        });

    /// <summary>
    /// Отменить джобу в очереди (queued → cancelled). Идущая джоба доводится
    /// до конца (отмена не прерывает LLM-вызов); done/failed/cancelled — false.
    /// </summary>
    public bool Cancel(string jobId) => Mutate(jobId, job =>
    {
        if (job.Status != BackgroundJobStatus.Queued)
        {
            return false;
        }

        job.Status = BackgroundJobStatus.Cancelled;
        job.CooldownUntil = null;
        job.UpdatedAt = DateTimeOffset.UtcNow;
        return true;
    });

    /// <summary>
    /// #117: shutdown — отменить ИДУЩУЮ джобу (running → cancelled), не ре-энqueue'ить.
    /// В отличие от пользовательского <see cref="Cancel"/> (только queued), этот вызывается
    /// раннером при отмене токена RunAsync: POST мог уже уйти, и ре-энqueue означал бы
    /// повторную отправку при перезапуске. Намерение поднимет приёмщик на рестарте.
    /// Прочие статусы — no-op.
    /// </summary>
    public void CancelRunning(string jobId) => Mutate(jobId, job =>
    {
        if (job.Status != BackgroundJobStatus.Running)
        {
            return false;
        }

        job.Status = BackgroundJobStatus.Cancelled;
        job.CooldownUntil = null;
        job.UpdatedAt = DateTimeOffset.UtcNow;
        return true;
    });

    /// <summary>
    /// Ретрай проваленной джобы (failed → queued, попытки/ошибка/кулдаун/заметка
    /// сброшены). Прочие статусы — false.
    /// </summary>
    public bool Retry(string jobId) => Mutate(jobId, job =>
    {
        if (job.Status != BackgroundJobStatus.Failed)
        {
            return false;
        }

        job.Status = BackgroundJobStatus.Queued;
        job.Attempts = 0;
        job.LastError = null;
        job.RetryNote = null;
        job.CooldownUntil = null;
        job.UpdatedAt = DateTimeOffset.UtcNow;
        return true;
    });

    /// <summary>Снимок всех джоб (для UI/дашборда).</summary>
    public IReadOnlyList<BackgroundJob> List()
    {
        lock (_gate)
        {
            return _jobs.ToList();
        }
    }

    public BackgroundJob? Get(string jobId)
    {
        lock (_gate)
        {
            return _jobs.Find(job => job.Id == jobId);
        }
    }

    private bool Mutate(string jobId, Func<BackgroundJob, bool> mutate)
    {
        bool changed;
        lock (_gate)
        {
            var job = _jobs.Find(candidate => candidate.Id == jobId);
            if (job is null)
            {
                return false;
            }

            changed = mutate(job);
        }

        if (changed)
        {
            SafeEvents.Invoke(Changed);
        }

        return changed;
    }
}
