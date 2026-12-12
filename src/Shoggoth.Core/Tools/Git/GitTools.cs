using System.Globalization;
using Shoggoth.Core.Board;
using Shoggoth.Core.Git;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;

namespace Shoggoth.Core.Tools.Git;

/// <summary>
/// Git-тулзы агентов (DESIGN.md §9.3): работают в cwd агента (ToolContext.WorkDir —
/// его worktree). merge_branch — под политику мерджа задачи; воркерам запрещён
/// через DeniedTools профиля (данные, не код).
/// </summary>
public static class GitTools
{
    public static void RegisterAll(
        InMemoryToolRegistry registry,
        IGitService git,
        GitWorkspace? workspace,
        KanbanService? kanban,
        AgentSupervisor? supervisor)
    {
        registry.Register(new GitStatusTool(git));
        registry.Register(new GitDiffTool(git));
        registry.Register(new GitLogTool(git));
        registry.Register(new GitCommitTool(git));
        if (workspace is not null && kanban is not null && supervisor is not null)
        {
            registry.Register(new MergeBranchTool(workspace, kanban, supervisor));
        }
    }
}

public static class GitToolFormat
{
    public const string NoWorkDir =
        "Error: у агента нет рабочей директории (worktree не настроен: назначь задачу " +
        "или настрой config/repos.json)";

    public static string Format(GitResult result)
    {
        if (result.Success)
        {
            var output = result.Output.Trim();
            return output.Length == 0 ? "exit 0 (пустой вывод)" : $"exit 0\n{output}";
        }

        return $"exit {result.ExitCode}\n{result.Combined.Trim()}";
    }
}

public sealed class GitStatusTool : ITool
{
    private readonly IGitService _git;

    public GitStatusTool(IGitService git) => _git = git;

    public ToolDefinition Definition { get; } = new()
    {
        Name = ToolNames.GitStatus,
        Description = "git status in the agent's worktree: branch, staged/unstaged changes, untracked files.",
        ParametersJsonSchema = """{"type":"object","properties":{}}""",
    };

    public async Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        if (context.WorkDir is null)
        {
            return GitToolFormat.NoWorkDir;
        }

        return GitToolFormat.Format(await _git.StatusAsync(context.WorkDir, cancellationToken));
    }
}

public sealed class GitDiffTool : ITool
{
    private readonly IGitService _git;

    public GitDiffTool(IGitService git) => _git = git;

    public ToolDefinition Definition { get; } = new()
    {
        Name = ToolNames.GitDiff,
        Description = "git diff in the agent's worktree: uncommitted changes (or against the given target).",
        ParametersJsonSchema =
            """{"type":"object","properties":{"target":{"type":"string","description":"Comparison target (branch/commit); empty - uncommitted changes"}}}""",
    };

    public async Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        if (context.WorkDir is null)
        {
            return GitToolFormat.NoWorkDir;
        }

        using var document = ToolArguments.Parse(argumentsJson);
        var target = ToolArguments.GetString(document, "target");
        return GitToolFormat.Format(await _git.DiffAsync(context.WorkDir, target, cancellationToken));
    }
}

public sealed class GitLogTool : ITool
{
    private readonly IGitService _git;

    public GitLogTool(IGitService git) => _git = git;

    public ToolDefinition Definition { get; } = new()
    {
        Name = ToolNames.GitLog,
        Description = "Commit history of the agent's worktree (--oneline).",
        ParametersJsonSchema =
            """{"type":"object","properties":{"count":{"type":"integer","description":"How many commits (default 10)"}}}""",
    };

    public async Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        if (context.WorkDir is null)
        {
            return GitToolFormat.NoWorkDir;
        }

        using var document = ToolArguments.Parse(argumentsJson);
        var count = Math.Clamp(ToolArguments.GetInt(document, "count", 10), 1, 100);
        return GitToolFormat.Format(await _git.LogAsync(context.WorkDir, count, cancellationToken));
    }
}

public sealed class GitCommitTool : ITool
{
    private readonly IGitService _git;

    public GitCommitTool(IGitService git) => _git = git;

    public ToolDefinition Definition { get; } = new()
    {
        Name = ToolNames.GitCommit,
        Description = "Commit changes in the agent's worktree: add (paths or all) + commit -m message.",
        ParametersJsonSchema =
            """{"type":"object","properties":{"message":{"type":"string","description":"Commit message"},"paths":{"type":"array","items":{"type":"string"},"description":"Paths to add; empty - all changes (add -A)"}},"required":["message"]}""",
    };

    public async Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        if (context.WorkDir is null)
        {
            return GitToolFormat.NoWorkDir;
        }

        using var document = ToolArguments.Parse(argumentsJson);
        var message = ToolArguments.GetString(document, "message");
        if (string.IsNullOrWhiteSpace(message))
        {
            return "Error: обязателен message";
        }

        var paths = ToolArguments.GetStringArray(document, "paths");
        return GitToolFormat.Format(
            await _git.CommitAsync(context.WorkDir, message, paths, cancellationToken));
    }
}

public sealed class MergeBranchTool : ITool
{
    private readonly GitWorkspace _workspace;
    private readonly KanbanService _kanban;
    private readonly AgentSupervisor _supervisor;

    public MergeBranchTool(GitWorkspace workspace, KanbanService kanban, AgentSupervisor supervisor)
    {
        _workspace = workspace;
        _kanban = kanban;
        _supervisor = supervisor;
    }

    public ToolDefinition Definition { get; } = new()
    {
        Name = ToolNames.MergeBranch,
        Description = "Merge the agent's branch into the task branch (according to the task's merge policy). " +
                      "Policy human - the merge is performed by a human through the UI.",
        ParametersJsonSchema =
            """{"type":"object","properties":{"task_id":{"type":"string"},"agent":{"type":"string","description":"Id or name of the agent whose branch is merged"}},"required":["task_id","agent"]}""",
    };

    public async Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        using var document = ToolArguments.Parse(argumentsJson);
        var taskId = ToolArguments.GetString(document, "task_id");
        var agentRef = ToolArguments.GetString(document, "agent");
        if (string.IsNullOrWhiteSpace(taskId) || string.IsNullOrWhiteSpace(agentRef))
        {
            return "Error: обязательны task_id и agent";
        }

        var card = _kanban.Find(taskId);
        if (card is null)
        {
            return $"Error: задача {taskId} не найдена";
        }

        if (card.MergePolicy == MergePolicy.Human)
        {
            return "Error: политика задачи — human, мердж выполняет человек через UI";
        }

        var repo = _workspace.ResolveRepo(card.Repo);
        if (repo is null)
        {
            return "Error: репозиторий для задачи не настроен (config/repos.json)";
        }

        var session = _supervisor.FindAgent(agentRef);
        if (session is null)
        {
            return $"Error: агент '{agentRef}' не найден";
        }

        var result = await _workspace.MergeAgentIntoTaskAsync(
            repo, taskId, session.Agent.Id.Value, cancellationToken);
        return result.Success
            ? $"Ветка агента {session.Agent.Id.Value} смержена в {taskId}.\n{result.Output.Trim()}"
            : $"Error: мердж не удался (exit {result.ExitCode}):\n{result.Combined.Trim()}";
    }
}