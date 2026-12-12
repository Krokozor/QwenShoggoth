using Shoggoth.Core.Board;
using Shoggoth.Core.Git;

namespace Shoggoth.Host.Components;

/// <summary>Два разных этапа слияния в ReviewService. Диапазон показывает коммиты источника от общей базы.</summary>
public sealed record ReviewDiff(string Title, string Range)
{
    public static ReviewDiff? ForAgent(TaskCard card) =>
        card.Assignee is { } agent
            ? new("Исполнитель → задача",
                $"{GitWorkspace.GetTaskBranch(card.Id)}...{GitWorkspace.GetAgentBranch(card.Id, agent.Value)}")
            : null;

    public static ReviewDiff ForTask(TaskCard card, string baseBranch) =>
        new("Задача → основная ветка", $"{baseBranch}...{GitWorkspace.GetTaskBranch(card.Id)}");
}
