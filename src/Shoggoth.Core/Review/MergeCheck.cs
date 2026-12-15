using System.Security.Cryptography;
using System.Text.Json;
using Shoggoth.Core.Board;
using Shoggoth.Core.Events;
using Shoggoth.Core.Git;
using Shoggoth.Core.Security;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Tools.Shell;
using TaskStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Core.Review;

public enum MergeCheckStatus { MergeFailed, Failed, TimedOut, Unverified, NoTests, Passed }

public sealed record MergeInputs(string TaskId, string Base, string Task, string Agent, string Config);

public sealed record MergeCheckResult(MergeInputs Inputs, DateTimeOffset FinishedAt, MergeCheckStatus Status,
    string? Tree, string Command, int? ExitCode, int? Executed, string Log);

public sealed partial class ReviewService
{
    // Кап лога проверки в отчёте: если лог длиннее — голова + хвост (по половине),
    // середина (обычно шум) отбрасывается, но начало и конец команды видны.
    private const int MaxReportLogChars = 8000;
    private const int ReportLogHeadTailChars = MaxReportLogChars / 2;

    private (TaskCard Card, RepoConfig Repo) CheckTarget(string taskId)
    {
        var card = _kanban.Find(taskId);
        if (card?.Status != TaskStatus.Review || card.Assignee is null)
            throw new InvalidOperationException("Нужна задача на ревью с назначенным исполнителем.");
        var repo = _workspace.ResolveRepo(card.Repo);
        if (repo is null || (card.Repo is not null && !StringComparer.OrdinalIgnoreCase.Equals(card.Repo, repo.Name))
            || string.IsNullOrWhiteSpace(repo.MergeCheckCommand) || repo.MergeCheckTimeoutSeconds is < 1 or > 3600)
            throw new InvalidOperationException("Проверьте репозиторий, команду и тайм-аут (1–3600 с) в настройках.");
        return (card, repo);
    }

    private async Task<MergeInputs> InputsAsync(TaskCard card, RepoConfig repo, CancellationToken token)
    {
        var task = GitWorkspace.GetTaskBranch(card.Id, _workspace.ProjectId);
        var agent = GitWorkspace.GetAgentBranch(card.Id, card.Assignee!.Value.Value, _workspace.ProjectId);
        var refs = await _git.RunAsync(repo.Path, ["rev-parse", "--revs-only", "--end-of-options",
            $"refs/heads/{repo.BaseBranch}", $"refs/heads/{task}", $"refs/heads/{agent}"], token);
        var hashes = refs.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (!refs.Success || hashes.Length != 3 || hashes.Any(h => h.Length is not (40 or 64) || !h.All(Uri.IsHexDigit)))
            throw new InvalidOperationException($"Не удалось определить три локальные ветки — {repo.BaseBranch}, {task}, {agent}.");
        var context = JsonSerializer.SerializeToUtf8Bytes(new
        {
            repo.Name, repo.Path, repo.BaseBranch, repo.MergeCheckCommand, repo.MergeCheckTimeoutSeconds, agent,
            card.Description, card.DescriptionVersionId, card.AcceptanceCriteria, card.MergePolicy,
        });
        return new(card.Id, hashes[0], hashes[1], hashes[2], Convert.ToHexString(SHA256.HashData(context)));
    }

    public Task<bool> IsCurrentAsync(MergeCheckResult result, CancellationToken token = default)
        => IsCurrentAsync(result.Inputs, token);

