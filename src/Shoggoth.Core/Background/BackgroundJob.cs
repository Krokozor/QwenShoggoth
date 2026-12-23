namespace Shoggoth.Core.Background;

/// <summary>
/// Статус фоновой джобы (docs/internal/plans/BACKGROUND_JOBS.md).
/// Queued → Running → Done | Failed | Cancelled; при отказе Running → Queued (ре-энqueue
/// с кулдауном) до капа попыток, затем Failed — но только до первой успешной генерации:
/// при частичном прогрессе (CompletedSteps > 0 или идущая отправка) ре-энqueue уходит
/// в Unknown вместо Queued (иначе повтор сгенерировал бы уже сделанную работу).
/// Failed → Queued — ручной ретрай (фасад <see cref="BackgroundJobs"/>).
/// Unknown — частичный прогресс / исход отправки неизвестен (ручное решение).
/// </summary>
public enum BackgroundJobStatus
{
    Queued,
    Running,
    Done,
    Failed,
    Cancelled,
    Unknown,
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
/// (BACKGROUND_JOBS.md). Живёт в data/background/, переживает рестарты.
/// </summary>
public sealed class BackgroundJob
{
    /// <summary>Короткий id («bg-0001»); счётчик восстанавливается с очереди.</summary>
    public required string Id { get; init; }

    /// <summary>Id типа джобы (реестр <see cref="IBackgroundJobType"/>), напр. «kanban-beautify».</summary>
    public required string Type { get; init; }

    /// <summary>Полезная нагрузка типа (JSON): для бьютифая — taskId/baseVersionId/selection.</summary>
    public string PayloadJson { get; set; } = "{}";

    /// <summary>Упорядоченная цепочка LLM-вызовов (выход предыдущего → вход следующего).</summary>
    public List<BackgroundJobStep> Steps { get; set; } = [];

    public BackgroundJobStatus Status { get; set; } = BackgroundJobStatus.Queued;

    /// <summary>Индекс адресной генерации, отправка которой началась без известного результата.</summary>
    public int? DispatchingStep { get; set; }

    /// <summary>
    /// Число завершённых шагов (точка расширения к многошаговым джобам и основа
    /// краш-безопасности): частичный прогресс (> 0) не даёт молча ре-энqueue'ить
    /// джобу — <see cref="BackgroundJobQueue.Requeue"/> при таком прогрессе уходит
    /// в <see cref="BackgroundJobStatus.Unknown"/> (ручная проверка), а не в Queued
    /// (повтор сгенерировал бы уже сделанную работу). Null трактуется как 0
    /// (старые персист-записи до поля).
    /// </summary>
    public int? CompletedSteps { get; set; }

    /// <summary>Число попыток исполнения (кап — <see cref="BackgroundJobOptions.MaxAttempts"/>).</summary>
    public int Attempts { get; set; }

    /// <summary>Не раньше этого момента джобу можно брать снова (кулдаун после отказа).</summary>
    public DateTimeOffset? CooldownUntil { get; set; }

    /// <summary>Последняя ошибка (видимость в UI/журнале).</summary>
    public string? LastError { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? UpdatedAt { get; set; }
}
