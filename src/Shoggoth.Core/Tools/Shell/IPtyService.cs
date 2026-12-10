using Shoggoth.Core.Agents;

namespace Shoggoth.Core.Tools.Shell;

/// <summary>
/// Интерактивные процессы на псевдоконсоли (Windows ConPTY, DESIGN.md §18):
/// «настоящий терминал» — ReadConsole («нажмите любую клавишу»), stdin-промпты,
/// TUI. Обычные пайпы shell этого не дают — поэтому отдельный сервис.
/// Реализация — Infrastructure (P/Invoke); домен знает только интерфейс.
///
/// Владельческая модель (волна 5, W5-3): каждая сессия закреплена за агентом,
/// запустившим её; Send/ReadNew проверяют владельца — чужой pid чужому агенту
/// не читается и не печатается (иначе агент A читает/ломает терминал агента B).
/// </summary>
public interface IPtyService
{
    /// <summary>
    /// Запустить командную строку на псевдоконсоли; вывод экрана — в logPath
    /// (создаётся/перезаписывается). Возвращает pid и путь к логу.
    /// </summary>
    Task<(int Pid, string LogPath)> StartAsync(
        string commandLine,
        string workingDir,
        string logPath,
        AgentId owner,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Напечатать байты в терминал процесса (ввод PTY). Ошибка — InvalidOperationException
    /// (процесс не найден / завершился / ввод невозможен / pid чужого агента).
    /// </summary>
    void Send(int pid, AgentId owner, byte[] bytes);

    /// <summary>
    /// Новый вывод с момента предыдущего ReadNew (курсор per-pid внутри сервиса;
    /// диалоговый цикл REPL самовыравнивается: send → read → send → read).
    /// Пустая строка — ничего нового. Максимум maxBytes за вызов.
    /// Многобайтовые UTF-8 последовательности на границе чанка буферизуются
    /// (кириллица не рвётся — W5-2). Мёртвая сессия читается как обычная
    /// (финальный вывод), пока не убрана очисткой мёртвых сессий.
    /// Ошибка — InvalidOperationException (не найден / чужой агент).
    /// </summary>
    string ReadNew(int pid, AgentId owner, int maxBytes);

    /// <summary>
    /// Жив ли PTY-процесс (проверяется живость процесса, а не членство в словаре —
    /// W5-1: иначе детект мгновенного краша в pty_start мёртв). Мёртвая сессия
    /// удаляется и диспоузится (хендлы не текут).
    /// </summary>
    bool IsRunning(int pid);

    /// <summary>
    /// Убрать все мёртвые сессии (хендлы/логи) — вызывается фоновым сервисом
    /// Host периодически, чтобы сессии, до которых агент больше не обращается,
    /// не текли вечно (W5-1).
    /// </summary>
    void CleanupDeadSessions();
}