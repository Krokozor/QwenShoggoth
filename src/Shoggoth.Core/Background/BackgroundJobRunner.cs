using System.Text;
using System.Text.Json;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Events;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Notifications;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Storage;

namespace Shoggoth.Core.Background;

/// <summary>
/// Исполнитель фоновых джоб (BACKGROUND_JOBS.md волна 1): тянет джобы из очереди,
/// резолвит endpoint из разрешённого списка типа, выполняет цепочку шагов (LLM-вызовы
/// через <see cref="SlotManager"/> с наименьшим приоритетом слотов), применяет результат.
///
/// Приоритет внутри слота: <see cref="BackgroundSlotPriority"/> (ниже дефолта агентов — 0),
/// поэтому джобы уступают агентам и подбирают только свободную ёмкость. Механика
/// агентов не меняется (§5.2): «передача слота в бэклог» — через очередь приоритетов.
///
/// Отказ: ре-энqueue с кулдауном (<see cref="BackgroundJobOptions.RetryCooldownSeconds"/>),
/// кап попыток (<see cref="BackgroundJobOptions.MaxAttempts"/>) → Failed. «Нет доступного
/// endpoint'а» — НЕ попытка (джоба ждёт). Отмена (shutdown) — ре-энqueue без учёта попытки.
/// </summary>
public sealed class BackgroundJobRunner
{
    /// <summary>
    /// Приоритет внутри слота фоновых джоб. Дефолт агентов — 0 (директор/persistent/one-shot
    /// выше), поэтому −10 гарантирует: джоба берёт слот только когда агентам не нужно.
    /// </summary>
    public const int BackgroundSlotPriority = -10;

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    private readonly BackgroundJobQueue _queue;
    private readonly BackgroundJobTypeRegistry _registry;
    private readonly BackgroundJobOptions _options;
    private readonly SlotManager _slots;
    private readonly IEventLog _events;

    public BackgroundJobRunner(
        BackgroundJobQueue queue,
        BackgroundJobTypeRegistry registry,
        BackgroundJobOptions options,
        SlotManager slots,
        IEventLog events)
    {
        _queue = queue;
        _registry = registry;
        _options = options;
        _slots = slots;
        _events = events;
    }

    /// <summary>Очередь (для UI/API: список джоб, статусы).</summary>
    public BackgroundJobQueue Queue => _queue;

    /// <summary>Глобальный сервис нотификаций (NOTIFICATIONS.md): job.done /
    /// job.failed постятся в панель уведомлений. Опционально — ставится
    /// композиционным корнем (фабрика контейнеров).</summary>
    public NotificationService? Notifications { get; set; }

    /// <summary>Поставить джобу в очередь (событие job.queued).</summary>
    public BackgroundJob Enqueue(
        string type,
        string payloadJson,
        IReadOnlyList<BackgroundJobStep>? steps = null)
    {
        var job = _queue.Enqueue(type, payloadJson, steps);
        Emit(DomainEventTypes.JobQueued, job, null);
        return job;
    }

    /// <summary>
    /// Цикл исполнения (вызывается из Host BackgroundService). Параллельность —
    /// <see cref="BackgroundJobOptions.Concurrency"/>; очередь пустая → опрос с
    /// интервалом (кулдаун-истечение тоже обнаруживается опросом).
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        // Аудит: семафор НЕ диспозим (без using). Задачи-исполнители — fire-and-
        // forget (Task.Run с CancellationToken.None): при shutdown цикл выходит,
        // а идущие джобы всё ещё вызывают semaphore.Release() в finally. Диспоз
        // здесь дал бы ObjectDisposedException в этих finally (unobserved).
        // AvailableWaitHandle не трогаем — у SemaphoreSlim нет ресурса, диспоз
        // и так no-op, так что просто оставляем его жить до GC.
        var semaphore = new SemaphoreSlim(Math.Max(1, _options.Concurrency));

        // Стартовая авто-сверка (BACKGROUND_JOBS.md): Unknown-джобы, результат
        // которых уже сохранён, закрываются как done без повторной генерации.
        ReconcileStoredResults();

