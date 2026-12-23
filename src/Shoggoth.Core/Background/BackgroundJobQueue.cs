using Shoggoth.Core.Events;

namespace Shoggoth.Core.Background;

/// <summary>
/// Очередь фоновых джоб (BACKGROUND_JOBS.md волна 1): потокобезопасный снимок в
/// памяти + write-through в <see cref="IBackgroundJobStore"/>. Единственный
/// писатель — рантайм (§8.1).
///
/// Восстановление после рестарта: джобы в статусе Running (процесс упал, не успел
/// завершить) возвращаются в Queued — но только до первой успешной генерации. При
/// частичном прогрессе (CompletedSteps > 0 или идущая отправка) — уходят в Unknown
/// (ручная проверка), чтобы повтор не регенерировал молча уже сделанную работу.
/// </summary>
public sealed class BackgroundJobQueue
{
    private readonly IBackgroundJobStore _store;
    private readonly object _gate = new();
    private List<BackgroundJob>? _snapshot;
    private int _counter;

    /// <summary>Очередь изменилась (enqueue/complete/requeue) — для live-UI.</summary>
    public event Action? Changed;

    public BackgroundJobQueue(IBackgroundJobStore store) => _store = store;

    /// <summary>Поставить джобу в очередь (queued). Возвращает созданную карточку.</summary>
    public BackgroundJob Enqueue(string type, string payloadJson, IReadOnlyList<BackgroundJobStep>? steps = null)
    {
        BackgroundJob job;
        lock (_gate)
        {
            // Снимок читаем ДО присвоения id: ленивая загрузка восстанавливает
            // счётчик из уже занятых id (иначе после рестарта коллизия bg-0001).
            var snapshot = Snapshot;
            job = new BackgroundJob
            {
                Id = $"bg-{++_counter:D4}",
                Type = type,
                PayloadJson = payloadJson,
                Steps = steps is null ? [] : [.. steps],
            };
            snapshot.Add(job);
            _store.Save(job);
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
            var job = Snapshot.FirstOrDefault(candidate =>
                candidate.Status == BackgroundJobStatus.Queued
                && (candidate.CooldownUntil is null || candidate.CooldownUntil <= now)
                && (filter is null || filter(candidate)));
            if (job is null)
            {
                return null;
            }

            job.Status = BackgroundJobStatus.Running;
            job.UpdatedAt = now;
            try
            {
                _store.Save(job);
            }
            catch
            {
                // Аудит 2026-12-23 #108: сбой записи откатываем in-memory переход —
                // иначе джоба остаётся Running в памяти и Queued на диске, а исключение
                // роняет весь цикл выдачи (RunAsync его не ловил).
                job.Status = BackgroundJobStatus.Queued;
                throw;
            }

            return job;
        }
    }

    /// <summary>Джоба успешно завершена → done.</summary>
    public void MarkDispatch(string jobId, int step, bool started) => Mutate(jobId, job =>
    {
        job.DispatchingStep = started ? step : null;
        job.UpdatedAt = DateTimeOffset.UtcNow;
        return true;
    });

    /// <summary>
    /// Шаг завершён: инкремент <see cref="BackgroundJob.CompletedSteps"/>, снятие маркера
    /// отправки. Гард: только для Running-джобы и только если это следующий шаг к
    /// завершению (<see cref="BackgroundJob.CompletedSteps"/> == step) — защита от
    /// двойного счёта и шагов не по порядку. Вызывается раннером после CompleteAsync шага.
    /// </summary>
    internal void CompleteStep(string jobId, int step) => Mutate(jobId, job =>
    {
        if (job.Status != BackgroundJobStatus.Running || (job.CompletedSteps ?? 0) != step)
        {
            return false;
        }

        job.CompletedSteps = step + 1;
        job.DispatchingStep = null;
        job.UpdatedAt = DateTimeOffset.UtcNow;
        return true;
    });

    /// <summary>
    /// Перевод в Unknown. <paramref name="cause"/> — исходная ошибка (что именно
    /// упало), чтобы LastError/JobFailed не сводились к общему «исход отправки
    /// неизвестен» (аудит 2026-12-23 раунд 2 #6; та же причина, что у Requeue).
    /// </summary>
    public void MarkUnknown(string jobId, string? cause = null) => Mutate(jobId, job => Unknown(job, cause));

    /// <summary>
    /// Перевод в Unknown с пояснением. <paramref name="cause"/> — исходная ошибка
    /// (что именно упало), чтобы юзер видел не только «частичный прогресс», но и причину.
    /// </summary>
    private static bool Unknown(BackgroundJob job, string? cause = null)
    {
        job.Status = BackgroundJobStatus.Unknown;
        // DispatchingStep may be null (MarkUnknown without a started dispatch):
        // без гарда интерполяция `null + 1` дала бы пустое место вместо номера шага.
        var completed = job.CompletedSteps ?? 0;
        // Контекст завершённых шагов — полезен, когда в полёте следующий шаг.
        var stepsCtx = completed > 0 ? $" (выполнено {completed} из {job.Steps.Count})" : "";
        var baseMsg = job.DispatchingStep is { } started
            ? $"Исход отправки шага {started + 1} неизвестен{stepsCtx}."
            : completed > 0
                ? $"Выполнено шагов {completed} из {job.Steps.Count}. Частичный прогресс — повтор недопустим (сгенерировал бы уже сделанную работу)."
                : "Исход отправки неизвестен.";
        job.LastError = cause is null
            ? baseMsg + " Проверьте результат вручную."
            : baseMsg + $" Последняя ошибка: {cause}. Проверьте результат вручную.";
        job.CooldownUntil = null;
        // Аудит 2026-12-23: маркер устарел — исход отправки уже неизвестен,
        // джоба не «ещё отправляется». Сбрасываем ПОСЛЕ вычисления текста
        // ошибки (сообщение использует маркер для номера шага).
        job.DispatchingStep = null;
        job.UpdatedAt = DateTimeOffset.UtcNow;
        return true;
    }

