using System.Text.Json;
using Shoggoth.Core.Events;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Storage;

namespace Shoggoth.Core.Background;

/// <summary>
/// Единая точка входа в подсистему фоновых джоб (BACKGROUND_JOBS.md): постановка,
/// чтение и управление (отмена/ретрай/пауза). Очередь, раннер и реестр типов —
/// внутренности подсистемы; внешний код (UI, API, триггеры) работает только
/// через этот фасад. Выход наружу — applier'ы типов (<see cref="IBackgroundJobType"/>),
/// события job.* и нотификации раннера.
/// </summary>
public sealed class BackgroundJobs
{
    private readonly BackgroundJobQueue _queue;
    private readonly BackgroundJobRunner _runner;
    private readonly BackgroundJobTypeRegistry _types;
    private readonly IEventLog _events;

    public BackgroundJobs(
        BackgroundJobQueue queue,
        BackgroundJobRunner runner,
        BackgroundJobTypeRegistry types,
        IEventLog events)
    {
        _queue = queue;
        _runner = runner;
        _types = types;
        _events = events;
    }

    /// <summary>Реестр типов (вкладка настроек: список типов + опции по типу).</summary>
    public BackgroundJobTypeRegistry Types => _types;

    /// <summary>Очередь изменилась (enqueue/complete/cancel/retry) — для live-UI.</summary>
    public event Action? Changed
    {
        add => _queue.Changed += value;
        remove => _queue.Changed -= value;
    }

    /// <summary>
    /// Поставить джобу в очередь (событие job.queued). Неизвестный тип —
    /// <see cref="ArgumentException"/>: отказ на постановке, а не в ране.
    /// </summary>
    public BackgroundJob Enqueue(
        string type,
        string payloadJson,
        IReadOnlyList<BackgroundJobStep>? steps = null)
    {
        if (_types.Find(type) is null)
        {
            throw new ArgumentException($"Неизвестный тип фоновой джобы: {type}", nameof(type));
        }

        return _runner.Enqueue(type, payloadJson, steps);
    }

    /// <summary>Все джобы (UI/дашборд).</summary>
    public IReadOnlyList<BackgroundJob> List() => _queue.List();

    /// <summary>Одна джоба по id.</summary>
    public BackgroundJob? Get(string jobId) => _queue.Get(jobId);

    /// <summary>
    /// Отменить джобу в очереди (событие job.cancelled). Идущая джоба доводится
    /// до конца (отмена не прерывает LLM-вызов); done/failed/cancelled — false.
    /// </summary>
    public bool Cancel(string jobId)
    {
        if (!_queue.Cancel(jobId))
        {
            return false;
        }

        Emit(DomainEventTypes.JobCancelled, jobId);
        return true;
    }

    /// <summary>
    /// Ретрай проваленной джобы (failed → queued, попытки/ошибка сброшены;
    /// событие job.queued). Прочие статусы — false.
    /// </summary>
    public bool Retry(string jobId)
    {
        if (!_queue.Retry(jobId))
        {
            return false;
        }

        Emit(DomainEventTypes.JobQueued, jobId);
        return true;
    }

    /// <summary>
    /// Пауза: раннер перестаёт брать новые джобы (идущие доводятся до конца).
    /// Состояние в памяти — не персистится (рестарт хоста → очередь активна).
    /// </summary>
    public void Pause() => _queue.Paused = true;

    /// <summary>Возобновить взятие джоб после паузы.</summary>
    public void Resume() => _queue.Paused = false;

    /// <summary>Очередь на паузе?</summary>
    public bool IsPaused => _queue.Paused;

    /// <summary>Цикл исполнения (Host-сервис крутит его для активного проекта).</summary>
    public Task RunAsync(CancellationToken cancellationToken) => _runner.RunAsync(cancellationToken);

    /// <summary>Событие в журнал (форма payload'а — как у событий раннера).</summary>
    private void Emit(string type, string jobId)
    {
        var job = _queue.Get(jobId);
        _events.Append(new DomainEvent
        {
            Type = type,
            PayloadJson = JsonSerializer.Serialize(
                new { job = jobId, jobType = job?.Type, detail = (string?)null },
                DomainJson.Options),
            Actor = Actors.Background,
        });
    }
}