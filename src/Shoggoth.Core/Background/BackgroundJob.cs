namespace Shoggoth.Core.Background;

/// <summary>
/// Статус фоновой джобы (docs/internal/plans/BACKGROUND_QUEUE.md §7).
/// Queued → Running → Done | Failed | Cancelled; при отказе Running → Queued (ре-энqueue
/// с кулдауном) до капа попыток, затем Failed. Failed → Queued — ручной ретрай (фасад
/// <see cref="BackgroundJobs"/>). Бэклог — рантайм-данные (не персистятся): при
/// рестарте очередь пуста, незакрытые намерения ре-энqueue'ит приёмщик.
/// </summary>
public enum BackgroundJobStatus
{
    Queued,
    Running,
    Done,
    Failed,
    Cancelled,
}

/// <summary>
/// Один шаг джобы = один LLM-вызов. Цепочка шагов: выход шага N входит в шаг N+1
/// (вход первого шага — payload). v1: один шаг на джобу; схема допускает несколько.
/// </summary>
public sealed class BackgroundJobStep
{
    /// <summary>Инструкция пользователя («реинтерпретируй развёрнуто», …).</summary>
    public string Instruction { get; set; } = "";
}

/// <summary>
/// Фоновая джоба — единица «хвостовой» очереди низкоприоритетных операций
/// (BACKGROUND_QUEUE.md §7). Рантайм-данные: живёт в памяти очереди, при рестарте
/// не переживает (бэклог не персистится; незакрытые намерения ре-энqueue'ит приёмщик).
/// </summary>
public sealed class BackgroundJob
{
    /// <summary>Короткий id («bg-0001»); счётчик — в памяти очереди (с рестарта с нуля).</summary>
    public required string Id { get; init; }

    /// <summary>Id типа джобы (реестр <see cref="IBackgroundJobType"/>), напр. «kanban-beautify».</summary>
    public required string Type { get; init; }

    /// <summary>Полезная нагрузка типа (JSON): для бьютифая — cardId/instruction/reroll/baseVersion.</summary>
    public string PayloadJson { get; set; } = "{}";

    /// <summary>Упорядоченная цепочка LLM-вызовов (выход предыдущего → вход следующего).</summary>
    public List<BackgroundJobStep> Steps { get; set; } = [];

    public BackgroundJobStatus Status { get; set; } = BackgroundJobStatus.Queued;

    /// <summary>Число попыток исполнения (кап — <see cref="BackgroundJobOptions.MaxAttempts"/>).</summary>
    public int Attempts { get; set; }

    /// <summary>Не раньше этого момента джобу можно брать снова (кулдаун после отказа).</summary>
    public DateTimeOffset? CooldownUntil { get; set; }

    /// <summary>Последняя ошибка (видимость в UI/журнале).</summary>
    public string? LastError { get; set; }

    /// <summary>
    /// Человекочитаемое решение последнего перехода отказа: почему джобу поставили
    /// на повтор (и когда), а почему не ретронули (подтверждённый отказ / неизвестная
    /// ошибка / исчерпан кап). Рантайм-видимость для UI — не персистится. Сбрасывается
    /// ручным <see cref="BackgroundJobQueue.Retry"/>.
    /// </summary>
    public string? RetryNote { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? UpdatedAt { get; set; }
}
