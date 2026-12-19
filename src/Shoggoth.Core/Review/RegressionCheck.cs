using System.Text.Json;
using Shoggoth.Core.Events;
using Shoggoth.Core.Git;
using Shoggoth.Core.Security;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Tools.Shell;

namespace Shoggoth.Core.Review;

public sealed record RegressionComparison(string Before, string After, string[] Regressed)
{
    public bool Reproduced => Before == "Failed" && After == "Passed";

    internal static RegressionComparison Compare(string test, Dictionary<string, string> before,
        Dictionary<string, string> after)
    {
        var broken = before.Where(pair => pair.Value == "Passed" && after.GetValueOrDefault(pair.Key) != "Passed")
            .Select(pair => pair.Key).Order().ToArray();
        return new(before.GetValueOrDefault(test, "нет"), after.GetValueOrDefault(test, "нет"), broken);
    }
}

public sealed record RegressionAttempt(MergeInputs Inputs, DateTimeOffset At, string File, string Test,
    RegressionComparison? Comparison, string Message);

public sealed partial class ReviewService
{
    public IReadOnlyList<RegressionAttempt> RegressionHistory(string taskId)
    {
        var attempts = new List<RegressionAttempt>();
        foreach (var ev in _events.Read().Reverse())
        {
            if (ev.Type != DomainEventTypes.RegressionChecked) continue;
            try
            {
                var attempt = JsonSerializer.Deserialize<RegressionAttempt>(ev.PayloadJson, DomainJson.Options);
                if (attempt?.Inputs?.TaskId == taskId) attempts.Add(attempt);
            }
            catch (JsonException) { /* One damaged event must not hide earlier attempts. */ }
        }
        return attempts;
    }

