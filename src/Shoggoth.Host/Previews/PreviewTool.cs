using Shoggoth.Core.Board;
using Shoggoth.Core.Git;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Tools;
using TaskStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Host.Previews;

/// <summary>The host owns the executable and arguments. The caller only controls its own job.</summary>
public sealed class PreviewTool(LaunchGateway gateway, GitWorkspace workspace, KanbanService board) : ITool
{
    public ToolDefinition Definition { get; } = new()
    {
        Name = "worktree_launch",
        Description = "Управляемая сборка или предпросмотр своей задачи через общую очередь. start ставит в очередь, status показывает результат, stop отменяет. Используй вместо параллельного запуска сборки в shell.",
        ParametersJsonSchema = """{"type":"object","properties":{"action":{"type":"string","enum":["start","status","stop"]}},"required":["action"]}"""
    };

    public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var args = ToolArguments.Parse(argumentsJson);
        if (context.TaskId == null || workspace.ProjectId == null) return Task.FromResult("Error: нет задачи");
        var key = new LaunchKey(workspace.ProjectId, context.TaskId, context.AgentId.Value);
        try { return Task.FromResult(Apply(key, ToolArguments.GetString(args, "action"))); }
        catch (InvalidOperationException ex) { return Task.FromResult("Error: " + ex.Message); }
    }

    public string Apply(LaunchKey key, string? action)
    {
        var recipe = gateway.Recipe(key.Project);
        var card = board.Find(key.TaskId);
        if (key.Project != workspace.ProjectId || card?.Assignee?.Value != key.Agent || recipe == null)
            throw new InvalidOperationException("Запуск недоступен для этой задачи.");
        switch (action)
        {
            case "start":
                var repo = workspace.ResolveRepo(card.Repo);
                if (repo == null || recipe.Repo != repo.Name || card.Status == TaskStatus.Done)
                    throw new InvalidOperationException("Нет команды для этого репозитория или задача закрыта.");
                gateway.Enqueue(key, recipe, async token =>
                {
                    if (!IsCurrent(key, repo) || !(await workspace.CheckAgentWorktreeAsync(
                        repo, key.TaskId, key.Agent, token)).Success || !IsCurrent(key, repo))
                        throw new InvalidOperationException("Назначение или рабочая копия изменились.");
                    return workspace.GetWorktreePath(key.TaskId, key.Agent);
                });
                break;
            case "stop": gateway.Cancel(key); break;
            case "status": break;
            default: throw new InvalidOperationException("Укажите start, status или stop.");
        }
        var state = gateway.Get(key);
        return state == null ? "Нет запусков" : $"{state.Phase} · {state.Detail} {state.Url}";
    }

    private bool IsCurrent(LaunchKey key, RepoConfig repo)
    {
        var current = board.Find(key.TaskId);
        return current?.Assignee?.Value == key.Agent && current.Status != TaskStatus.Done &&
            ReferenceEquals(workspace.ResolveRepo(current.Repo), repo);
    }
}
