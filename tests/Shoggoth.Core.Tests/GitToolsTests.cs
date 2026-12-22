using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Git;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Git;
using Shoggoth.Infrastructure.Git;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Git-тулзы в worktree агента: status/diff/log/commit + поведение без workdir.
/// </summary>
public class GitToolsTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_gitools_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly GitService _git = new();
    private readonly GitWorkspace _workspace;
    private readonly string _worktree;
    private readonly ToolContext _context;

    public GitToolsTests()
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

        var ensured = _workspace.EnsureWorktreeAsync(
                _workspace.ResolveRepo("main")!, "T-1", "agent1")
            .GetAwaiter().GetResult();
        Assert.True(ensured.Success, ensured.Combined);

        _worktree = _workspace.GetWorktreePath("T-1", "agent1");
        _context = new ToolContext
        {
            AgentId = AgentId.New(),
            WorkDir = _worktree,
            TaskId = "T-1",
        };
    }

    [Fact]
    public async Task Status_ShowsAgentBranch()
    {
        var result = await new GitStatusTool(_git).ExecuteAsync("{}", _context);

        Assert.Contains("exit 0", result);
        Assert.Contains("agents/T-1/agent1", result);
    }

    [Fact]
    public async Task NoWorkDir_Error()
    {
        var context = new ToolContext { AgentId = AgentId.New() };

        var result = await new GitStatusTool(_git).ExecuteAsync("{}", context);

        Assert.StartsWith("Error", result);
    }

    [Fact]
    public async Task Commit_ThenLog_Contains()
    {
        File.WriteAllText(Path.Combine(_worktree, "a.txt"), "a");

        var commit = await new GitCommitTool(_git).ExecuteAsync(
            "{\"message\":\"test commit\"}", _context);
        Assert.Contains("exit 0", commit);

        var log = await new GitLogTool(_git).ExecuteAsync("{}", _context);
        Assert.Contains("test commit", log);
    }

    [Fact]
    public async Task Commit_PathsString_OnlyThatFile()
    {
        // D-3 (волна 4): модель сериализовала один путь строкой («paths»: "a.txt")
        // — коммит должен захватить только этот файл, а не всё (add -A).
        File.WriteAllText(Path.Combine(_worktree, "a.txt"), "a");
        File.WriteAllText(Path.Combine(_worktree, "b.txt"), "b");

        var commit = await new GitCommitTool(_git).ExecuteAsync(
            "{\"message\":\"only a\",\"paths\":\"a.txt\"}", _context);
        Assert.Contains("exit 0", commit);

        // b.txt остался незакоммиченным — значит add -A НЕ выполнялся
        var status = await new GitStatusTool(_git).ExecuteAsync("{}", _context);
        Assert.Contains("b.txt", status);

        var log = await new GitLogTool(_git).ExecuteAsync("{}", _context);
        Assert.Contains("only a", log);
    }

    [Fact]
    public async Task Commit_MissingMessage_Error()
    {
        var result = await new GitCommitTool(_git).ExecuteAsync("{}", _context);

        Assert.StartsWith("Error", result);
    }

    [Fact]
    public async Task Diff_ShowsChanges()
    {
        File.WriteAllText(Path.Combine(_worktree, "README.md"), "# test\nmarker-line");

        var diff = await new GitDiffTool(_git).ExecuteAsync("{}", _context);

        Assert.Contains("marker-line", diff);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }
}

/// <summary>
/// merge_branch: политика Human — отказ; неизвестный агент — ошибка;
/// политика Director — мердж ветки агента в ветку задачи.
/// </summary>
public class MergeBranchToolTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_merge_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly GitService _git = new();
    private readonly GitWorkspace _workspace;
    private readonly KanbanService _kanban;
    private readonly AgentSupervisor _supervisor;

    public MergeBranchToolTests()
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

    private static ToolContext NewContext() => new() { AgentId = AgentId.New() };

    [Fact]
    public async Task PolicyHuman_Rejected()
    {
        var card = _kanban.Create("Задача", repo: "main", mergePolicy: MergePolicy.Human);
        var agentId = _supervisor.Spawn("worker", "Worker-1");
        await _supervisor.AssignTask(agentId, card.Id);

        var tool = new MergeBranchTool(_workspace, _kanban, _supervisor);
        var result = await tool.ExecuteAsync(
            $"{{\"task_id\":\"{card.Id}\",\"agent\":\"Worker-1\"}}", NewContext());

        Assert.Contains("human", result);
    }

    [Fact]
    public async Task UnknownAgent_Error()
    {
        var card = _kanban.Create("Задача");

        var tool = new MergeBranchTool(_workspace, _kanban, _supervisor);
        var result = await tool.ExecuteAsync(
            $"{{\"task_id\":\"{card.Id}\",\"agent\":\"Призрак\"}}", NewContext());

        Assert.StartsWith("Error", result);
    }

    [Fact]
    public async Task DirectorPolicy_MergesAgentBranch()
    {
        var card = _kanban.Create("Задача", repo: "main"); // MergePolicy.Director по умолчанию
        var agentId = _supervisor.Spawn("worker", "Worker-1");
        await _supervisor.AssignTask(agentId, card.Id);

        var worktree = _supervisor.GetSession(agentId).WorkDir!;
        File.WriteAllText(Path.Combine(worktree, "feature.txt"), "code");
        var commit = await _git.CommitAsync(worktree, "agent feature");
        Assert.True(commit.Success, commit.Combined);

        var tool = new MergeBranchTool(_workspace, _kanban, _supervisor);
        var result = await tool.ExecuteAsync(
            $"{{\"task_id\":\"{card.Id}\",\"agent\":\"Worker-1\"}}", NewContext());

        Assert.Contains("смержена", result);
        Assert.True(File.Exists(Path.Combine(_workspace.GetTaskWorktreePath(card.Id), "feature.txt")));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }
}