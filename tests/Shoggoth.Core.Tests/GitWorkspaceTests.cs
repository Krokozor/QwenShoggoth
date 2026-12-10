using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Git;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Git;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// GitWorkspace на реальном временном репозитории: ветки задачи/агента,
/// идемпотентность, мердж ветки агента в ветку задачи.
/// </summary>
public class GitWorkspaceTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_ws_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly GitService _git = new();
    private readonly string _repo;
    private readonly GitWorkspace _workspace;

    public GitWorkspaceTests()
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
            _git,
            [new RepoConfig { Name = "main", Path = _repo }],
            Path.Combine(_root, "workspaces"));
    }

    [Fact]
    public async Task EnsureWorktree_CreatesBranchesAndDirectory()
    {
        var result = await _workspace.EnsureWorktreeAsync(Repo(), "T-1", "agent1");

        Assert.True(result.Success, result.Combined);
        Assert.True(Directory.Exists(_workspace.GetWorktreePath("T-1", "agent1")));
        Assert.True(await _git.BranchExistsAsync(_repo, "task/T-1"));
        Assert.True(await _git.BranchExistsAsync(_repo, "agents/T-1/agent1"));
    }

    [Fact]
    public async Task EnsureWorktree_Idempotent()
    {
        await _workspace.EnsureWorktreeAsync(Repo(), "T-1", "agent1");
        var second = await _workspace.EnsureWorktreeAsync(Repo(), "T-1", "agent1");

        Assert.True(second.Success, second.Combined);
    }

    [Fact]
    public async Task MergeAgentIntoTask_MergesChanges()
    {
        await _workspace.EnsureWorktreeAsync(Repo(), "T-1", "agent1");
        var worktree = _workspace.GetWorktreePath("T-1", "agent1");

        File.WriteAllText(Path.Combine(worktree, "feature.txt"), "code");
        var commit = await _git.CommitAsync(worktree, "agent feature");
        Assert.True(commit.Success, commit.Combined);

        var merge = await _workspace.MergeAgentIntoTaskAsync(Repo(), "T-1", "agent1");
        Assert.True(merge.Success, merge.Combined);

        // в worktree задачи должен появиться файл из ветки агента
        Assert.True(File.Exists(Path.Combine(_workspace.GetTaskWorktreePath("T-1"), "feature.txt")));
    }

    private RepoConfig Repo() =>
        _workspace.ResolveRepo(null) ?? throw new InvalidOperationException("репозиторий не найден");

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }
}

/// <summary>
/// AssignTask создаёт worktree и проставляет WorkDir сессии;
/// RestoreSessions пересчитывает WorkDir детерминированно.
/// </summary>
public class AssignTaskWorktreeTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_assign_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly GitService _git = new();
    private readonly string _dataDir;
    private readonly GitWorkspace _workspace;
    private readonly AgentSupervisor _supervisor;
    private readonly KanbanService _kanban;

    public AssignTaskWorktreeTests()
    {
        var repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(repo);
        _git.RunAsync(repo, ["init", "-b", "main"]).GetAwaiter().GetResult();
        _git.RunAsync(repo, ["config", "user.email", "test@shoggoth"]).GetAwaiter().GetResult();
        _git.RunAsync(repo, ["config", "user.name", "Shoggoth Test"]).GetAwaiter().GetResult();
        File.WriteAllText(Path.Combine(repo, "README.md"), "# test");
        _git.RunAsync(repo, ["add", "."]).GetAwaiter().GetResult();
        _git.RunAsync(repo, ["commit", "-m", "init"]).GetAwaiter().GetResult();

        _workspace = new GitWorkspace(
            _git, [new RepoConfig { Name = "main", Path = repo }],
            Path.Combine(_root, "workspaces"));

        _dataDir = Path.Combine(_root, "data");
        (_kanban, _supervisor) = CreateSupervisorStack();
    }

    private (KanbanService Kanban, AgentSupervisor Supervisor) CreateSupervisorStack()
    {
        var store = new JsonFileStore(_dataDir);
        var events = new FileEventLog(store);
        var kanban = new KanbanService(new JsonTaskBoard(store), events);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => new ScriptedLlmClient());
        var supervisor = new AgentSupervisor(
            new InMemoryToolRegistry(), events, kanban, slots,
            new FileAgentStore(store), gitWorkspace: _workspace);
        supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
        return (kanban, supervisor);
    }

    [Fact]
    public async Task AssignTask_CreatesWorktree_SetsWorkDir()
    {
        var card = _kanban.Create("Задача");
        var agentId = _supervisor.Spawn("worker", "Worker-1");

        await _supervisor.AssignTask(agentId, card.Id);

        var session = _supervisor.GetSession(agentId);
        Assert.NotNull(session.WorkDir);
        Assert.True(Directory.Exists(session.WorkDir));
        Assert.Equal(card.Id, session.Agent.CurrentTaskId);
    }

    [Fact]
    public async Task RestoreSessions_RecomputesWorkDir()
    {
        var card = _kanban.Create("Задача");
        var agentId = _supervisor.Spawn("worker", "Worker-1");
        await _supervisor.AssignTask(agentId, card.Id);

        // «рестарт»: новый стек сервисов на том же data-каталоге
        var (kanban2, supervisor2) = CreateSupervisorStack();
        var restored = supervisor2.RestoreSessions();

        Assert.Equal(1, restored);
        var session = supervisor2.GetSession(agentId);
        Assert.NotNull(session.WorkDir);
        Assert.True(Directory.Exists(session.WorkDir));
        Assert.Equal(card.Id, session.Agent.CurrentTaskId);
        Assert.NotNull(kanban2.Find(card.Id));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }
}