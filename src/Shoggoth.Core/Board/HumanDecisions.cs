using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Events;
using Shoggoth.Core.Serialization;

namespace Shoggoth.Core.Board;

public sealed record DecisionRequest(string Task, string Question, string[] Options, string Recommendation, string? Impact);

/// <summary>Открытый вопрос принадлежит конкретной попытке задачи и автору, а не текущему директору.</summary>
public sealed record HumanDecision(Guid Id, string Agent, DecisionRequest Request, bool Stale = false)
{
    public static IReadOnlyList<HumanDecision> Pending(IReadOnlyList<DomainEvent> history)
    {
        var pending = new Dictionary<Guid, HumanDecision>();
        var requirements = new Dictionary<string, (string?, string?, string?)>();
        foreach (var ev in history)
        {
            try
            {
                if (ev.Type == DomainEventTypes.DecisionAsked)
                {
                    var question = JsonSerializer.Deserialize<HumanDecision>(ev.PayloadJson, DomainJson.Options);
                    if (question?.Request is { Task: not null, Options: not null })
                        pending[question.Id] = question;
                    continue;
                }

                if (ev.Type is not (DomainEventTypes.DecisionAnswered or DomainEventTypes.TaskCreated
                    or DomainEventTypes.TaskUpdated or DomainEventTypes.TaskAssigned or DomainEventTypes.TaskDeleted
                    or DomainEventTypes.TaskStatusChanged or DomainEventTypes.TaskDescriptionVersioned)) continue;

                using var doc = JsonDocument.Parse(ev.PayloadJson);
                var payload = doc.RootElement;
                if (payload.ValueKind != JsonValueKind.Object) continue;
                string? Field(string key) => payload.TryGetProperty(key, out var item)
                    && item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                if (ev.Type == DomainEventTypes.DecisionAnswered)
                {
                    if (Guid.TryParse(Field("id"), out var id)) pending.Remove(id);
                    continue;
                }

                var task = Field("task") ?? Field("Id");
                if (task is null) continue;
                if (ev.Type is DomainEventTypes.TaskCreated or DomainEventTypes.TaskUpdated)
                {
                    var next = (Field("Description"), Field("DescriptionVersionId"), Field("AcceptanceCriteria"));
                    var same = requirements.TryGetValue(task, out var old) && old == next;
                    requirements[task] = next;
                    if (same) continue; // Переименование и приоритет не меняют смысл вопроса.
                }
                foreach (var item in pending.Values.Where(q => !q.Stale && q.Request.Task == task).ToArray())
                    pending[item.Id] = item with { Stale = true };
            }
            catch (JsonException)
            {
                // Частично записанная строка не должна скрыть остальные вопросы.
            }
        }
        return pending.Values.ToArray();
    }
}

public sealed partial class KanbanService
{
    internal void AskHuman(AgentId agent, string json)
    {
        var request = JsonSerializer.Deserialize<DecisionRequest>(json, DomainJson.Options);
        static bool Invalid(string? s, int max) => string.IsNullOrWhiteSpace(s) || s.Length > max;
        if (request is null || Invalid(request.Task, 100) || Invalid(request.Question, 1000)
            || Invalid(request.Recommendation, 500) || Invalid(request.Impact, 1000)
            || request.Options is not { Length: >= 2 and <= 5 }
            || request.Options.Any(o => Invalid(o, 300))
            || request.Options.Select(o => o.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != request.Options.Length)
            throw new InvalidOperationException("ask_human: укажите задачу, вопрос, 2–5 разных вариантов, рекомендацию и последствия.");

        lock (_gate)
        {
            if (Find(request.Task) is null or { Status: TaskStatus.Done })
                throw new InvalidOperationException("ask_human: задача не найдена или уже завершена.");
            if (HumanDecision.Pending(_events.Read()).Any(q =>
                !q.Stale && q.Request.Task == request.Task && q.Agent == agent.Value))
                throw new InvalidOperationException("ask_human: по задаче уже есть вопрос без ответа.");

            _events.Append(new DomainEvent
            {
                Type = DomainEventTypes.DecisionAsked,
                Actor = Actors.Agent(agent.Value),
                PayloadJson = JsonSerializer.Serialize(new HumanDecision(Guid.NewGuid(), agent.Value, request), DomainJson.Options),
            });
            // USER_ATTENTION: вопрос человеку — сигнал «посмотри на меня».
            Attention?.Record(agent.Value, AttentionSignalKind.Question, request.Question);
        }
    }

    // Один lock с Move/Assign/Update. Между проверкой актуальности и записью
    // ответа не может вклиниться новая попытка или ответ из второй вкладки.
    internal bool AnswerDecision(Guid id, Action<HumanDecision> deliver)
    {
        lock (_gate)
        {
            var pending = HumanDecision.Pending(_events.Read()).FirstOrDefault(q => q.Id == id);
            if (pending is null || pending.Stale || Find(pending.Request.Task) is null) return false;
            deliver(pending);
            ConfirmDecision(id);
            return true;
        }
    }

    internal void ConfirmDecision(Guid id) => _events.Append(new DomainEvent
    {
        Type = DomainEventTypes.DecisionAnswered,
        Actor = Actors.Human,
        PayloadJson = JsonSerializer.Serialize(new { id }),
    });
}
