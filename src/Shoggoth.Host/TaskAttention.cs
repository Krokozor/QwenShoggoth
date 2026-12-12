using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Events;
using Shoggoth.Core.Runtime;
using TaskStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Host;

public enum AttentionKind { ManualMerge, Blocked, Failure, Review }

/// <summary>Одна строка на задачу активного проекта. Решения остаются в штатной карточке.</summary>
public sealed record TaskAttention(TaskCard Card, AttentionKind Kind, string Detail, string? ChatId, int Failures = 0)
{
    public static IReadOnlyList<TaskAttention> Build(
        IReadOnlyList<TaskCard> cards, IEnumerable<AgentSession> sessions, IReadOnlyList<DomainEvent> history)
    {
        var agents = sessions.ToDictionary(s => s.Agent.Id);
        var stages = new Dictionary<string, Stage>(StringComparer.Ordinal);
        foreach (var card in cards)
        {
            if (card.Status is TaskStatus.Done or TaskStatus.Backlog) continue;
            var session = card.Assignee is { } id ? agents.GetValueOrDefault(id) : null;
            stages[card.Id] = new Stage(card, session);
        }

        // Один хронологический проход по снимку, уже прочитанному для ленты.
        foreach (var entry in history)
        {
            if (entry.Type is not (DomainEventTypes.TaskCreated
                or DomainEventTypes.TaskStatusChanged or DomainEventTypes.TaskAssigned
                or DomainEventTypes.ReviewApprovedAwaitingHuman or DomainEventTypes.AgentTurnFailed
                or DomainEventTypes.TaskDescriptionVersioned or DomainEventTypes.TaskUpdated)) continue;

            try
            {
                using var document = JsonDocument.Parse(entry.PayloadJson);
                var payload = document.RootElement;
                if (payload.ValueKind != JsonValueKind.Object) continue;
                var taskId = Field(payload, "task") ?? Field(payload, "Id");
                if (taskId is not null && stages.TryGetValue(taskId, out var stage))
                    stage.Apply(entry, payload);
            }
            catch (JsonException)
            {
                // Отдельная битая запись журнала не должна скрыть остальные карточки.
            }
        }

        return stages.Values.Select(s => s.Summary()).OfType<TaskAttention>()
            .OrderBy(item => item.Kind)
            .ThenByDescending(item => item.Card.Priority)
            .ThenBy(item => item.Card.Id, StringComparer.Ordinal).ToList();
    }

    private static string? Field(JsonElement payload, string key) =>
        payload.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString() : null;

    // TaskCreated и TaskUpdated содержат полный снимок карточки. Изменения
    // заголовка или приоритета не влияют на результат работы исполнителя.
    private readonly record struct Requirements(string? Description, string? Version, string? Criteria)
    {
        public static Requirements From(JsonElement payload) => new(
            Field(payload, nameof(TaskCard.Description)),
            Field(payload, nameof(TaskCard.DescriptionVersionId)),
            Field(payload, nameof(TaskCard.AcceptanceCriteria)));
    }

    private sealed class Stage
    {
        private readonly TaskCard _card;
        private readonly string? _chat;
        private readonly string? _error;
        private readonly DateTimeOffset? _errorAt;
        private DateTimeOffset _attemptStarted;
        private Requirements? _requirements;
        private string? _reason;
        private bool _approved;
        private int _failures;
        private string? _lastTool;

        public Stage(TaskCard card, AgentSession? session)
        {
            _card = card;
            _attemptStarted = card.CreatedAt;
            if (session is null) return;
            lock (session)
            {
                if (session.Agent.CurrentTaskId != card.Id || session.Agent.State == AgentState.Dead) return;
                _chat = session.Agent.Id.Value;
                if (!session.Running && session.Agent.State == AgentState.Idle)
                {
                    _error = session.LastError;
                    _errorAt = session.LastErrorAt;
                }
            }
        }

        public void Apply(DomainEvent entry, JsonElement payload)
        {
            switch (entry.Type)
            {
                case DomainEventTypes.TaskCreated:
                    _requirements = Requirements.From(payload);
                    break;
                case DomainEventTypes.TaskUpdated:
                    var next = Requirements.From(payload);
                    // Если начало журнала утрачено, первое обновление без
                    // исходного снимка не подтверждает прежнее одобрение.
                    if (_requirements != next) StartAttempt(entry.Timestamp);
                    _requirements = next;
                    break;
                case DomainEventTypes.TaskStatusChanged:
                    _reason = Field(payload, "to") == "Blocked" ? Field(payload, "reason") : null;
                    StartAttempt(entry.Timestamp);
                    break;
                case DomainEventTypes.TaskAssigned:
                case DomainEventTypes.TaskDescriptionVersioned:
                    StartAttempt(entry.Timestamp);
                    break;
                case DomainEventTypes.ReviewApprovedAwaitingHuman:
                    _approved = true;
                    break;
                case DomainEventTypes.AgentTurnFailed:
                    if (_error is not null && Field(payload, "agent") == _chat && Field(payload, "error") == _error)
                    {
                        _failures++;
                        _lastTool = Field(payload, "lastTool");
                    }
                    break;
            }
        }

        private void StartAttempt(DateTimeOffset timestamp)
        {
            _attemptStarted = timestamp;
            _approved = false;
            _failures = 0;
            _lastTool = null;
        }

        public TaskAttention? Summary()
        {
            if (_card.Status == TaskStatus.Blocked)
                return new(_card, AttentionKind.Blocked, _reason ?? "Причина не указана", _chat);
            if (_card.Status == TaskStatus.Review)
            {
                if (_approved && _card.MergePolicy == MergePolicy.Human)
                    return new(_card, AttentionKind.ManualMerge, "Ревью пройдено, требуется слияние в базовую ветку", _chat);

                return new(_card, AttentionKind.Review, _card.AcceptanceCriteria, _chat);
            }

            if (_error is null || _errorAt is null || _errorAt < _attemptStarted) return null;
            var detail = _lastTool is null ? _error : $"{_lastTool} · {_error}";
            return new(_card, AttentionKind.Failure, detail, _chat, _failures);
        }
    }
}
