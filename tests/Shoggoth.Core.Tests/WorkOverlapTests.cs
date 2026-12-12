using Shoggoth.Core.Git;
using Shoggoth.Core.Board;

namespace Shoggoth.Core.Tests;

public sealed partial class CoreReviewTests
{
    [Fact]
    public async Task Overlap_CombinesCommitsLocalChangesAndNewPathsByRepository()
    {
        await InitRepo();
        _repos.Add(new RepoConfig { Name = "other", Path = Path.Combine(_root, "other") });
        var project = Standalone();
        async Task<string> Start(string title)
        {
            var task = project.Kanban.Create(title, repo: "repo");
            var agent = Worker(project);
            await project.Supervisor.AssignTask(agent, task.Id, notify: false);
            return project.Supervisor.GetSession(agent).WorkDir!;
        }
        var a = await Start("First");
        var b = await Start("Second");
        var c = await Start("Third");
        File.WriteAllText(Path.Combine(a, "readme.txt"), "committed");
        Assert.True((await _git.CommitAsync(a, "first")).Success);
        File.WriteAllText(Path.Combine(b, "readme.txt"), "local");
        foreach (var dir in new[] { a, b, c })
        {
            File.WriteAllText(Path.Combine(dir, "new file.txt"), "new text");
            Directory.CreateDirectory(Path.Combine(dir, "obj"));
            File.WriteAllText(Path.Combine(dir, "obj", "generated"), "ignored");
        }
        var scanner = new WorkOverlap(project.Git, _git);
        var report = await scanner.ScanAsync(project.Kanban.List());
        Assert.Empty(report.Skipped);
        Assert.Equal(3, report.Pairs.Count);
        var pair = Assert.Single(report.Pairs, p => p.Paths.Length == 2);
        Assert.Equal(["new file.txt", "readme.txt"], pair.Paths);
        Assert.Contains("new text", await scanner.PatchAsync(pair.Left, "new file.txt"));
        File.Delete(Path.Combine(c, "new file.txt"));
        Assert.Single((await scanner.ScanAsync(project.Kanban.List())).Pairs);
        var cards = project.Kanban.List().ToArray();
        foreach (var card in cards.Where(card => project.Git.GetWorktreePath(card.Id, card.Assignee!.Value.Value) == b))
            card.Repo = "other";
        var changed = await scanner.ScanAsync(cards);
        Assert.Empty(changed.Pairs);
        Assert.Single(changed.Skipped);
    }
}
