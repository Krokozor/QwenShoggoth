using Shoggoth.Core.Board;
using Shoggoth.Core.Git;

namespace Shoggoth.Host.Components;

/// <summary>Два разных этапа слияния в ReviewService. Диапазон показывает коммиты источника от общей базы.</summary>
public sealed record ReviewDiff(string Title, string Range)
{
    public static ReviewDiff? ForAgent(TaskCard card, string? projectId = null) =>
        card.Assignee is { } agent
            ? new("Исполнитель → задача",
                $"{GitWorkspace.GetTaskBranch(card.Id, projectId)}...{GitWorkspace.GetAgentBranch(card.Id, agent.Value, projectId)}")
            : null;

    public static ReviewDiff ForTask(TaskCard card, string baseBranch, string? projectId = null) =>
        new("Задача → основная ветка", $"{baseBranch}...{GitWorkspace.GetTaskBranch(card.Id, projectId)}");
}
