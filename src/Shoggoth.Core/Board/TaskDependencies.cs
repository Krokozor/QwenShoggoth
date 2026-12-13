using System.Collections.Immutable;

namespace Shoggoth.Core.Board;

public sealed record TaskReadiness(bool Ready, string Reason);

public static class TaskDependencies
{
    // Called inside the same KanbanService lock as the write, so concurrent links cannot form a cycle.
    internal static ImmutableArray<string> Validate(string task, IReadOnlyList<string> requested,
        IReadOnlyList<TaskCard> cards)
    {
        var ids = requested.Select(id => id.Trim()).Where(id => id != "").Distinct().ToImmutableArray();
        var board = cards.ToDictionary(card => card.Id);
        var visited = new HashSet<string>();
        var pending = new Stack<string>(ids);
        while (pending.TryPop(out var id))
        {
            if (id == task) throw new InvalidOperationException($"Цикл зависимостей через {task}.");
            if (!visited.Add(id)) continue;
            if (!board.TryGetValue(id, out var card))
                throw new InvalidOperationException($"Зависимость {id} не найдена в проекте.");
            foreach (var blocker in card.DependsOn) pending.Push(blocker);
        }
        return ids;
    }

    public static IReadOnlyDictionary<string, TaskReadiness> Evaluate(IReadOnlyList<TaskCard> cards)
    {
        var board = cards.ToDictionary(card => card.Id);
        return cards.ToDictionary(card => card.Id, Classify);

        TaskReadiness Classify(TaskCard card)
        {
            var waiting = card.DependsOn.Where(id => board.GetValueOrDefault(id)?.Status != TaskStatus.Done)
                .Select(id => board.ContainsKey(id) ? id : $"{id} (удалена)").ToArray();
            if (waiting.Length > 0) return new(false, "Зависит от " + string.Join(", ", waiting));
            if (card.Status != TaskStatus.Backlog) return new(false, $"Статус {card.Status}");
            if (card.Assignee != null) return new(false, "Уже назначена");
            return new(true, "Готова к старту");
        }
    }
}
