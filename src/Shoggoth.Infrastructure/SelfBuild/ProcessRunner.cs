using System.Diagnostics;
using Shoggoth.Core.SelfBuild;

namespace Shoggoth.Infrastructure.SelfBuild;

/// <summary>
/// Запуск процессов через Process + ArgumentList (инъекция аргументов
/// невозможна — урок QP). Timeout → kill всего дерева + partial output
/// («сколько успело» — ценная диагностика, §16.6).
/// </summary>
public sealed class ProcessRunner : IProcessRunner
{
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

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // процесс уже мёртв
            }

            var stderr = await SafeAsync(stderrTask);
            var timeoutNote = $"Таймаут {timeoutSeconds}s — процесс убит";
            return new ProcessResult(
                false, -1,
                await SafeAsync(stdoutTask),
                string.IsNullOrWhiteSpace(stderr) ? timeoutNote : stderr + "\n" + timeoutNote);
        }

        return new ProcessResult(
            process.ExitCode == 0, process.ExitCode,
            await stdoutTask, await stderrTask);
    }

    /// <summary>Best-effort чтение вывода убитого процесса (короткий дедлайн).</summary>
    private static async Task<string> SafeAsync(Task<string> task)
    {
        var completed = await Task.WhenAny(task, Task.Delay(500));
        return completed == task && task.IsCompletedSuccessfully ? task.Result : "";
    }
}