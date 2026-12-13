using System.Diagnostics;
using Shoggoth.Core.SelfBuild;

namespace Shoggoth.Infrastructure.SelfBuild;

/// <summary>
/// Запуск процессов через Process + ArgumentList (инъекция аргументов
/// невозможна — урок QP). Timeout → kill всего дерева + partial output
/// («сколько успело» — ценная диагностика, §16.6).
///
/// D-7 (волна 4): чтение пайпов ограничено grace-дедлайном (иначе потомок,
/// унаследовавший stdout/stderr, вешает раннер навсегда), а внешняя отмена
/// отличается от таймаута в диагнозе.
///
/// onOutputLine — живой стрим строк вывода для наблюдателей (лаунчер:
/// статус-бар тест-гейта); колбэк приходит из потоков чтения пайпов.
/// </summary>
public sealed class ProcessRunner : IProcessRunner
{
    private readonly TimeSpan _pipeReadGrace;
    private readonly Action<string>? _log;

    public ProcessRunner(TimeSpan? pipeReadGrace = null, Action<string>? log = null)
    {
        _pipeReadGrace = pipeReadGrace ?? ProcessSupport.DefaultPipeReadGrace;
        _log = log;
    }

    public async Task<ProcessResult> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        CancellationToken cancellationToken = default,
        int timeoutSeconds = 600,
        Action<string>? onOutputLine = null)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (workingDirectory is not null)
        {
            startInfo.WorkingDirectory = workingDirectory;
        }

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        _log?.Invoke($"▶ {executable} {string.Join(' ', arguments)} (cwd={workingDirectory ?? "—"})");

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            _log?.Invoke($"✗ не удалось запустить {executable}: {ex.Message}");
            return new ProcessResult(false, -1, "", $"Не удалось запустить {executable}: {ex.Message}");
        }

        var stopwatch = Stopwatch.StartNew();

        // W5-4: чтение с капом (ReadToEndAsync без капа — OOM хоста на гигантском выводе).
        // onOutputLine — живой стрим строк (лаунчер: прогресс тест-гейта): чанки
        // режутся на строки раздельно для stdout/stderr; исключения наблюдателя
        // глотает ReadCappedAsync (чтение не ломается).
        var stdoutSplitter = onOutputLine is null ? null : new ProcessSupport.LineSplitter(onOutputLine);
        var stderrSplitter = onOutputLine is null ? null : new ProcessSupport.LineSplitter(onOutputLine);
        Action<string>? stdoutChunk = stdoutSplitter is null ? null : stdoutSplitter.Feed;
        Action<string>? stderrChunk = stderrSplitter is null ? null : stderrSplitter.Feed;
        var stdoutTask = ProcessSupport.ReadCappedAsync(
            process.StandardOutput, onChunk: stdoutChunk);
        var stderrTask = ProcessSupport.ReadCappedAsync(
            process.StandardError, onChunk: stderrChunk);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            _log?.Invoke($"✗ pid={process.Id} убит (таймаут/отмена) за {stopwatch.ElapsedMilliseconds} мс");
            ProcessSupport.KillTree(process);

            var (stdout, _) = await ProcessSupport.SafeAsync(stdoutTask);
            var (stderr, _) = await ProcessSupport.SafeAsync(stderrTask);

            // D-7: внешняя отмена (shutdown хоста, отмена пересборки) — не таймаут.
            var note = cancellationToken.IsCancellationRequested
                ? $"Процесс отменён вызывающей стороной ({executable})"
                : $"Таймаут {timeoutSeconds}s — процесс убит";
            return new ProcessResult(
                false, -1,
                stdout,
                string.IsNullOrWhiteSpace(stderr) ? note : stderr + "\n" + note);
        }

        _log?.Invoke($"← pid={process.Id} exit={process.ExitCode} за {stopwatch.ElapsedMilliseconds} мс");

        // D-7: пайпы читаем с grace-дедлайном — потомок с унаследованными хендлами
        // не должен вешать раннер навсегда.
        var (output, error, pipesStuck, truncated) = await ProcessSupport.ReadOutputAfterExitAsync(
            stdoutTask, stderrTask, process, _pipeReadGrace);
        if (pipesStuck)
        {
            var note = $"Вывод не дочитан за {_pipeReadGrace.TotalSeconds:F0}s — " +
                       "дерево процессов убито (потомок держал пайпы)";
            error = string.IsNullOrWhiteSpace(error) ? note : error + "\n" + note;
        }

        if (truncated)
        {
            output += $"\n[вывод обрезан: превышен лимит {ProcessSupport.DefaultMaxOutputChars / 1024 / 1024} МБ символов]";
        }

        return new ProcessResult(process.ExitCode == 0, process.ExitCode, output, error);
    }
}
