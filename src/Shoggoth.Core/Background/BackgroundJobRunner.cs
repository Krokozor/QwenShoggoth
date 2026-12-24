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
/// Исполнитель фоновых джоб (BACKGROUND_QUEUE.md §7): тянет джобы из очереди,
/// резолвит endpoint из разрешённого списка типа, выполняет цепочку шагов (LLM-вызовы
/// через <see cref="SlotManager"/> с наименьшим приоритетом слотов), применяет результат.
///
/// Приоритет внутри слота: <see cref="BackgroundSlotPriority"/> (ниже дефолта агентов — 0),
/// поэтому джобы уступают агентам и подбирают только свободную ёмкость. Механика
/// агентов не меняется (§5.2): «передача слота в бэклог» — через очередь приоритетов.
///
/// Отказ: ре-энqueue с растущим кулдауном (<see cref="BackgroundJobOptions.RetryCooldownSeconds"/>
/// × номер попытки), кап попыток (<see cref="BackgroundJobOptions.MaxAttempts"/>) → Failed.
/// Ретраим только временные сбои (#109 обрыв связи, повторяемый HTTP-статус по
/// <see cref="TurnRetryPolicy"/>); подтверждённый отказ (#118 local_engine_failed, 4xx)
/// и неизвестные ошибки не ретраим. «Нет доступного endpoint'а» — НЕ попытка (джоба ждёт).
/// Отмена (shutdown) — джоба отменяется, не ре-энqueue'ится (#117).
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

            // #112: пауза могла прийти, пока ждали семафор (исполнитель был занят) —
            // перепроверяем перед выдачей, иначе джоба стартует на паузе.
            if (_queue.Paused)
            {
                semaphore.Release();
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

            BackgroundJob? job;
            try
            {
                job = _queue.TryDequeue(IsRunnable);
            }
            catch (Exception)
            {
                // TryDequeue теперь чисто in-memory и бросить не должен, но страховка
                // остаётся (аудит 2026-12-23 #108): неожиданный сбой не должен
                // останавливать ВЕСЬ цикл выдачи — отпускаем семафор и продолжаем опрос.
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
        ServerEndpoint? endpoint = null; // для политики ретрая в catch (#118)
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
                    job.LastError,
                    note: "ожидание свободного endpoint'а в разрешённом списке (попытка не тратится)");
                return;
            }

            var (resolvedEndpoint, client) = resolved.Value;
            endpoint = resolvedEndpoint;
            Emit(DomainEventTypes.JobStarted, job, endpoint.Id);

            var previous = "";
            for (var i = 0; i < job.Steps.Count; i++)
            {
                var prompt = type.BuildPrompt(job, i, job.Steps[i], previous, options);
                previous = await CompleteAsync(client, endpoint.Model, options.SystemPrompt, prompt, cancellationToken);
                try
                {
                    Emit(DomainEventTypes.JobStepDone, job, $"шаг {i + 1}/{job.Steps.Count} на {endpoint.Id}");
                }
                catch (Exception)
                {
                    // Событие step_done — диагностическое: сбой записи журнала не должен
                    // терять уже сгенерированный ответ (ApplyAsync ниже), ответ в `previous`.
                }
            }

            await type.ApplyAsync(job, previous, endpoint.Id, cancellationToken);
            _queue.Complete(job.Id);
            Emit(DomainEventTypes.JobDone, job, null);
        }
        catch (SlotRejectedException ex)
        {
            // Подтверждённый отказ слота до отправки POST — повтор не требуется.
            _queue.Fail(job.Id, ex.Message, job.Attempts + 1,
                note: "подтверждённый отказ слота до отправки — повтор не требуется");
            Emit(DomainEventTypes.JobFailed, job, ex.Message);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // #117: shutdown — НЕ ре-энqueue'им: POST мог уже уйти, и перезапуск
            // отправил бы его повторно. Намерение поднимет приёмщик на рестарте.
            _queue.CancelRunning(job.Id);
        }
        catch (Exception ex)
        {
            var (retry, reason) = ClassifyFailure(ex, endpoint);
            if (retry)
            {
                // Временный сбой (#109 обрыв связи либо повторяемый HTTP-статус по
                // TurnRetryPolicy) → ре-энqueue с растущим кулдауном и капом попыток.
                var attempts = job.Attempts + 1;
                if (attempts >= _options.MaxAttempts)
                {
                    _queue.Fail(job.Id, ex.Message, attempts,
                        note: $"исчерпан кап попыток ({attempts}/{_options.MaxAttempts}) — {reason}");
                    Emit(DomainEventTypes.JobFailed, job,
                        $"исчерпан кап попыток ({attempts}/{_options.MaxAttempts}): {ex.Message}");
                }
                else
                {
                    var cooldown = TimeSpan.FromSeconds(_options.RetryCooldownSeconds * attempts);
                    _queue.Requeue(job.Id, countAttempt: true, cooldown, ex.Message,
                        note: $"повтор через {cooldown.TotalSeconds:F0}с (попытка {attempts}/{_options.MaxAttempts}) — {reason}");
                    Emit(DomainEventTypes.JobRequeued, job,
                        $"попытка {attempts}/{_options.MaxAttempts} через {cooldown.TotalSeconds:F0}с: {reason}");
                }
            }
            else
            {
                // Подтверждённый отказ (#118 local_engine_failed, 4xx) или неизвестная
                // ошибка — НЕ ретраим. Бэклог рантаймовый: краш убивает джобу,
                // незакрытые намерения ре-энqueue'ит приёмщик (§7).
                _queue.Fail(job.Id, ex.Message, job.Attempts + 1, note: $"не ретраим — {reason}");
                Emit(DomainEventTypes.JobFailed, job, $"не ретраим ({reason}): {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Классификация отказа джобы: ретраить ли и почему — единый источник правды для
    /// решения раннера и заметки в UI (#109/#118). Connection-level сбои ретраим
    /// (запрос мог не дойти до сервера); HTTP-статусы — по политике хода агента
    /// <see cref="TurnRetryPolicy"/> (all_slots_busy и 5xx повторяемы, local_engine_failed
    /// и 4xx — нет). Всё прочее (баги, неизвестные ошибки) — не ретраим.
    /// </summary>
    private static (bool Retry, string Reason) ClassifyFailure(Exception ex, ServerEndpoint? endpoint)
    {
        // LlmStreamErrorException наследует HttpRequestException, но это явный отказ
        // движка в уже открытом стриме — повтор означал бы вторую генерацию (#109).
        if (ex is LlmStreamErrorException)
        {
            return (false, "явный отказ движка в стриме — повтор означал бы вторую генерацию");
        }

        if (ex is HttpRequestException or IOException or LlmStreamTimeoutException or LlmStreamTruncatedException)
        {
            return (true, "обрыв связи — запрос мог не дойти до сервера");
        }

        if (endpoint is not null && TurnRetryPolicy.IsRetryable(ex, endpoint))
        {
            return (true, "повторяемый ответ шлюза (all_slots_busy / 5xx)");
        }

        return ex is LlmHttpStatusException http
            ? (false, $"отказ сервера HTTP {http.StatusCode} — политикой ретраев не предусмотрен")
            : (false, "неизвестная ошибка — политикой ретраев не предусмотрен");
    }

    private static async Task<string> CompleteAsync(
        ILlmClient client,
        string? model,
        string systemPrompt,
        string prompt,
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
            Model = string.IsNullOrWhiteSpace(model) ? null : model,
            Temperature = 0.4,
            MaxTokens = 4096,
            NoNetworkRetry = true, // #109: ретраит очередь, не клиент.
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
