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
/// </summary>
public sealed class ProcessRunner : IProcessRunner
{
    private readonly TimeSpan _pipeReadGrace;

    public ProcessRunner(TimeSpan? pipeReadGrace = null)
    {
        _pipeReadGrace = pipeReadGrace ?? ProcessSupport.DefaultPipeReadGrace;
    }

    public async Task<ProcessResult> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        CancellationToken cancellationToken = default,
        int timeoutSeconds = 600)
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

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            return new ProcessResult(false, -1, "", $"Не удалось запустить {executable}: {ex.Message}");
        }

        // W5-4: чтение с капом (ReadToEndAsync без капа — OOM хоста на гигантском выводе).
        var stdoutTask = ProcessSupport.ReadCappedAsync(process.StandardOutput);
        var stderrTask = ProcessSupport.ReadCappedAsync(process.StandardError);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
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
