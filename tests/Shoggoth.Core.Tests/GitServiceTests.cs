using Shoggoth.Infrastructure.Git;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// GitService на реальном временном репозитории (git CLI — как в бою).
/// Ассерты через --porcelain и собственные сообщения коммитов — локели-независимо.
/// </summary>
public class GitServiceTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_git_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly GitService _git = new();
    private readonly string _repo;

    public GitServiceTests()
    {
        _repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(_repo);
        _git.RunAsync(_repo, ["init", "-b", "main"]).GetAwaiter().GetResult();
        _git.RunAsync(_repo, ["config", "user.email", "test@shoggoth"]).GetAwaiter().GetResult();
        _git.RunAsync(_repo, ["config", "user.name", "Shoggoth Test"]).GetAwaiter().GetResult();
        File.WriteAllText(Path.Combine(_repo, "README.md"), "# test");
        _git.RunAsync(_repo, ["add", "."]).GetAwaiter().GetResult();
        _git.RunAsync(_repo, ["commit", "-m", "init"]).GetAwaiter().GetResult();
    }

    [Fact]
    public async Task Status_CleanRepo_PorcelainEmpty()
    {
        var result = await _git.RunAsync(_repo, ["status", "--porcelain"]);

        Assert.True(result.Success);
        Assert.Equal("", result.Output.Trim());
    }

    [Fact]
    public async Task Status_DirtyRepo_ShowsUntracked()
    {
        File.WriteAllText(Path.Combine(_repo, "new.txt"), "x");

        var result = await _git.RunAsync(_repo, ["status", "--porcelain"]);

        Assert.Contains("new.txt", result.Output);
    }

    [Fact]
    public async Task Diff_ShowsChanges()
    {
        File.WriteAllText(Path.Combine(_repo, "README.md"), "# test\nmarker-line");

        var result = await _git.DiffAsync(_repo);

        Assert.True(result.Success);
        Assert.Contains("marker-line", result.Output);
    }

    [Fact]
    public async Task Log_ContainsCommit()
    {
        var result = await _git.LogAsync(_repo);

        Assert.True(result.Success);
        Assert.Contains("init", result.Output);
    }

    [Fact]
    public async Task Commit_AddsAndCommits()
    {
        File.WriteAllText(Path.Combine(_repo, "feature.txt"), "code");

        var result = await _git.CommitAsync(_repo, "add feature");
        Assert.True(result.Success, result.Combined);

        var status = await _git.RunAsync(_repo, ["status", "--porcelain"]);
        Assert.Equal("", status.Output.Trim());

        var log = await _git.LogAsync(_repo);
        Assert.Contains("add feature", log.Output);
    }

    [Fact]
    public async Task Branch_Exists_Check()
    {
        Assert.False(await _git.BranchExistsAsync(_repo, "feature"));

        var created = await _git.BranchAsync(_repo, "feature");
        Assert.True(created.Success);
        Assert.True(await _git.BranchExistsAsync(_repo, "feature"));
    }

    [Fact]
    public async Task Worktree_AddRemove()
    {
        await _git.BranchAsync(_repo, "feature");
        var worktreePath = Path.Combine(_root, "wt-feature");

        var added = await _git.WorktreeAddAsync(_repo, worktreePath, "feature");
        Assert.True(added.Success, added.Combined);
        Assert.True(File.Exists(Path.Combine(worktreePath, "README.md")));

        var removed = await _git.WorktreeRemoveAsync(_repo, worktreePath);
        Assert.True(removed.Success, removed.Combined);
        Assert.False(Directory.Exists(worktreePath));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }
}