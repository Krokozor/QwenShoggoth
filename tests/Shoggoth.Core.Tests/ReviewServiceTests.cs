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
using Shoggoth.Infrastructure.Shell;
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
        TaskStatus finalStatus = TaskStatus.Review,
        string? repo = "main")
    {
        var card = _kanban.Create("Задача", repo: repo, mergePolicy: policy);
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

    private void ConfigureCheck(string command, int timeout = 60) => _workspace.AddRepo(new RepoConfig
    {
        Name = "main", Path = _repo, MergeCheckCommand = command, MergeCheckTimeoutSeconds = timeout,
    });

    [Fact]
    public async Task MergeCheck_AcceptsSameRepoNameInDifferentCase()
    {
        var (card, _) = await PrepareAsync(repo: "MAIN");
        ConfigureCheck("echo checked");
        var result = await _review.CheckMergeAsync(card.Id, new ShellService());

        Assert.NotNull(result.Tree);
        Assert.True(await _review.IsCurrentAsync(result));
    }

    [Fact]
    public async Task MergeCheck_UnknownRepoCannotUseDefaultCommand()
    {
        // #14: неизвестный репозиторий отклоняется уже при назначении. Назначаем
        // с существующим, затем снимаем его конфигурацию — проверка не должна
        // откатываться на команду чужого (дефолтного) репозитория.
        _workspace.AddRepo(new RepoConfig { Name = "temp", Path = _repo });
        var (card, _) = await PrepareAsync(repo: "temp");
        Assert.True(_workspace.RemoveRepo("temp"));
        ConfigureCheck("echo unexpected");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _review.CheckMergeAsync(card.Id, new ShellService()));
        Assert.Null(_review.LastMergeCheck(card.Id));
    }

    [Fact]
    public async Task MergeCheck_TimeoutInReportOverridesSuccessfulCommand()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (card, _) = await PrepareAsync();
        const string trx = """
            <TestRun><ResultSummary outcome="Timeout">
              <Counters executed="1" passed="1" failed="0"/>
            </ResultSummary></TestRun>
            """;
        File.WriteAllText(Path.Combine(_repo, "run.xml"), trx);
        Assert.True((await _git.CommitAsync(_repo, "timed out report")).Success);
        ConfigureCheck("copy run.xml {results}\\sample.trx");

        var result = await _review.CheckMergeAsync(card.Id, new ShellService());

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(MergeCheckStatus.Failed, result.Status);
        Assert.Equal(result, _review.LastMergeCheck(card.Id));
    }

    [Fact]
    public async Task MergeCheck_CheckoutHookFailed_RemovesPartiallyCreatedWorktree()
    {
        var (card, _) = await PrepareAsync();
        ConfigureCheck("echo unexpected");
        var path = Path.Combine(_root, "post-checkout");
        File.WriteAllText(path, "#!/bin/sh\nexit 1\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var config = await _git.RunAsync(_repo, ["config", "core.hooksPath", _root.Replace('\\', '/')]);
        Assert.True(config.Success, config.Combined);

        var result = await _review.CheckMergeAsync(card.Id, new ShellService());

        Assert.Equal(MergeCheckStatus.MergeFailed, result.Status);
        Assert.Null(result.ExitCode);
        var trees = await _git.RunAsync(_repo, ["worktree", "list", "--porcelain"]);
        Assert.True(trees.Success, trees.Error);
        Assert.DoesNotContain("_checks", trees.Output);
    }

    [Fact]
    public async Task MergeCheck_UsesBothBranchesBeforeApproval_AndDoesNotAdvanceAnyRef()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (card, agent) = await PrepareAsync(policy: MergePolicy.Human);
        File.WriteAllText(Path.Combine(_repo, "base.txt"), "base");
        Assert.True((await _git.CommitAsync(_repo, "base only")).Success);
        const string command = "if exist feature.txt if exist base.txt exit /b 17";
        ConfigureCheck(command);
        var before = (await _git.RunAsync(_repo, ["show-ref"])).Output;
        var result = await _review.CheckMergeAsync(card.Id, new ShellService());
        Assert.Equal(MergeCheckStatus.Failed, result.Status);
        Assert.Equal(17, result.ExitCode);
        Assert.NotEmpty(result.Tree!);
        Assert.Equal(before, (await _git.RunAsync(_repo, ["show-ref"])).Output);
        Assert.Equal(TaskStatus.Review, _kanban.Find(card.Id)!.Status);
        Assert.False(File.Exists(Path.Combine(_repo, "feature.txt")));
        Assert.Equal(result, _review.LastMergeCheck(card.Id));
        Assert.True(await _review.IsCurrentAsync(result));

        var agentDir = _supervisor.GetSession(agent).WorkDir!;
        File.WriteAllText(Path.Combine(agentDir, "new.txt"), "later");
        Assert.True((await _git.CommitAsync(agentDir, "subsequent change")).Success);
        Assert.False(await _review.IsCurrentAsync(result));
        Assert.DoesNotContain("_checks", (await _git.RunAsync(_repo, ["worktree", "list"])).Output);
    }

    [Fact]
    public async Task MergeCheck_ConflictSkipsCommandAndCleansWorktree()
    {
        var (card, _) = await PrepareAsync(policy: MergePolicy.Human);
        File.WriteAllText(Path.Combine(_repo, "feature.txt"), "competing version");
        Assert.True((await _git.CommitAsync(_repo, "conflict")).Success);
        ConfigureCheck("exit /b 33");
        var result = await _review.CheckMergeAsync(card.Id, new ShellService());
        Assert.Equal(MergeCheckStatus.MergeFailed, result.Status);
        Assert.Null(result.ExitCode);
        Assert.Null(result.Tree);
        Assert.DoesNotContain("_checks", (await _git.RunAsync(_repo, ["worktree", "list"])).Output);
        Assert.Equal("competing version", File.ReadAllText(Path.Combine(_repo, "feature.txt")));
    }

    [Theory]
    [InlineData(0, 0, MergeCheckStatus.NoTests)]
    [InlineData(4, 0, MergeCheckStatus.Passed)]
    [InlineData(4, 1, MergeCheckStatus.Failed)]
    public async Task MergeCheck_UsesFreshTrx_AndExpiresOnSettingsOrCriteriaChange(
        int executed, int failed, MergeCheckStatus expected)
    {
        if (!OperatingSystem.IsWindows()) return;
        var (card, _) = await PrepareAsync(policy: MergePolicy.Human);
        var approved = await _review.ReviewAsync(card.Id, ReviewVerdict.Approve, null, "human");
        Assert.True(approved.Success, approved.Message);
        var trx = $"<TestRun><ResultSummary outcome='Completed'><Counters executed='{executed}' failed='{failed}' passed='{executed - failed}'/></ResultSummary></TestRun>";
        File.WriteAllText(Path.Combine(_repo, "source.xml"), trx);
        Assert.True((await _git.CommitAsync(_repo, "test input")).Success);
        const string command = "copy source.xml {results}\\sample.trx";
        ConfigureCheck(command);
        var result = await _review.CheckMergeAsync(card.Id, new ShellService());
        Assert.Equal(expected, result.Status);
        Assert.Equal(executed, result.Executed);
        Assert.True(await _review.IsCurrentAsync(result));
        ConfigureCheck("echo changed");
        Assert.False(await _review.IsCurrentAsync(result));
        ConfigureCheck(command);
        _kanban.Update(card.Id, null, null, null, "new acceptance", "human");
        Assert.False(await _review.IsCurrentAsync(result));
    }

    [Theory]
    [InlineData("exit /b 0", MergeCheckStatus.Unverified)]
    [InlineData("echo {results}", MergeCheckStatus.Unverified)]
    [InlineData("ping 127.0.0.1 -n 10 > nul", MergeCheckStatus.TimedOut)]
    public async Task MergeCheck_NoProofCannotReportGreen(string command, MergeCheckStatus expected)
    {
        if (!OperatingSystem.IsWindows()) return;
        var (card, _) = await PrepareAsync();
        ConfigureCheck(command, 1);
        var result = await _review.CheckMergeAsync(card.Id, new ShellService());
        Assert.Equal(expected, result.Status);
        Assert.DoesNotContain("_checks", (await _git.RunAsync(_repo, ["worktree", "list"])).Output);
    }

    [Fact]
    public async Task MergeCheck_CancellationRemovesTemporaryWorktreeAndReleasesReview()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (card, _) = await PrepareAsync();
        ConfigureCheck("echo running>started.txt & ping 127.0.0.1 -n 25 > nul");
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var check = _review.CheckMergeAsync(card.Id, new ShellService(), cancel.Token);
        var parent = Path.Combine(_workspace.WorkspaceRoot, "_checks");
        while (!Directory.Exists(parent) || !Directory.EnumerateFiles(parent, "started.txt", SearchOption.AllDirectories).Any())
            await Task.Delay(50, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check);
        Assert.Empty(Directory.GetDirectories(parent));
        var review = await _review.ReviewAsync(card.Id, ReviewVerdict.Reject, "retry", "human")
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(review.Success, review.Message);
    }

    [Fact]
    public async Task MergeCheck_ActualManualMergeHasTheCheckedTree()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (card, _) = await PrepareAsync(policy: MergePolicy.Human);
        ConfigureCheck("exit /b 0");
        var result = await _review.CheckMergeAsync(card.Id, new ShellService());
        var merged = await _review.MergeManuallyAsync(card.Id, "human");
        Assert.True(merged.Success, merged.Message);
        var tree = await _git.RunAsync(_repo, ["rev-parse", "HEAD^{tree}"]);
        Assert.Equal(tree.Output.Trim(), result.Tree);
        Assert.False(await _review.IsCurrentAsync(result));
    }

    [Fact]
    public async Task MergeCheck_ChangedCommandAfterRenderingRequiresAnotherClick()
    {
        var (card, _) = await PrepareAsync();
        ConfigureCheck("echo first");
        var shown = _workspace.ResolveRepo(card.Repo)!;
        ConfigureCheck("echo replaced");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _review.CheckMergeAsync(card.Id, new ShellService(), displayedRepo: shown));
        Assert.Null(_review.LastMergeCheck(card.Id));
    }

    [Fact]
    public async Task MergeCheck_DisabledByDefault()
    {
        var (card, _) = await PrepareAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => _review.CheckMergeAsync(card.Id, new ShellService()));
        Assert.Null(_review.LastMergeCheck(card.Id));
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
        var repo = _workspace.ResolveRepo("main")!;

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
        var repo = _workspace.ResolveRepo("main")!;
        var merge = await _review.MergeIntoBaseAsync(repo, card.Id);
        Assert.True(merge.Success, merge.Combined);
        Assert.True(File.Exists(Path.Combine(_repo, "feature.txt")));
        Assert.Equal(TaskStatus.Done, _kanban.Find(card.Id)!.Status); // резервация завершена, не просто снята
    }

    [Fact]
    public async Task Approve_NoAssignee_Error()
    {
        var card = _kanban.Create("Задача", repo: "main");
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
        var card = _kanban.Create("Задача", repo: "main");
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
        var card = _kanban.Create("Задача", repo: "main");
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