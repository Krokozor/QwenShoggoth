namespace Shoggoth.Core.Tools.Shell;

/// <summary>Дочерний процесс: pid + имя образа (для репорта агенту).</summary>
public sealed record ChildProcessInfo(int Pid, string Name);

/// <summary>Результат синхронного запуска команды.</summary>
/// <param name="ExitCode">Код выхода процесса (-1 — не получен).</param>
/// <param name="Output">stdout.</param>
/// <param name="Error">stderr.</param>
/// <param name="TimedOut">Истёк таймаут; процесс-дерево убито.</param>
/// <param name="PartialOutput">Что успело собраться к моменту таймаута («сколько успело» — ценная диагностика).</param>
public sealed record ShellRunResult(
    int ExitCode,
    string Output,
    string Error,
    bool TimedOut = false,
    string? PartialOutput = null)
{
    public string Combined => string.IsNullOrWhiteSpace(Error) ? Output : Output + "\n" + Error;
}

/// <summary>
/// Запуск процессов для shell-тулзы (DESIGN.md §18). Реализация — Infrastructure
/// (ProcessSupport: tree-kill, grace-чтение пайпов); домен и тулзы знают только
/// этот интерфейс — тот же приём, что у IGitService.
/// </summary>
public interface IShellService
{
    /// <summary>
    /// Синхронный запуск: cmd.exe /c либо powershell -EncodedCommand (кавычки и
    /// не-ASCII безопасны по построению). Таймаут → kill дерева + partial output;
    /// timeoutSeconds &lt;= 0 → без таймаута (ждать сколько нужно).
    /// Внешняя отмена → kill дерева + OperationCanceledException (работает
    /// всегда, в том числе при timeoutSeconds &lt;= 0).
    /// onOutput (TOOL_VISIBILITY волна 3) — живой стрим stdout/stderr чанками
    /// по мере чтения пайпов; вызывается из потоков чтения (поток-безопасность —
    /// на потребителе). Null — стрим не нужен.
    /// isBuild — сборка или тесты. В последовательном режиме ожидание слота
    /// отменяется тем же токеном и не расходует таймаут самой команды.
    /// </summary>
    Task<ShellRunResult> RunAsync(
        string workDir,
        string command,
        ShellInterpreter interpreter,
        int timeoutSeconds,
        CancellationToken cancellationToken = default,
        Action<string>? onOutput = null,
        bool isBuild = false);

    /// <summary>
    /// Detach-запуск: БЕЗ stdio-пайпов (дочерний, унаследовавший пайп, удержал бы
    /// wait), вывод — редиректом в logPath внутри командной строки. Процесс живёт
    /// после хода; возвращает Process (владелец трекает выход) и путь к логу.
    /// </summary>
    Task<(System.Diagnostics.Process Process, string LogPath)> StartDetachedAsync(
        string workDir,
        string command,
        ShellInterpreter interpreter,
        string logPath,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Живые дочерние процессы данного pid (WMI, best-effort): для паттерна
    /// «start» — shell-обёртка вышла сразу, а потомок (игра, сервер) жив.
    /// При любой проблеме возвращает пустой список (исключений не бросает).
    /// </summary>
    Task<IReadOnlyList<ChildProcessInfo>> FindLiveChildrenAsync(
        int parentPid,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Убить деревья процессов, чья командная строка ссылается на любой из
    /// путей (сироты с потерянным реестром detach-процессов: cmd-обёртка
    /// держит редирект лога в командной строке, потомки унаследовали хендл).
    /// Один CIM-запрос на весь список; best-effort: при любой проблеме — 0,
    /// исключений нет. Возвращает число убитых процессов.
    /// </summary>
    Task<int> KillProcessesReferencingAsync(
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken = default);
}