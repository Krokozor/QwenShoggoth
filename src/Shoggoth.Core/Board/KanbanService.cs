using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Events;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Storage;

namespace Shoggoth.Core.Board;

/// <summary>
/// Канбан-сервис (DESIGN.md §6): мутации идут через события (event-sourced),
/// tasks.json — материализованный кэш. Актор — "human", "director", "agent:&lt;id&gt;".
/// Счётчик id задач восстанавливается с доски (устойчив к рестарту, §8.3).
/// </summary>
public sealed class KanbanService
{
    private readonly ITaskBoard _board;
    private readonly IEventLog _events;
    private readonly object _gate = new();
    private int _taskCounter;

    /// <summary>Доска изменилась (создание/перемещение/назначение) — для live-UI.</summary>
    public event Action? Changed;

    public KanbanService(ITaskBoard board, IEventLog events)
    {
        _board = board;
        _events = events;
        foreach (var card in board.Load())
        {
            if (TryParseTaskId(card.Id, out var number))
            {
                _taskCounter = Math.Max(_taskCounter, number);
            }
        }
    }

    public TaskCard Create(
        string title,
        string actor = "human",
        string description = "",
        string? repo = null,
        int priority = 0,
        string acceptanceCriteria = "",
        MergePolicy mergePolicy = MergePolicy.Director)
    {
        lock (_gate)
        {
            var card = new TaskCard
            {
                Id = $"T-{++_taskCounter}",
                Title = title,
                Description = description,
                Status = TaskStatus.Backlog,
                CreatedBy = actor,
                Repo = repo,
                Priority = priority,
                AcceptanceCriteria = acceptanceCriteria,
                MergePolicy = mergePolicy,
            };
            _board.Save(card);
            _events.Append(new DomainEvent
            {
                Type = "task.created",
                PayloadJson = JsonSerializer.Serialize(card, DomainJson.Options),
                Actor = actor,
            });
            Changed?.Invoke();
            return card;
        }
    }

    public TaskCard? Move(string taskId, TaskStatus status, string actor)
    {
        lock (_gate)
        {
            var card = Find(taskId);
            if (card is null)
            {
                return null;
            }

            var from = card.Status;
            if (!IsTransitionAllowed(from, status))
            {
                throw new InvalidOperationException(
                    $"Недопустимый переход задачи: {from} → {status} " +
                    "(Done терминально и достижим только из Review, DESIGN §15)");
            }

            card.Status = status;
            card.UpdatedAt = DateTimeOffset.UtcNow;
            _board.Save(card);
            _events.Append(new DomainEvent
            {
                Type = "task.status_changed",
                PayloadJson = JsonSerializer.Serialize(
                    new { task = taskId, from = from.ToString(), to = status.ToString() },
                    DomainJson.Options),
                Actor = actor,
            });
            Changed?.Invoke();
            return card;
        }
    }

    public TaskCard? Assign(string taskId, AgentId? agentId, string actor)
    {
        lock (_gate)
        {
            var card = Find(taskId);
            if (card is null)
            {
                return null;
            }

            card.Assignee = agentId;
            card.UpdatedAt = DateTimeOffset.UtcNow;
            _board.Save(card);
            _events.Append(new DomainEvent
            {
                Type = "task.assigned",
                PayloadJson = JsonSerializer.Serialize(
                    new { task = taskId, assignee = agentId?.Value }, DomainJson.Options),
                Actor = actor,
            });
            Changed?.Invoke();
            return card;
        }
    }

    /// <summary>
    /// Правка полей карточки (null — поле не меняется). Событие task.updated.
    /// </summary>
    public TaskCard? Update(
        string taskId,
        string? title,
        string? description,
        int? priority,
        string? acceptanceCriteria,
        string actor)
    {
        lock (_gate)
        {
            var card = Find(taskId);
            if (card is null)
            {
                return null;
            }

            if (title is not null)
            {
                card.Title = title;
            }

            if (description is not null)
            {
                card.Description = description;
            }

            if (priority is not null)
            {
                card.Priority = priority.Value;
            }

            if (acceptanceCriteria is not null)
            {
                card.AcceptanceCriteria = acceptanceCriteria;
            }

            card.UpdatedAt = DateTimeOffset.UtcNow;
            _board.Save(card);
            _events.Append(new DomainEvent
            {
                Type = "task.updated",
                PayloadJson = JsonSerializer.Serialize(card, DomainJson.Options),
                Actor = actor,
            });
            Changed?.Invoke();
            return card;
        }
    }

    /// <summary>
    /// Удалить карточку (история остаётся в event-логе — source of truth, §6.2).
    /// </summary>
    public bool Delete(string taskId, string actor)
    {
        lock (_gate)
        {
            var card = Find(taskId);
            if (card is null)
            {
                return false;
            }

            _board.Delete(taskId);
            _events.Append(new DomainEvent
            {
                Type = "task.deleted",
                PayloadJson = JsonSerializer.Serialize(new { task = taskId }, DomainJson.Options),
                Actor = actor,
            });
            Changed?.Invoke();
            return true;
        }
    }

    public TaskCard? Find(string taskId) =>
        _board.Load().FirstOrDefault(card => card.Id == taskId);

    /// <summary>
    /// Машинa состояний канбана (волна 2, P3-16, DESIGN §15): Done — терминальное
    /// состояние и достижимо только из Review (критерий done = review approve +
    /// мердж). Прочие переходы свободны (осознанный допуск: канбан — рабочий
    /// инструмент директора и человека).
    /// </summary>
    public static bool IsTransitionAllowed(TaskStatus from, TaskStatus to)
    {
        if (from == to)
        {
            return true;
        }

        if (from == TaskStatus.Done)
        {
            return false;
        }

        return to != TaskStatus.Done || from == TaskStatus.Review;
    }

    public IReadOnlyList<TaskCard> List(TaskStatus? status = null)
    {
        var cards = _board.Load();
        return status is null ? cards : cards.Where(card => card.Status == status).ToList();
    }

    private static bool TryParseTaskId(string id, out int number)
    {
        number = 0;
        if (!id.StartsWith("T-", StringComparison.Ordinal) || id.Length < 3)
        {
            return false;
        }

        return int.TryParse(id[2..], out number) && number > 0;
    }
}