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

    private void Run(params string[] args) =>
        _git.RunAsync(_repo, args).GetAwaiter().GetResult();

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