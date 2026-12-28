namespace Shoggoth.Core.Agents;

/// <summary>
/// Детектор лупов по итерациям (LOOP_GUARD.md §3; терминология QP: итерация =
/// один виток цикла = одно сообщение ассистента + его tool-вызовы, ход = серия
/// между сообщением юзера и финальным ответом). Скоринг двух независимых каналов:
/// «запрос» (tool-вызов предыдущей итерации повторён) и «ответ» (tool-результат
/// предыдущей итерации повторён). +1 за каждый повтор, затухание -1 за две
/// итерации подряд, где и запрос и ответ отличаются (пол на 0). Эскалация:
/// предупреждение на <see cref="WarnThreshold"/>, остановка на <see cref="StopThreshold"/>.
///
/// Чистый и детерминированный: не знает про разговор, сессию и LLM — только хеши
/// и пороги. Текст предупреждения и доклада начальнику строит вызывающий
/// (супервайзер), детектор лишь сообщает действие и счёт.
/// </summary>
public sealed class LoopDetector
{
    public LoopDetector(int warnThreshold, int stopThreshold)
    {
        WarnThreshold = warnThreshold;
        StopThreshold = stopThreshold;
    }

    /// <summary>Порог предупреждения (инжект сообщения в разговор).</summary>
    public int WarnThreshold { get; }

    /// <summary>Порог остановки (отмена хода + доклад начальнику).</summary>
    public int StopThreshold { get; }

    /// <summary>Текущий штрафной счёт.</summary>
    public int Score { get; private set; }

    private string? _lastCallsHash;
    private string? _lastResultsHash;
    private int _cleanStreak;
    private int _lastWarnedScore;

    /// <summary>Действие, которое должно выполниться после observations.</summary>
    public LoopDetectorAction Action { get; private set; } = LoopDetectorAction.None;

    /// <summary>
    /// Наблюдение одной итерации. <paramref name="callsHash"/> — хеш набора
    /// tool-вызовов этой итерации (имя+аргументы), <paramref name="resultsHash"/> —
    /// хеш наборов tool-результатов. Null-канал (нет вызовов/результатов) не
    /// штрафуется и не считается чистым.
    /// </summary>
    public void Observe(string? callsHash, string? resultsHash)
    {
        var callRepeat = callsHash is not null && callsHash == _lastCallsHash;
        var resultRepeat = resultsHash is not null && resultsHash == _lastResultsHash;
        var bothDiffer = callsHash is not null && resultsHash is not null
                         && !callRepeat && !resultRepeat;

        var delta = 0;
        if (callRepeat) delta++;
        if (resultRepeat) delta++;

        if (bothDiffer)
        {
            _cleanStreak++;
            if (_cleanStreak >= 2)
            {
                Score = Math.Max(0, Score - 1);
                _cleanStreak = 0;
            }
        }
        else
        {
            _cleanStreak = 0;
        }

        Score = Math.Max(0, Score + delta);

        _lastCallsHash = callsHash;
        _lastResultsHash = resultsHash;

        // Счёт ушёл ниже порога предупреждения — цикл эскалации начинается
        // заново: следующий рост до порога снова даст предупреждение. Без сброса
        // «пересечение порога» после затухания молча пропускалось бы (старый
        // _lastWarnedScore требовал бы ещё +5 поверх уже пройденного).
        if (Score < WarnThreshold)
        {
            _lastWarnedScore = 0;
        }

        // Эскалация: предупреждение при пересечении порога и далее каждые 5 баллов;
        // остановка при пересечении stop-порога. «Пересечение» = счёт достиг порога,
        // а на этом уровне ещё НЕ предупреждали (_lastWarnedScore < порога): иначе
        // восстановленный счёт, равный порогу, триггерил бы warn на первой же
        // итерации (Restore обещает «только после новых +5»), а осмотр на пороге
        // спамил бы предупреждением каждую итерацию, пока счёт не уйдёт ниже.
        // Условие равенства важно и для порогов < 5: там на пересечении
        // Score - 0 < 5, и ветка «каждые 5 баллов» пересечение не поймал бы.
        // Для порогов >= 5 пересечение покрыто и той и другой веткой
        // (_lastWarnedScore сброшен в 0 при счёте ниже порога, поэтому
        // Score - 0 >= 5 в точке пересечения).
        Action = LoopDetectorAction.None;
        if (Score >= StopThreshold)
        {
            Action = LoopDetectorAction.Stop;
        }
        else if (Score >= WarnThreshold
            && ((Score == WarnThreshold && _lastWarnedScore < WarnThreshold)
                || Score - _lastWarnedScore >= 5))
        {
            Action = LoopDetectorAction.Warn;
            _lastWarnedScore = Score;
        }
    }

    /// <summary>Сброс состояния (новый ход / компакция).</summary>
    public void Reset()
    {
        Score = 0;
        _lastCallsHash = null;
        _lastResultsHash = null;
        _cleanStreak = 0;
        _lastWarnedScore = 0;
        Action = LoopDetectorAction.None;
    }

    /// <summary>
    /// Восстановить накопленный счёт из истории (LOOP_GUARD.md §7): вызывается
    /// на старте хода, чтобы штраф переживал компакцию и рестарт хоста.
    /// Эскалация считается от восстановленного счёта: предупреждение — только
    /// после новых +5 (иначе восстановленный счёт сразу триггерил бы warn на
    /// первой же итерации). Вызывающий клампит счёт ниже <see cref="StopThreshold"/>.
    /// </summary>
    public void Restore(int score)
    {
        Score = Math.Max(0, score);
        _lastWarnedScore = Score;
    }
}

/// <summary>Действие детектора лупов после наблюдения итерации.</summary>
public enum LoopDetectorAction
{
    /// <summary>Ничего не делать.</summary>
    None,

    /// <summary>Инжектировать предупреждение в разговор.</summary>
    Warn,

    /// <summary>Отменить ход и доложить начальнику.</summary>
    Stop,
}