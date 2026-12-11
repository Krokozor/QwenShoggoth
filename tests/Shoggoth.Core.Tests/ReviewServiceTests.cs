using Shoggoth.Core.Agents;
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
using TaskStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Review flow: reject → возврат в работу + комментарии агенту;
/// approve → цепочка мерджей агент→задача→base (или ожидание человека).
/// </summary>
public class ReviewServiceTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_review_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly GitService _git = new();
    private readonly string _repo;
    private readonly GitWorkspace _workspace;
    private readonly FileEventLog _events;
    private readonly KanbanService _kanban;
    private readonly AgentSupervisor _supervisor;
    private readonly ReviewService _review;

    public ReviewServiceTests()
    {
        _repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(_repo);
        _git.RunAsync(_repo, ["init", "-b", "main"]).GetAwaiter().GetResult();
        _git.RunAsync(_repo, ["config", "user.email", "test@shoggoth"]).GetAwaiter().GetResult();
        _git.RunAsync(_repo, ["config", "user.name", "Shoggoth Test"]).GetAwaiter().GetResult();
        File.WriteAllText(Path.Combine(_repo, "README.md"), "# test");
        _git.RunAsync(_repo, ["add", "."]).GetAwaiter().GetResult();
        _git.RunAsync(_repo, ["commit", "-m", "init"]).GetAwaiter().GetResult();

        _workspace = new GitWorkspace(
            _git, [new RepoConfig { Name = "main", Path = _repo }],
            Path.Combine(_root, "workspaces"));

        var store = new JsonFileStore(Path.Combine(_root, "data"));
        _events = new FileEventLog(store);
        _kanban = new KanbanService(new JsonTaskBoard(store), _events);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => new ScriptedLlmClient());
        _supervisor = new AgentSupervisor(
            new InMemoryToolRegistry(), _events, _kanban, slots,
            new FileAgentStore(store), gitWorkspace: _workspace);
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
        _review = new ReviewService(_kanban, _workspace, _git, _supervisor, _events);
    }

    /// <summary>Задача + агент + worktree + (опционально) закоммиченный файл + статус.</summary>
    private async Task<(TaskCard Card, AgentId Agent)> PrepareAsync(
        bool commitFeature = true,
        MergePolicy policy = MergePolicy.Director,
        TaskStatus finalStatus = TaskStatus.Review)
    {
        var card = _kanban.Create("Задача", mergePolicy: policy);
        var agentId = _supervisor.Spawn("worker", "Worker-1");
        await _supervisor.AssignTask(agentId, card.Id);

        if (commitFeature)
        {
            var worktree = _supervisor.GetSession(agentId).WorkDir!;
            File.WriteAllText(Path.Combine(worktree, "feature.txt"), "code");
            var commit = await _git.CommitAsync(worktree, "feature");
            Assert.True(commit.Success, commit.Combined);
        }

        if (finalStatus != TaskStatus.Backlog)
        {
            _kanban.Move(card.Id, finalStatus, "test");
        }

        return (_kanban.Find(card.Id)!, agentId);
    }

    [Fact]
    public async Task Reject_ReturnsTaskToWork_SendsComments()
    {
        var (card, agentId) = await PrepareAsync();

        var result = await _review.ReviewAsync(card.Id, ReviewVerdict.Reject, "Переделай функцию", "director");

        Assert.True(result.Success);
        Assert.Equal(TaskStatus.InProgress, _kanban.Find(card.Id)!.Status);
        Assert.Contains(_supervisor.GetSession(agentId).Inbox,
            m => m.Text.Contains("Переделай функцию"));
        Assert.Contains(_events.Read(), e => e.Type == "review.rejected");
    }

    [Fact]
    public async Task Approve_DirectorPolicy_MergesToBase()
    {
        var (card, _) = await PrepareAsync();

        var result = await _review.ReviewAsync(card.Id, ReviewVerdict.Approve, null, "director");

        Assert.True(result.Success, result.Message);
        Assert.Equal(TaskStatus.Done, _kanban.Find(card.Id)!.Status);
        Assert.True(File.Exists(Path.Combine(_repo, "feature.txt")));
        Assert.Contains(_events.Read(), e => e.Type == "review.approved");
    }

    [Fact]
    public async Task Approve_WithoutRepo_MarksDoneWithoutMerge()
    {
        // Воркспейс без репозиториев: ResolveRepo → null. Ревью деградирует
        // штатно, а не отказом: вердикт фиксируется, задача закрывается,
        // мердж-цепочка пропускается (мерджить некуда — работа в рабочей папке).
        var emptyWorkspace = new GitWorkspace(_git, [], Path.Combine(_root, "ws_empty"));
        var review = new ReviewService(_kanban, emptyWorkspace, _git, _supervisor, _events);
        var card = _kanban.Create("Задача без репо");
        _kanban.Move(card.Id, TaskStatus.Review, "test");

        var result = await review.ReviewAsync(card.Id, ReviewVerdict.Approve, null, "director");

        Assert.True(result.Success, result.Message);
        Assert.Equal(TaskStatus.Done, _kanban.Find(card.Id)!.Status);
        Assert.Contains(_events.Read(), e => e.Type == "review.approved");
    }

    [Fact]
    public async Task Approve_DirectorPolicy_CleansTaskWorktreeAndBranches()
    {
        // D-5 (волна 4): после Done _task-worktree и ветка задачи не остаются
        // копиться (диск + git worktree list).
        var (card, _) = await PrepareAsync();

        var result = await _review.ReviewAsync(card.Id, ReviewVerdict.Approve, null, "director");

        Assert.True(result.Success, result.Message);

        // _task-worktree убран
        Assert.False(Directory.Exists(_workspace.GetTaskWorktreePath(card.Id)));

        // ветка задачи убрана (в base смержена — безопасное -d прошло)
        Assert.False(await _git.BranchExistsAsync(_repo, GitWorkspace.GetTaskBranch(card.Id)));
    }

    [Fact]
    public async Task MergeManually_CleansTaskWorktreeAndBranch()
    {
        var (card, _) = await PrepareAsync(policy: MergePolicy.Human);
        await _review.ReviewAsync(card.Id, ReviewVerdict.Approve, null, "director");

        var result = await _review.MergeManuallyAsync(card.Id, "human");

        Assert.True(result.Success, result.Message);
        Assert.False(Directory.Exists(_workspace.GetTaskWorktreePath(card.Id)));
        Assert.False(await _git.BranchExistsAsync(_repo, GitWorkspace.GetTaskBranch(card.Id)));
    }

    [Fact]
    public async Task CleanupTask_UnmergedBranch_Kept()
    {
        // D-5: безопасное удаление — неслитая работа остаётся в git.
        var card = _kanban.Create("Задача");
        var repo = _workspace.ResolveRepo(null)!;

        await _git.RunAsync(_repo, ["checkout", "-b", GitWorkspace.GetTaskBranch(card.Id)]);
        File.WriteAllText(Path.Combine(_repo, "unmerged.txt"), "x");
        await _git.RunAsync(_repo, ["add", "."]);
        await _git.RunAsync(_repo, ["commit", "-m", "unmerged work"]);
        await _git.RunAsync(_repo, ["checkout", "main"]);

        var cleanup = await _workspace.CleanupTaskAsync(repo, card.Id);

        Assert.True(cleanup.Success, cleanup.Combined);
        Assert.True(await _git.BranchExistsAsync(
            _repo, GitWorkspace.GetTaskBranch(card.Id))); // ветка на месте
    }

    [Fact]
    public async Task Approve_HumanPolicy_AwaitsHumanMerge()
    {
        var (card, _) = await PrepareAsync(policy: MergePolicy.Human);

        var result = await _review.ReviewAsync(card.Id, ReviewVerdict.Approve, null, "director");

        Assert.True(result.Success, result.Message);
        Assert.Equal(TaskStatus.Review, _kanban.Find(card.Id)!.Status); // ждём человека
        Assert.False(File.Exists(Path.Combine(_repo, "feature.txt"))); // base не тронут
        Assert.Contains(_events.Read(), e => e.Type == "review.approved_awaiting_human");

        // человек домердживает
        var repo = _workspace.ResolveRepo(null)!;
        var merge = await _review.MergeIntoBaseAsync(repo, card.Id);
        Assert.True(merge.Success, merge.Combined);
        Assert.True(File.Exists(Path.Combine(_repo, "feature.txt")));
    }

    [Fact]
    public async Task Approve_NoAssignee_Error()
    {
        var card = _kanban.Create("Задача");
        _kanban.Move(card.Id, TaskStatus.Review, "test");

        var result = await _review.ReviewAsync(card.Id, ReviewVerdict.Approve, null, "director");

        Assert.False(result.Success);
        Assert.Contains("исполнителя", result.Message);
    }

    [Fact]
    public async Task Approve_DirtyBase_Error_TaskStaysInReview()
    {
        var (card, _) = await PrepareAsync();
        File.WriteAllText(Path.Combine(_repo, "dirty.txt"), "x"); // пачкаем base

        var result = await _review.ReviewAsync(card.Id, ReviewVerdict.Approve, null, "director");

        Assert.False(result.Success);
        Assert.Contains("грязный", result.Message);
        Assert.Equal(TaskStatus.Review, _kanban.Find(card.Id)!.Status);
    }

    [Fact]
    public async Task MergeManually_HumanPolicy_CompletesTask()
    {
        var (card, _) = await PrepareAsync(policy: MergePolicy.Human);
        await _review.ReviewAsync(card.Id, ReviewVerdict.Approve, null, "director");

        var result = await _review.MergeManuallyAsync(card.Id, "human");

        Assert.True(result.Success, result.Message);
        Assert.Equal(TaskStatus.Done, _kanban.Find(card.Id)!.Status);
        Assert.True(File.Exists(Path.Combine(_repo, "feature.txt")));
    }

    [Fact]
    public async Task Review_NotInReview_Error()
    {
        var card = _kanban.Create("Задача"); // backlog

        var result = await _review.ReviewAsync(card.Id, ReviewVerdict.Approve, null, "director");

        Assert.False(result.Success);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }
}

