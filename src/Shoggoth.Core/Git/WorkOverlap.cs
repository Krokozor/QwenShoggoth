using Shoggoth.Core.Board;

namespace Shoggoth.Core.Git;

public sealed record WorkSide(string TaskId, string Agent, RepoConfig Repo, string ForkPoint);
public sealed record SharedWork(WorkSide Left, WorkSide Right, string[] Paths);
public sealed record OverlapReport(List<SharedWork> Pairs, List<string> Skipped);

/// <summary>Manual snapshot only. Shared paths do not imply conflicting edits.</summary>
public sealed class WorkOverlap(GitWorkspace workspace, IGitService git)
{
    private static readonly StringComparer Paths = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public async Task<OverlapReport> ScanAsync(IEnumerable<TaskCard> cards, CancellationToken token = default)
    {
        var report = new OverlapReport([], []);
        var previous = new List<(WorkSide Side, HashSet<string> Files)>();
        foreach (var card in cards)
        {
            if (card.Status == Board.TaskStatus.Done || card.Assignee is not { } agent) continue;
            var repo = workspace.ResolveRepo(card.Repo);
            if (repo == null || !Directory.Exists(repo.Path) ||
                !(await workspace.CheckAgentWorktreeAsync(repo, card.Id, agent.Value, token)).Success)
            {
                report.Skipped.Add(card.Id);
                continue;
            }

            var dir = workspace.GetWorktreePath(card.Id, agent.Value);
            var point = await git.RunAsync(dir, ["merge-base", "HEAD", $"refs/heads/{repo.BaseBranch}"], token);
            var sha = point.Output.Trim();
            var files = new HashSet<string>(Paths);
            if (!point.Success ||
                !await Collect("diff", "--name-only", "-z", "--no-renames", sha, "HEAD", "--") ||
                !await Collect("diff", "--name-only", "-z", "--no-renames", "--cached", "HEAD", "--") ||
                !await Collect("diff", "--name-only", "-z", "--no-renames", "--") ||
                !await Collect("ls-files", "-z", "--others", "--exclude-standard"))
            {
                report.Skipped.Add(card.Id);
                continue;
            }

            var side = new WorkSide(card.Id, agent.Value, repo, sha);
            foreach (var (other, changed) in previous)
            {
                if (other.Agent == side.Agent || !Paths.Equals(Path.GetFullPath(other.Repo.Path), Path.GetFullPath(repo.Path)))
                    continue;
                var shared = changed.Intersect(files, Paths).Order(Paths).ToArray();
                if (shared.Length > 0) report.Pairs.Add(new(other, side, shared));
            }
            previous.Add((side, files));

            async Task<bool> Collect(params string[] args)
            {
                var result = await git.RunAsync(dir, args, token);
                // A truncated -z response ends with a notice instead of the NUL delimiter.
                if (!result.Success || result.Output.Length > 0 && !result.Output.EndsWith('\0')) return false;
                foreach (var file in result.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
                    if (!file.Split('/').Any(s => s is "bin" or "obj" or "node_modules" or ".vs" or ".idea"))
                        files.Add(file);
                return true;
            }
        }
        return report;
    }

    public async Task<string> PatchAsync(WorkSide side, string file, CancellationToken token = default)
    {
        if (Path.IsPathRooted(file) || file.Split('/', '\\').Contains("..") ||
            !(await workspace.CheckAgentWorktreeAsync(side.Repo, side.TaskId, side.Agent, token)).Success)
            return "Рабочая копия изменилась. Обновите список.";
        var dir = workspace.GetWorktreePath(side.TaskId, side.Agent);
        var diff = await git.RunAsync(dir, ["--literal-pathspecs", "diff", "--no-color", "--no-ext-diff",
            "--no-textconv", side.ForkPoint, "--", file], token);
        if (!diff.Success) return diff.Error;
        if (diff.Output.Length > 0) return Limit(diff.Output);

        var untracked = await git.RunAsync(dir, ["--literal-pathspecs", "ls-files", "--others", "--exclude-standard", "--", file], token);
        if (!untracked.Success || untracked.Output.Length == 0) return "Итоговых отличий от базы нет.";
        var added = await git.RunAsync(dir, ["diff", "--no-index", "--no-ext-diff", "--no-textconv", "--", "/dev/null", file], token);
        return added.ExitCode == 1 ? Limit(added.Output) : added.Combined;
    }

    private static string Limit(string patch) => patch.Length <= 16000 ? patch : patch[..16000] + "\n…";
}