    public void Complete(string jobId) => Mutate(jobId, job =>
    {
        job.Status = BackgroundJobStatus.Done;
        job.DispatchingStep = null;
        job.CompletedSteps = job.Steps.Count;
        job.CooldownUntil = null;
        job.UpdatedAt = DateTimeOffset.UtcNow;
        return true;
    });

    /// <summary>Джоба провалена окончательно (кап попыток) → failed.</summary>
    public void Fail(string jobId, string error, int attempts) => Mutate(jobId, job =>
    {
        job.Status = BackgroundJobStatus.Failed;
        job.Attempts = attempts;
        job.LastError = error;
        job.CooldownUntil = null;
        job.UpdatedAt = DateTimeOffset.UtcNow;
        return true;
    });

    /// <summary>
    /// Вернуть джобу в очередь (queued). <paramref name="countAttempt"/> — учесть
    /// попытку (кулдаун после отказа); false — отмена/нет ёмкости (попытка не тратится).
    ///
    /// Гард краш-безопасности: при частичном прогрессе (завершённый шаг
    /// <see cref="BackgroundJob.CompletedSteps"/> > 0 или идущая отправка
    /// <see cref="BackgroundJob.DispatchingStep"/>) джоба НЕ возвращается в Queued —
    /// повтор сгенерировал бы уже сделанную работу. Вместо этого → Unknown
    /// (ручная проверка). Возврат в Queued допустим только до первой успешной генерации.
    /// </summary>
    public void Requeue(string jobId, bool countAttempt, TimeSpan? cooldown, string? error) =>
        Mutate(jobId, job =>
        {
            if (job.DispatchingStep is not null || (job.CompletedSteps ?? 0) > 0)
            {
                Unknown(job, error); // сохраняем исходную ошибку в сообщении
                return true;
            }

            job.Status = BackgroundJobStatus.Queued;
            if (countAttempt)
            {
                job.Attempts++;
            }

            job.CooldownUntil = cooldown is null ? null : DateTimeOffset.UtcNow + cooldown.Value;
            job.LastError = error;
            job.UpdatedAt = DateTimeOffset.UtcNow;
            return true;
        });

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
    /// Ретрай проваленной джобы (failed → queued, попытки/ошибка/кулдаун сброшены).
    /// Прочие статусы — false.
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
        job.CooldownUntil = null;
        job.UpdatedAt = DateTimeOffset.UtcNow;
        return true;
    });

    /// <summary>Снимок всех джоб (для UI/дашборда).</summary>
    public IReadOnlyList<BackgroundJob> List()
    {
        lock (_gate)
        {
            return Snapshot.ToList();
        }
    }

    public BackgroundJob? Get(string jobId)
    {
        lock (_gate)
        {
            return Snapshot.Find(job => job.Id == jobId);
        }
    }

    private bool Mutate(string jobId, Func<BackgroundJob, bool> mutate)
    {
        bool changed;
        lock (_gate)
        {
            var job = Snapshot.Find(candidate => candidate.Id == jobId);
            if (job is null)
            {
                return false;
            }

            changed = mutate(job);
            if (changed)
            {
                _store.Save(job);
            }
        }

        if (changed)
        {
            SafeEvents.Invoke(Changed);
        }

        return changed;
    }

    /// <summary>Снимок (под _gate): ленивое чтение файла + восстановление счётчика и running→queued.</summary>
    private List<BackgroundJob> Snapshot
    {
        get
        {
            if (_snapshot is not null)
            {
                return _snapshot;
            }

            _snapshot = [.. _store.Load()];
            foreach (var job in _snapshot)
            {
                // Счётчик id — из уже занятых (иначе после рестарта коллизия bg-0001).
                if (job.Id.StartsWith("bg-", StringComparison.Ordinal)
                    && int.TryParse(job.Id[3..], out var number)
                    && number > _counter)
                {
                    _counter = number;
                }

                if (job.Status == BackgroundJobStatus.Running)
                {
                    // Частичный прогресс (завершённый шаг или идущая отправка) — Unknown
                    // (ручная проверка), а не молчаливый ре-энqueue: повтор сгенерировал
                    // бы уже сделанную работу. Queued — только до первой успешной генерации.
                    if (job.DispatchingStep is not null || (job.CompletedSteps ?? 0) > 0) Unknown(job);
                    else job.Status = BackgroundJobStatus.Queued;
                    job.UpdatedAt = DateTimeOffset.UtcNow;
                    _store.Save(job);
                }
            }

            return _snapshot;
        }
    }
}
