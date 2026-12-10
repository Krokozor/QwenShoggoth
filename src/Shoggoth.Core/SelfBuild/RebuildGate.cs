using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Runtime;
using TaskStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Core.SelfBuild;

public sealed record GateResult(bool Ok, string Reason);

/// <summary>
/// Квота тишины (DESIGN.md §17.1, решение владельца): самосборка доступна,
/// когда все агенты отчитались — нет Running-агентов, нет задач in_progress,
/// inbox'ы пусты. Детерминированная проверка в рантайме, не правило в промпте.
/// </summary>
public static class RebuildGate
{
    public static GateResult Check(AgentSupervisor supervisor, KanbanService kanban)
    {
        var running = supervisor.Sessions
            .Where(session => session.Running || session.Agent.State == AgentState.Running)
            .ToList();
        if (running.Count > 0)
        {
            return new GateResult(false,
                "Агенты работают: " +
                string.Join(", ", running.Select(session => session.Agent.Name)));
        }

        var inProgress = kanban.List(TaskStatus.InProgress);
        if (inProgress.Count > 0)
        {
            return new GateResult(false,
                "Задачи в работе: " +
                string.Join(", ", inProgress.Select(card => card.Id)));
        }

        var withInbox = supervisor.Sessions
            .Where(session => session.Inbox.Count > 0)
            .ToList();
        if (withInbox.Count > 0)
        {
            return new GateResult(false,
                "Неразобранные сообщения: " +
                string.Join(", ", withInbox.Select(session => session.Agent.Name)));
        }

        return new GateResult(true, "Квота тишины: все агенты отчитались");
    }
}