    public async Task<RegressionAttempt> CheckRegressionAsync(string taskId, string file, string test,
        IShellService shell, RepoConfig displayedRepo, CancellationToken token = default)
    {
        file = file.Trim().Replace('\\', '/');
        test = test.Trim();
        var parts = file.Split('/');
        if (test.Length is 0 or > 1024 || file.Length > 1024 || file.Contains(':') ||
            parts.Any(s => s is "" or "." or ".." or ".git") || !file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
            !parts.Any(s => s.Equals("tests", StringComparison.OrdinalIgnoreCase) ||
                s.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Нужны имя теста и путь .cs в tests или *.Tests.");

        var gate = await _reviewGates.AcquireAsync(taskId, token);
        try
        {
            var (card, repo) = CheckTarget(taskId);
            if (!ReferenceEquals(displayedRepo, repo) || !repo.MergeCheckCommand!.Contains("{results}"))
                throw new InvalidOperationException("Сверьте команду и укажите каталог TRX через {results}.");
            var inputs = await InputsAsync(card, repo, token);
            RegressionComparison? comparison = null;
            string message;
            try
            {
                comparison = await CompareBuildsAsync(repo, inputs, file, test, shell, token);
                message = comparison.Reproduced ? "Сценарий воспроизведён и исправлен." : "Переход Failed → Passed не подтверждён.";
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                message = "Проверка остановлена.";
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                message = "Сравнение невозможно. " + SecretRedactor.Redact(ex.Message);
                if (message.Length > 3000) message = message[..1500] + "\n…\n" + message[^1500..];
            }
            var result = new RegressionAttempt(inputs, DateTimeOffset.UtcNow, file, test, comparison, message);
            _events.Append(new DomainEvent
            {
                Type = DomainEventTypes.RegressionChecked, Actor = Actors.Human,
                PayloadJson = JsonSerializer.Serialize(result, DomainJson.Options)
            });
            return result;
        }
        finally { _reviewGates.Release(taskId, gate); }
    }

    private async Task<RegressionComparison> CompareBuildsAsync(RepoConfig repo, MergeInputs inputs, string file,
        string test, IShellService shell, CancellationToken token)
    {
        var root = Directory.CreateDirectory(Path.Combine(_workspace.WorkspaceRoot, "_checks")).FullName;
        var candidate = Path.Combine(root, Guid.NewGuid().ToString("N"));
        var baseline = Path.Combine(root, Guid.NewGuid().ToString("N"));
        var added = new List<string>();
        async Task Add(string dir, string sha)
        {
            token.ThrowIfCancellationRequested();
            var result = await _git.RunAsync(repo.Path, ["worktree", "add", "--detach", dir, sha]);
            if (result.Success || Directory.Exists(dir)) added.Add(dir);
            if (!result.Success) throw new IOException(result.Combined);
        }

        RegressionComparison? comparison = null;
        try
        {
            await Add(candidate, inputs.Task);
            var merged = await MergeCandidateAsync(candidate, inputs, token);
            if (!merged.Success) throw new IOException(merged.Combined);
            var head = await _git.RunAsync(candidate, ["rev-parse", "HEAD"], token);
            if (!head.Success) throw new IOException(head.Combined);
            var changed = await _git.RunAsync(candidate, ["--literal-pathspecs", "diff", "--diff-filter=AM",
                "--no-renames", "--name-only", "-z", inputs.Base, "HEAD", "--", file], token);
            if (!changed.Success || changed.Output != file + "\0" ||
                File.GetAttributes(Path.Combine(candidate, file)).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException("Выберите один добавленный или изменённый тестовый файл.");

            await Add(baseline, inputs.Base);
            var restore = await _git.RunAsync(baseline, ["--literal-pathspecs", "restore",
                "--source=" + head.Output.Trim(), "--staged", "--worktree", "--", file], token);
            if (!restore.Success) throw new IOException(restore.Combined);
            var before = await RunTestsAsync(baseline, "База", repo, shell, token);
            var after = await RunTestsAsync(candidate, "Кандидат", repo, shell, token);
            if (!before.ContainsKey(test) || !after.ContainsKey(test))
                throw new InvalidOperationException("Точное имя сценария не найдено в обоих отчётах TRX.");
            comparison = RegressionComparison.Compare(test, before, after);
            return comparison;
        }
        finally
        {
            var errors = new List<string>();
            foreach (var dir in added)
            {
                var cleanup = await _git.WorktreeRemoveAsync(repo.Path, dir, CancellationToken.None);
                if (!cleanup.Success) errors.Add($"{dir} {cleanup.Combined}");
            }
            // Cleanup failure must not hide a ready comparison: when the
            // comparison was produced, the error is not thrown, but it is
            // recorded (worktree.remove_failed, как в CleanupDoneTaskAsync) —
            // иначе осиротевшие временные копии негде найти. Запись журнала
            // не должна маскировать результат: сбой Append глотаем. Ошибка
            // выбрасывается только когда результата нет, чтобы
            // CheckRegressionAsync мог показать её пользователю.
            if (errors.Count > 0 && comparison is null)
                throw new IOException("Остались временные копии. " + string.Join('\n', errors));
            else if (errors.Count > 0)
            {
                try
                {
                    _events.Append(new DomainEvent
                    {
                        Type = DomainEventTypes.WorktreeRemoveFailed,
                        PayloadJson = JsonSerializer.Serialize(
                            new { repo = repo.Name, errors },
                            DomainJson.Options),
                        Actor = Actors.Human,
                    });
                }
                catch
                {
                    // Журнал недоступен — готовый результат важнее следа уборки.
                }
            }
        }
    }

    private static async Task<Dictionary<string, string>> RunTestsAsync(string dir, string stage, RepoConfig repo,
        IShellService shell, CancellationToken token)
    {
        var results = "trx-" + Guid.NewGuid().ToString("N");
        var reports = Directory.CreateDirectory(Path.Combine(dir, results)).FullName;
        var run = await shell.RunAsync(dir, repo.MergeCheckCommand!.Replace("{results}", results),
            ShellInterpreter.Cmd, repo.MergeCheckTimeoutSeconds, token, isBuild: true);
        token.ThrowIfCancellationRequested();
        if (run.TimedOut) throw new InvalidOperationException($"{stage} — истёк тайм-аут.");
        var outcomes = new Dictionary<string, string>(StringComparer.Ordinal);
        var summary = TrxSummary.Read(reports, outcomes);
        if (summary == null || summary.Executed == 0 || run.ExitCode != (summary.Failed ? 1 : 0))
            throw new InvalidOperationException($"{stage} — нет согласованного TRX с уникальными тестами. {run.Combined}");
        return outcomes;
    }
}
