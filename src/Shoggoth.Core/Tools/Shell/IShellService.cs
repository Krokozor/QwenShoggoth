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
    /// не-ASCII безопасны по построению). Таймаут → kill дерева + partial output.
    /// Внешняя отмена → kill дерева + OperationCanceledException.
    /// </summary>
    Task<ShellRunResult> RunAsync(
        string workDir,
        string command,
        string interpreter,
        int timeoutSeconds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Detach-запуск: БЕЗ stdio-пайпов (дочерний, унаследовавший пайп, удержал бы
    /// wait), вывод — редиректом в logPath внутри командной строки. Процесс живёт
    /// после хода; возвращает Process (владелец трекает выход) и путь к логу.
    /// </summary>
    Task<(System.Diagnostics.Process Process, string LogPath)> StartDetachedAsync(
        string workDir,
        string command,
        string interpreter,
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
}