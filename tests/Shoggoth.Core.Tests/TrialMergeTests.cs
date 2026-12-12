using Shoggoth.Core.Board;
using Shoggoth.Core.Git;
using Shoggoth.Core.Review;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Git;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Пробный мердж (UI_PLAN §C3): чистый мердж, конфликт с списке файлов,
/// отсутствие Side-эффектов в основном репозитории. Реальный git CLI.
/// </summary>
public class TrialMergeTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), $"shoggoth_trial_{Guid.NewGuid():N}");
    private readonly GitService _git = new();
    private readonly string _repo;
    private readonly string _workspaceRoot;
    private readonly ReviewService _review;
    private readonly KanbanService _kanban;

    public TrialMergeTests()
    {
        Directory.CreateDirectory(_root);
        _repo = Path.Combine(_root, "repo");
        _workspaceRoot = Path.Combine(_root, "ws");
        Directory.CreateDirectory(_repo);

        Run("init", "-b", "main");
        Run("config", "user.email", "test@shoggoth");
        Run("config", "user.name", "Test");
        File.WriteAllText(Path.Combine(_repo, "file.txt"), "line1\nline2\nline3\n");
        Run("add", ".");
        Run("commit", "-m", "init");

        var store = new JsonFileStore(Path.Combine(_root, "data"));
        var events = new FileEventLog(store);
        _kanban = new KanbanService(new JsonTaskBoard(store), events);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "t", BaseUrl = "http://t/v1" }],
            _ => new ScriptedLlmClient());
        var supervisor = new AgentSupervisor(
            new InMemoryToolRegistry(), events, _kanban, slots, new FileAgentStore(store));
        var workspace = new GitWorkspace(
            _git,
            [new RepoConfig { Name = "main", Path = _repo, BaseBranch = "main" }],
            _workspaceRoot);
        _review = new ReviewService(_kanban, workspace, _git, supervisor, events);
    }

    private void Run(params string[] args)
    {
        var result = _git.RunAsync(_repo, args).GetAwaiter().GetResult();
        Assert.True(result.Success, result.Combined);
    }

    private void CreateTaskBranch(string taskId, Action mutate)
    {
        Run("checkout", "-b", $"task/{taskId}");
        mutate();
        Run("add", ".");
        Run("commit", "-m", $"task {taskId}");
        Run("checkout", "main");
    }

    [Fact]
    public async Task CleanMerge_ReportsClean_NoSideEffects()
    {
        var card = _kanban.Create("чистая задача", repo: "main");
        CreateTaskBranch(card.Id, () =>
            File.AppendAllText(Path.Combine(_repo, "file.txt"), "line4\n"));

        var result = await _review.TrialMergeAsync(card.Id);

        Assert.True(result.Clean, result.Message);
        Assert.Empty(result.Conflicts);

        // Основной репозиторий не тронут: base-ветка без изменений, статус чистый.
        var content = File.ReadAllText(Path.Combine(_repo, "file.txt"));
        Assert.DoesNotContain("line4", content);
        var status = await _git.RunAsync(_repo, ["status", "--porcelain"]);
        Assert.Equal("", status.Output.Trim());

        // Временный worktree убран: остался только основной.
        var worktrees = await _git.RunAsync(_repo, ["worktree", "list"]);
        var lines = worktrees.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(lines);
    }

    [Fact]
    public async Task ConflictingMerge_ReportsConflictFiles_RepoUntouched()
    {
        var card = _kanban.Create("конфликтная задача", repo: "main");
        CreateTaskBranch(card.Id, () =>
            File.WriteAllText(Path.Combine(_repo, "file.txt"), "task-version\nline2\nline3\n"));

        // Параллельное изменение той же строки в base.
        File.WriteAllText(Path.Combine(_repo, "file.txt"), "main-version\nline2\nline3\n");
        Run("add", ".");
        Run("commit", "-m", "main change");

        var result = await _review.TrialMergeAsync(card.Id);

        Assert.False(result.Clean);
        Assert.Contains("file.txt", result.Conflicts);
        Assert.Contains("Конфликты", result.Message);

        // Основной репозиторий не тронут: нет MERGE_HEAD, файл — версия main.
        Assert.False(File.Exists(Path.Combine(_repo, ".git", "MERGE_HEAD")));
        Assert.Contains("main-version", File.ReadAllText(Path.Combine(_repo, "file.txt")));
        var status = await _git.RunAsync(_repo, ["status", "--porcelain"]);
        Assert.Equal("", status.Output.Trim());
    }

    [Fact]
    public async Task Conflict_ReportsExactPathsWithoutUnrelatedChanges()
    {
        Run("config", "core.quotePath", "true");
        const string name = " отчёт 1.txt";
        var card = _kanban.Create("путь с пробелами", repo: "main");
        CreateTaskBranch(card.Id, () =>
        {
            File.WriteAllText(Path.Combine(_repo, name), "task");
            File.WriteAllText(Path.Combine(_repo, "other.txt"), "added");
        });
        File.WriteAllText(Path.Combine(_repo, name), "base");
        Run("add", ".");
        Run("commit", "-m", "different file");

        var result = await _review.TrialMergeAsync(card.Id);

        Assert.False(result.Clean);
        Assert.Equal(name, Assert.Single(result.Conflicts));
    }

    [Fact]
    public async Task UnsignedMergeRejected_ShowsGitFailureInsteadOfZeroConflicts()
    {
        Run("config", "commit.gpgSign", "false");
        var card = _kanban.Create("проверить подпись", repo: "main");
        CreateTaskBranch(card.Id, () => File.WriteAllText(Path.Combine(_repo, "a.txt"), "new"));
        Run("config", "merge.verifySignatures", "true");

        var result = await _review.TrialMergeAsync(card.Id);

        Assert.False(result.Clean);
        Assert.Empty(result.Conflicts);
        var rejected = await _git.RunAsync(_repo,
            ["merge", "--verify-signatures", "--no-commit", "--no-ff", $"task/{card.Id}"]);
        Assert.False(rejected.Success);
        Assert.NotEmpty(rejected.Error.Trim());
        Assert.Contains(rejected.Error.Trim(), result.Message);
        Assert.DoesNotContain("Конфликты", result.Message);
    }

    [Fact]
    public async Task CancelDuringCheckout_RemovesRegisteredWorktree()
    {
        var card = _kanban.Create("отмена", repo: "main");
        CreateTaskBranch(card.Id, () => File.WriteAllText(Path.Combine(_repo, "a.txt"), "new"));
        // Сигнал из Git после создания worktree, до выхода worktree add.
        InstallCheckoutHook("""
            hooks=$(dirname "$0")
            touch "$hooks/started"
            for i in 1 2 3 4 5 6 7 8 9 10; do
                test -f "$hooks/resume" && exit 0
                sleep 1
            done
            exit 1
            """);
        using var cancel = new CancellationTokenSource();
        var pending = _review.TrialMergeAsync(card.Id, cancel.Token);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!File.Exists(Path.Combine(_root, "started")) && !pending.IsCompleted)
            await Task.Delay(20, timeout.Token);
        cancel.Cancel();
        File.WriteAllText(Path.Combine(_root, "resume"), "");
        var result = await pending;

        Assert.True(File.Exists(Path.Combine(_root, "started")), result.Message);
        var trees = await _git.RunAsync(_repo, ["worktree", "list", "--porcelain"]);
        Assert.True(trees.Success, trees.Error);
        Assert.Single(trees.Output.Split('\n'), line => line.StartsWith("worktree ", StringComparison.Ordinal));
        Assert.False(Directory.Exists(Path.Combine(_workspaceRoot, "_trial", card.Id)));
        Assert.False(result.Clean);
        Assert.Contains("отмен", result.Message);
    }

    [Fact]
    public async Task RemovalRejected_DoesNotReportClean()
    {
        var card = _kanban.Create("сбой удаления", repo: "main");
        CreateTaskBranch(card.Id, () => File.WriteAllText(Path.Combine(_repo, "a.txt"), "new"));
        InstallCheckoutHook("git worktree lock .");

        var result = await _review.TrialMergeAsync(card.Id);

        Assert.False(result.Clean);
        Assert.Contains("удалить", result.Message);
        Assert.Contains(Path.Combine("_trial", card.Id), result.Message);
    }

    private void InstallCheckoutHook(string script)
    {
        Run("config", "core.hooksPath", _root.Replace('\\', '/'));
        var path = Path.Combine(_root, "post-checkout");
        File.WriteAllText(path, "#!/bin/sh\n" + script.ReplaceLineEndings("\n") + "\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    }

    [Fact]
    public async Task MissingTaskBranch_Error()
    {
        var card = _kanban.Create("без ветки", repo: "main");

        var result = await _review.TrialMergeAsync(card.Id);

        Assert.False(result.Clean);
        Assert.Contains("Ветки задачи", result.Message);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* best effort */ }
    }
}