        while (!cancellationToken.IsCancellationRequested)
        {
            // Пауза (фасад BackgroundJobs.Pause): новые джобы не берём; идущие
            // доводятся до конца. Опрос — тот же интервал, что и для пустой очереди.
            if (_queue.Paused)
            {
                try
                {
                    await Task.Delay(PollInterval, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break; // shutdown
                }

                continue;
            }

            try
            {
                await semaphore.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break; // shutdown
            }

            BackgroundJob? job;
            try
            {
                job = _queue.TryDequeue(IsRunnable);
            }
            catch (Exception)
            {
                // Аудит 2026-12-23 #108: разовый сбой записи джобы (IOException хранилища)
                // не должен останавливать ВЕСЬ цикл выдачи — джоба откачена в Queued
                // внутри TryDequeue, отпускаем семафор и продолжаем опрос.
                semaphore.Release();
                try
                {
                    await Task.Delay(PollInterval, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                continue;
            }

            if (job is null)
            {
                semaphore.Release();
                try
                {
                    await Task.Delay(PollInterval, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                continue;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await ProcessJobAsync(job, cancellationToken);
                }
                catch (Exception)
                {
                    // ProcessJobAsync обрабатывает отказы сам; страховка — чтобы
                    // упавшая джоба не оставила семафор занятым навсегда.
                }
                finally
                {
                    semaphore.Release();
                }
            }, CancellationToken.None);
        }
    }

    /// <summary>
    /// Авто-сверка <see cref="BackgroundJobStatus.Unknown"/>-джоб (BACKGROUND_JOBS.md):
    /// если тип подтверждает, что результат уже сохранён (версия с этим jobId есть в
    /// истории), джоба закрывается как done — без повторной генерации и без ручной
    /// проверки. Вызывается при старте раннера (открытие проекта). Сверка не вызывает
    /// модель и не меняет данные; типы без сверки (<see cref="IBackgroundJobType.TryConfirmStoredResult"/>
    /// → null) остаются «Нужна проверка».
    /// </summary>
    private void ReconcileStoredResults()
    {
        foreach (var job in _queue.List())
        {
            if (job.Status != BackgroundJobStatus.Unknown)
            {
                continue;
            }

            var type = _registry.Find(job.Type);
            if (type is null || type.TryConfirmStoredResult(job) != true)
            {
                continue;
            }

            _queue.Complete(job.Id);
            Emit(DomainEventTypes.JobDone, job, "результат уже сохранён — авто-сверка");
        }
    }

    /// <summary>Джобу можно брать: тип зарегистрирован и включён в настройках.</summary>
    private bool IsRunnable(BackgroundJob job)
    {
        if (_registry.Find(job.Type) is null)
        {
            return true; // неизвестный тип — взять, ProcessJob пометит Failed
        }

        return _options.GetOrAddType(job.Type).Enabled;
    }

    private async Task ProcessJobAsync(BackgroundJob job, CancellationToken cancellationToken)
    {
        var type = _registry.Find(job.Type);
        if (type is null)
        {
            _queue.Fail(job.Id, $"Неизвестный тип джобы: {job.Type}", job.Attempts);
            Emit(DomainEventTypes.JobFailed, job, $"Неизвестный тип: {job.Type}");
            return;
        }

        var options = _options.GetOrAddType(job.Type);
        try
        {
            var resolved = _slots.TryResolveFromAllowed(
                options.AllowedEndpoints, BackgroundSlotPriority, "bg:" + job.Type);
            if (resolved is null)
            {
                // Нет доступного endpoint'а в разрешённом списке — ждём, попытку не тратим.
                _queue.Requeue(
                    job.Id,
                    countAttempt: false,
                    TimeSpan.FromSeconds(_options.RetryCooldownSeconds),
                    job.LastError);
                return;
            }

            var (endpoint, client) = resolved.Value;
            Emit(DomainEventTypes.JobStarted, job, endpoint.Id);

            var previous = "";
            for (var i = 0; i < job.Steps.Count; i++)
            {
                var prompt = type.BuildPrompt(job, i, job.Steps[i], previous, options);
                var step = i;
                previous = await CompleteAsync(client, endpoint.Model, options.SystemPrompt, prompt,
                    started => _queue.MarkDispatch(job.Id, step, started), cancellationToken);
                // Шаг завершён: фиксируем прогресс (CompletedSteps). При последующем
                // отказе Requeue-гард уйдёт в Unknown, а не молча перегенерит шаг.
                _queue.CompleteStep(job.Id, i);
                try
                {
                    Emit(DomainEventTypes.JobStepDone, job, $"шаг {i + 1}/{job.Steps.Count} на {endpoint.Id}");
                }
                catch (Exception)
                {
                    // Аудит 2026-12-23 #111: событие step_done — диагностическое.
                    // Сбой записи журнала не должен терять уже сгенерированный ответ
                    // (ApplyAsync ниже): шаг учтён (CompleteStep), ответ в `previous`.
                }
            }

            await type.ApplyAsync(job, previous, endpoint.Id, cancellationToken);
            _queue.Complete(job.Id);
            Emit(DomainEventTypes.JobDone, job, null);
        }
        catch (Exception ex) when (ex is UnknownGenerationException || job.DispatchingStep is not null)
        {
            // Аудит 2026-12-23 (раунд 2) #6: передаём исходную ошибку как cause —
            // иначе LastError/JobFailed получают общий «исход отправки неизвестен»
            // и юзер не видит, что именно упало.
            _queue.MarkUnknown(job.Id, ex.Message);
            Emit(DomainEventTypes.JobFailed, job, job.LastError);
        }
        catch (SlotRejectedException ex)
        {
            _queue.Fail(job.Id, ex.Message, job.Attempts + 1);
            Emit(DomainEventTypes.JobFailed, job, ex.Message);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutdown — вернуть в очередь, попытку не тратить.
            _queue.Requeue(job.Id, countAttempt: false, cooldown: null, error: job.LastError);
        }
        catch (Exception ex)
        {
            // Применение могло пройти частично (версия записана, потом ошибка):
            // сверяем до ретрая — не регенерировать уже сохранённый результат.
            if (type.TryConfirmStoredResult(job) == true)
            {
                _queue.Complete(job.Id);
                Emit(DomainEventTypes.JobDone, job, "результат уже сохранён — сверка после ошибки");
                return;
            }

            var attempts = job.Attempts + 1;
            if (attempts >= _options.MaxAttempts)
            {
                // Аудит 2026-12-23 #111: если шаг уже выполнен (CompletedSteps > 0),
                // Fail → ручной Retry регенерил бы сделанную работу. Unknown (ручная
                // проверка) — та же семантика, что у Requeue-гарда частичного прогресса.
                if ((job.CompletedSteps ?? 0) > 0)
                {
                    _queue.MarkUnknown(job.Id, ex.Message);
                    Emit(DomainEventTypes.JobFailed, job, job.LastError);
                }
                else
                {
                    _queue.Fail(job.Id, ex.Message, attempts);
                    Emit(DomainEventTypes.JobFailed, job, ex.Message);
                }
            }
            else
            {
                _queue.Requeue(
                    job.Id,
                    countAttempt: true,
                    TimeSpan.FromSeconds(_options.RetryCooldownSeconds),
                    ex.Message);
            }
        }
    }

    private static async Task<string> CompleteAsync(
        ILlmClient client,
        string? model,
        string systemPrompt,
        string prompt,
        Action<bool> markDispatch,
        CancellationToken cancellationToken)
    {
        var messages = new List<ChatMessage>();
        if (!string.IsNullOrWhiteSpace(systemPrompt))
        {
            messages.Add(new ChatMessage { Role = ChatRole.System, Content = systemPrompt });
        }

        messages.Add(new ChatMessage { Role = ChatRole.User, Content = prompt });

        var request = new LlmRequest
        {
            Messages = messages,
            MarkDispatch = markDispatch,
            Model = string.IsNullOrWhiteSpace(model) ? null : model,
            Temperature = 0.4,
            MaxTokens = 4096,
        };

        var text = new StringBuilder();
        await foreach (var chunk in client.StreamAsync(request, cancellationToken))
        {
            if (chunk.Kind == LlmChunkKind.ContentDelta)
            {
                text.Append(chunk.Text);
            }
        }

        return text.ToString();
    }

    private void Emit(string type, BackgroundJob job, string? detail)
    {
        _events.Append(new DomainEvent
        {
            Type = type,
            PayloadJson = JsonSerializer.Serialize(
                new { job = job.Id, jobType = job.Type, detail },
                DomainJson.Options),
            Actor = Actors.Background,
        });
        NotifyJob(type, job, detail);
    }

    /// <summary>NOTIFICATIONS.md: терминальные статусы джобы — в панель
    /// уведомлений (успех/провал). Промежуточные (queued/started/step) не
    /// шумим. Нотификация не роняет раннер (Post безопасен, но страхуемся).</summary>
    private void NotifyJob(string type, BackgroundJob job, string? detail)
    {
        if (Notifications is null)
        {
            return;
        }

        try
        {
            if (type == DomainEventTypes.JobDone)
            {
                Notifications.Post($"Job:{job.Type}", NotificationSeverity.Success,
                    $"Джоба «{job.Type}» завершена");
            }
            else if (type == DomainEventTypes.JobFailed)
            {
                Notifications.Post($"Job:{job.Type}", NotificationSeverity.Error,
                    $"Джоба «{job.Type}» провалилась{(string.IsNullOrEmpty(detail) ? "" : $": {detail}")}");
            }
        }
        catch
        {
            // Нотификации не должны ронять исполнение джобы.
        }
    }
}
