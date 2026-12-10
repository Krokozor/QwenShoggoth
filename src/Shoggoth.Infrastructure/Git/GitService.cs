using System.Diagnostics;
using System.Globalization;
using Shoggoth.Core.Git;

namespace Shoggoth.Infrastructure.Git;

/// <summary>
/// Git через CLI (без библиотечных зависимостей, DESIGN.md §9.4). ArgumentList —
/// инъекция аргументов невозможна (урок QP). Timeout → kill всего дерева процессов
/// + partial output («сколько успело» — ценная диагностика, §16.6).
/// </summary>
public sealed class GitService : IGitService
{
    public async Task<GitResult> RunAsync(
        string workDir,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default,
        int timeoutSeconds = 60)
    {
        var startInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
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
            return new GitResult(false, -1, "", $"Не удалось запустить git: {ex.Message}");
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
            return new GitResult(
                false,
                -1,
                await SafeAsync(stdoutTask),
                string.IsNullOrWhiteSpace(stderr) ? timeoutNote : stderr + "\n" + timeoutNote);
        }

        return new GitResult(process.ExitCode == 0, process.ExitCode, await stdoutTask, await stderrTask);
    }

    public Task<GitResult> StatusAsync(string workDir, CancellationToken cancellationToken = default) =>
        RunAsync(workDir, ["status"], cancellationToken);

    public Task<GitResult> DiffAsync(string workDir, string? target = null, CancellationToken cancellationToken = default)
    {
        // Цель — ревизия; значение с '-' git принял бы за опцию (option injection).
        if (StartsWithDash(target))
        {
            return Task.FromResult(new GitResult(
                false, -1, "", "Цель diff не может начинаться с '-'"));
        }

        return RunAsync(workDir, target is null ? ["diff"] : ["diff", target], cancellationToken);
    }

    public Task<GitResult> LogAsync(string workDir, int count = 10, CancellationToken cancellationToken = default) =>
        RunAsync(workDir, ["log", "--oneline", "-n", count.ToString(CultureInfo.InvariantCulture)], cancellationToken);

    public async Task<GitResult> CommitAsync(
        string workDir,
        string message,
        IReadOnlyList<string>? paths = null,
        CancellationToken cancellationToken = default)
    {
        // '--' отделяет пути от опций: файл с именем '-foo' не станет флагом.
        var add = paths is null or { Count: 0 }
            ? await RunAsync(workDir, ["add", "-A"], cancellationToken)
            : await RunAsync(workDir, ["add", "--", .. paths], cancellationToken);
        if (!add.Success)
        {
            return add;
        }

        return await RunAsync(workDir, ["commit", "-m", message], cancellationToken);
    }

    public Task<GitResult> BranchAsync(string workDir, string name, CancellationToken cancellationToken = default) =>
        StartsWithDash(name)
            ? Task.FromResult(new GitResult(false, -1, "", "Имя ветки не может начинаться с '-'"))
            : RunAsync(workDir, ["branch", name], cancellationToken);

    public Task<GitResult> MergeAsync(string workDir, string branch, CancellationToken cancellationToken = default) =>
        StartsWithDash(branch)
            ? Task.FromResult(new GitResult(false, -1, "", "Имя ветки не может начинаться с '-'"))
            : RunAsync(workDir, ["merge", branch, "--no-edit"], cancellationToken);

    public Task<GitResult> WorktreeAddAsync(
        string repoPath,
        string worktreePath,
        string branch,
        CancellationToken cancellationToken = default) =>
        RunAsync(repoPath, ["worktree", "add", worktreePath, branch], cancellationToken);

    public Task<GitResult> WorktreeRemoveAsync(
        string repoPath,
        string worktreePath,
        CancellationToken cancellationToken = default) =>
        RunAsync(repoPath, ["worktree", "remove", worktreePath, "--force"], cancellationToken);

    public async Task<bool> BranchExistsAsync(
        string repoPath,
        string branch,
        CancellationToken cancellationToken = default)
    {
        var result = await RunAsync(
            repoPath,
            ["show-ref", "--verify", "--quiet", $"refs/heads/{branch}"],
            cancellationToken);
        return result.ExitCode == 0;
    }

    /// <summary>Best-effort чтение вывода убитого процесса (короткий дедлайн).</summary>
    private static async Task<string> SafeAsync(Task<string> task)
    {
        var completed = await Task.WhenAny(task, Task.Delay(500));
        return completed == task && task.IsCompletedSuccessfully ? task.Result : "";
    }

    private static bool StartsWithDash(string? value) =>
        value is { Length: > 0 } && value[0] == '-';
}