    public async Task<bool> IsCurrentAsync(MergeInputs inputs, CancellationToken token = default)
    {
        try
        {
            var (card, repo) = CheckTarget(inputs.TaskId);
            return inputs == await InputsAsync(card, repo, token);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    public MergeCheckResult? LastMergeCheck(string taskId)
    {
        foreach (var ev in _events.Read().Reverse())
        {
            if (ev.Type != DomainEventTypes.MergeChecked) continue;
            try
            {
                var check = JsonSerializer.Deserialize<MergeCheckResult>(ev.PayloadJson, DomainJson.Options);
                if (check?.Inputs?.TaskId == taskId) return check;
            }
            catch (JsonException)
            {
                // Не выдаём более старый зелёный результат вместо повреждённой записи.
                return null;
            }
        }
        return null;
    }

    /// <summary>Явный запуск человеком. Обе стадии слияния выполняются на detached HEAD.</summary>
    public async Task<MergeCheckResult> CheckMergeAsync(string taskId, IShellService shell,
        CancellationToken token = default, RepoConfig? displayedRepo = null)
    {
        // AcquireAsync снимает регистрацию при отмене ожидания — слот не «зависает».
        var gate = await _reviewGates.AcquireAsync(taskId, token);
        try
        {
            var (card, repo) = CheckTarget(taskId);
            if (displayedRepo is not null && !ReferenceEquals(displayedRepo, repo))
                throw new InvalidOperationException("Настройки изменились. Обновите карточку и проверьте команду.");
            var inputs = await InputsAsync(card, repo, token);
            var result = await RunCandidateAsync(repo, inputs, shell, token);
            _events.Append(new DomainEvent
            {
                Type = DomainEventTypes.MergeChecked,
                Actor = Actors.Human,
                PayloadJson = JsonSerializer.Serialize(result, DomainJson.Options),
            });
            return result;
        }
        finally
        {
            _reviewGates.Release(taskId, gate);
        }
    }

    private async Task<GitResult> MergeCandidateAsync(string dir, MergeInputs inputs, CancellationToken token)
    {
        var taskMerge = await _git.MergeAsync(dir, inputs.Agent, token);
        if (!taskMerge.Success) return taskMerge;
        var taskHead = await _git.RunAsync(dir, ["rev-parse", "HEAD"], token);
        if (!taskHead.Success) return taskHead;
        var checkout = await _git.RunAsync(dir, ["checkout", "--detach", inputs.Base], token);
        if (!checkout.Success) return checkout;
        return await _git.MergeAsync(dir, taskHead.Output.Trim(), token);
    }

    private async Task<MergeCheckResult> RunCandidateAsync(
        RepoConfig repo, MergeInputs inputs, IShellService shell, CancellationToken token)
    {
        var command = repo.MergeCheckCommand!;
        MergeCheckResult Result(MergeCheckStatus status, string log, string? tree = null,
            int? exitCode = null, int? executed = null)
        {
            var clean = SecretRedactor.Redact(log);
            if (clean.Length > MaxReportLogChars)
            {
                clean = clean[..ReportLogHeadTailChars] + "\n…\n" + clean[^ReportLogHeadTailChars..];
            }
            return new(inputs, DateTimeOffset.UtcNow, status, tree, SecretRedactor.Redact(command), exitCode, executed, clean);
        }

        // Берём хеши, а не подвижные имена веток. Порядок как в MergeManuallyAsync:
        // даже после approve у агента могли появиться новые коммиты.
        var parent = Path.Combine(_workspace.WorkspaceRoot, "_checks");
        Directory.CreateDirectory(parent);
        var dir = Path.Combine(parent, Guid.NewGuid().ToString("N"));
        // Создание и удаление worktree доводим до конца даже при отмене из UI.
        GitResult? added = null;
        MergeCheckResult? result = null;
        try
        {
            result = await BuildCandidateAsync();
        }
        finally
        {
            // При отказе post-checkout Git уже мог зарегистрировать рабочую копию.
            if (added is { Success: true } || Directory.Exists(dir))
            {
                var cleanup = await _git.WorktreeRemoveAsync(repo.Path, dir, CancellationToken.None);
                // Сбой уборки не глотает результат проверки — он добавляется в лог.
                if (!cleanup.Success && result is not null)
                    result = result with
                    {
                        Log = result.Log + $"\n\nНе удалось удалить временный worktree {dir}: {cleanup.Combined}",
                    };
            }
        }
        return result!;

        async Task<MergeCheckResult> BuildCandidateAsync()
        {
            added = await _git.RunAsync(repo.Path, ["worktree", "add", "--detach", dir, inputs.Task]);
            if (!added.Success) return Result(MergeCheckStatus.MergeFailed, added.Combined);
            var merged = await MergeCandidateAsync(dir, inputs, token);
            if (!merged.Success) return Result(MergeCheckStatus.MergeFailed, merged.Combined);
            var tree = await _git.RunAsync(dir, ["rev-parse", "HEAD^{tree}"], token);
            if (!tree.Success) return Result(MergeCheckStatus.MergeFailed, tree.Combined);

            // Уникальная пустая папка исключает отчёты, уже лежавшие в репозитории.
            var results = "trx-" + Guid.NewGuid().ToString("N");
            var reports = Path.Combine(dir, results);
            Directory.CreateDirectory(reports);
            var run = await shell.RunAsync(dir, command.Replace("{results}", results),
                ShellInterpreter.Cmd, repo.MergeCheckTimeoutSeconds, token, isBuild: true);
            var summary = run.TimedOut ? null : TrxSummary.Read(reports);
            var status = run switch
            {
                { TimedOut: true } => MergeCheckStatus.TimedOut,
                { ExitCode: not 0 } => MergeCheckStatus.Failed,
                _ when summary is null => MergeCheckStatus.Unverified,
                _ when summary.Failed => MergeCheckStatus.Failed,
                _ when summary.Executed == 0 => MergeCheckStatus.NoTests,
                _ => MergeCheckStatus.Passed,
            };
            return Result(status, run.PartialOutput ?? run.Combined, tree.Output.Trim(), run.ExitCode, summary?.Executed);
        }
    }
}
