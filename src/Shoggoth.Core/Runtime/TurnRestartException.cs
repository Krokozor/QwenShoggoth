namespace Shoggoth.Core.Runtime;

/// <summary>
/// Причина перезапуска хода «выйти из цикла и перезайти» (генерализованный
/// overflow-retry, LOOP_GUARD.md §4). Единый механизм для всех ситуаций, когда
/// текущий <c>RunAsync</c> нужно прервать, выполнить восстановление и запустить
/// цикл заново со свежим request: переполнение контекста (400 или проактивный
/// бюджет-гард), и в будущем — любые другие «перезайти, если …».
/// </summary>
public enum TurnRestartReason
{
    /// <summary>Сервер отклонил запрос с «context exceeded» (400).</summary>
    ContextOverflow,

    /// <summary>Проактивный бюджет-гард на границе итерации: контекст переполнен.</summary>
    BudgetExceeded,
}

/// <summary>
/// Сигнал «выйти из цикла и перезайти» с причиной. Бросается изнутри хода
/// (например, бюджет-гард в пер-итерационном хуке) и ловится единым диспетчером
/// восстановления в <c>AgentSupervisor</c>, который по <see cref="Reason"/>
/// выполняет восстановление (компакция + rebuild) и перезапускает цикл.
/// </summary>
public sealed class TurnRestartException(TurnRestartReason reason)
    : Exception($"перезапуск хода: {reason}")
{
    public TurnRestartReason Reason { get; } = reason;
}