/// <summary>
/// Kill агента: worktree снимается, ветки сохраняются (работа остаётся в git).
/// </summary>
public class KillWorktreeTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_kill_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly GitService _git = new();
    private readonly string _repo;
    private readonly GitWorkspace _workspace;
    private readonly KanbanService _kanban;
    private readonly AgentSupervisor _supervisor;

    public KillWorktreeTests()
    {
        _repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(_repo);
        _git.RunAsync(_repo, ["init", "-b", "main"]).GetAwaiter().GetResult();
        _git.RunAsync(_repo, ["config", "user.email", "test@shoggoth"]).GetAwaiter().GetResult();
        _git.RunAsync(_repo, ["config", "user.name", "Shoggoth Test"]).GetAwaiter().GetResult();
        File.WriteAllText(Path.Combine(_repo, "README.md"), "# test");
        _git.RunAsync(_repo, ["add", "."]).GetAwaiter().GetResult();
        _git.RunAsync(_repo, ["commit", "-m", "init"]).GetAwaiter().GetResult();

        _workspace = new GitWorkspace(
            _git, [new RepoConfig { Name = "main", Path = _repo }],
            Path.Combine(_root, "workspaces"));

        var store = new JsonFileStore(Path.Combine(_root, "data"));
        var events = new FileEventLog(store);
        _kanban = new KanbanService(new JsonTaskBoard(store), events);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => new ScriptedLlmClient());
        _supervisor = new AgentSupervisor(
            new InMemoryToolRegistry(), events, _kanban, slots,
            new FileAgentStore(store), gitWorkspace: _workspace);
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
    }

    [Fact]
    public async Task Kill_RemovesWorktree_KeepsBranch()
    {
        var card = _kanban.Create("Задача");
        var agentId = _supervisor.Spawn("worker", "Worker-1");
        await _supervisor.AssignTask(agentId, card.Id);

        var worktree = _supervisor.GetSession(agentId).WorkDir!;
        Assert.True(Directory.Exists(worktree));

        var killed = await _supervisor.Kill(agentId);

        Assert.True(killed);
        Assert.False(Directory.Exists(worktree));
        // ветка агента живёт — работа не потеряна
        Assert.True(await _git.BranchExistsAsync(
            _repo, GitWorkspace.GetAgentBranch(card.Id, agentId.Value)));
    }

    [Fact]
    public async Task Kill_CardDeleted_SingleRepo_StillCleansUp()
    {
        // Новое finding (верификация волны 4): карточка исчезла — в однорепо-воркспейсе
        // уборка однозначна и выполняется (регрессии нет); пропуск со следом
        // в журнале — только мультирепо-случай.
        var card = _kanban.Create("Задача");
        var agentId = _supervisor.Spawn("worker", "Worker-1");
        await _supervisor.AssignTask(agentId, card.Id);
        var worktree = _supervisor.GetSession(agentId).WorkDir!;

        _kanban.Delete(card.Id, "human");
        var killed = await _supervisor.Kill(agentId);

        Assert.True(killed);
        Assert.False(Directory.Exists(worktree));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }
}