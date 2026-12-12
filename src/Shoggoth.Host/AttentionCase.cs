using System.Text.Json;
using System.Text.Json.Serialization;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Events;
using Shoggoth.Core.Runtime;
using TaskStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Host;

/// <summary>
/// Входы проекции «Требуют внимания» для одной карточки. Номера вместо текста
/// сохраняют равенство требований, ранги вместо часов — порядок и совпадения дат.
/// </summary>
public sealed record AttentionCase(
    int Version, [property: JsonRequired] TaskStatus Status, [property: JsonRequired] MergePolicy Policy,
    [property: JsonRequired] AttentionKind? Expected, int? ErrorAt, AttentionStep[] Steps)
{
    public const int MaxBytes = 512 * 1024;
    private const int MaxSteps = 1000;
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        Converters =
        {
            new SingleNameConverter<TaskStatus>(),
            new SingleNameConverter<MergePolicy>(),
            new SingleNameConverter<AttentionKind>(),
        },
    };

    // JsonStringEnumConverter объединяет имена через запятую даже без [Flags].
    // В примере "InProgress,Review" иначе превращается в Done.
    private sealed class SingleNameConverter<T> : JsonConverter<T> where T : struct, Enum
    {
        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String && reader.GetString() is { } name
                && Enum.TryParse<T>(name, ignoreCase: true, out var value)
                && name.Equals(Enum.GetName(value), StringComparison.OrdinalIgnoreCase))
                return value;
            throw new JsonException($"Ожидалось одно имя {typeof(T).Name}.");
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString());
    }

    public static AttentionCase Capture(TaskCard card, AgentSession? session,
        IReadOnlyList<DomainEvent> history, AttentionKind? expected)
    {
        string? error = null;
        DateTimeOffset? failedAt = null;
        if (session is not null)
        {
            lock (session)
            {
                if (session.Agent.Id == card.Assignee && session.Agent.CurrentTaskId == card.Id
                    && !session.Running && session.Agent.State == AgentState.Idle && session.LastError is not null)
                {
                    error = session.LastError;
                    failedAt = session.LastErrorAt;
                }
            }
        }

        var aliases = new Dictionary<string, int>(StringComparer.Ordinal);
        int? Alias(string? value)
        {
            if (value is null) return null;
            aliases.TryAdd(value, aliases.Count + 1);
            return aliases[value];
        }

        var steps = new List<(DateTimeOffset Time, AttentionStep Step)>();
        foreach (var ev in history)
        {
            if (!Supported(ev.Type)) continue;
            try
            {
                using var doc = JsonDocument.Parse(ev.PayloadJson);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                string? Field(string key) => root.TryGetProperty(key, out var item)
                    && item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                if ((Field("task") ?? Field("Id")) != card.Id) continue;
                if (steps.Count == MaxSteps)
                    throw new InvalidOperationException($"Для одного примера допустимо до {MaxSteps} событий карточки.");
                var priority = root.TryGetProperty("Priority", out var number)
                    && number.ValueKind == JsonValueKind.Number && number.TryGetInt32(out var value) ? value : 0;
                steps.Add((ev.Timestamp, new AttentionStep(ev.Type, 0,
                    Alias(Field("Description")), Alias(Field("DescriptionVersionId")),
                    Alias(Field("AcceptanceCriteria")), priority, Field("to") == "Blocked",
                    error is not null && Field("agent") == card.Assignee?.Value && Field("error") == error)));
            }
            catch (JsonException)
            {
                // Та же политика, что в TaskAttention.Build для неполной строки журнала.
            }
        }

        var times = steps.Select(s => s.Time).Append(card.CreatedAt)
            .Append(failedAt ?? card.CreatedAt).Append(card.UpdatedAt ?? card.CreatedAt)
            .Distinct().Order().Index().ToDictionary(pair => pair.Item, pair => pair.Index + 1);
        return new(1, card.Status, card.MergePolicy, expected, failedAt is { } at ? times[at] : null,
            steps.Select(s => s.Step with { At = times[s.Time] }).ToArray())
        {
            CreatedAt = times[card.CreatedAt],
            UpdatedAt = card.UpdatedAt is { } updated ? times[updated] : null,
            Priority = card.Priority,
        };
    }

    public int CreatedAt { get; init; } = 1;
    public int? UpdatedAt { get; init; }
    public int Priority { get; init; }

    private static bool Supported(string type) => type is DomainEventTypes.TaskCreated or DomainEventTypes.TaskUpdated
        or DomainEventTypes.TaskStatusChanged or DomainEventTypes.TaskAssigned or DomainEventTypes.TaskDescriptionVersioned
        or DomainEventTypes.ReviewApprovedAwaitingHuman or DomainEventTypes.AgentTurnFailed;

    public string Export() => JsonSerializer.Serialize(this, Options);

    public static AttentionCase Parse(string json)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxBytes)
            throw new JsonException("Размер примера превышает 512 КиБ.");
        var sample = JsonSerializer.Deserialize<AttentionCase>(json, Options);
        if (sample is not { Version: 1, Steps.Length: <= MaxSteps } || sample.CreatedAt < 1 || sample.ErrorAt is < 1
            || sample.UpdatedAt is < 1 || sample.Steps.Any(s => s is null || !Supported(s.Type) || s.At < 1))
            throw new JsonException("Неизвестная версия или неверные события проверки.");
        return sample;
    }

    public TaskAttention? Run()
    {
        var id = new AgentId("worker");
        var card = new TaskCard
        {
            Id = "T-1", Assignee = id, Status = Status, MergePolicy = Policy,
            CreatedAt = DateTimeOffset.UnixEpoch.AddTicks(CreatedAt),
            UpdatedAt = UpdatedAt is { } updated ? DateTimeOffset.UnixEpoch.AddTicks(updated) : null,
            Priority = Priority,
        };
        var session = new AgentSession
        {
            Agent = new Agent { Id = id, Name = "Worker", ProfileId = "test", CurrentTaskId = card.Id },
            Profile = new AgentProfile { Id = "test" },
            LastError = ErrorAt.HasValue ? "error" : null,
            LastErrorAt = ErrorAt is { } at ? DateTimeOffset.UnixEpoch.AddTicks(at) : null,
        };
        var events = Steps.Select(step => new DomainEvent
        {
            Timestamp = DateTimeOffset.UnixEpoch.AddTicks(step.At),
            Type = step.Type,
            PayloadJson = JsonSerializer.Serialize(new
            {
                task = card.Id, Description = step.Description?.ToString(),
                DescriptionVersionId = step.Revision?.ToString(), AcceptanceCriteria = step.Criteria?.ToString(),
                step.Priority, to = step.Blocked ? "Blocked" : null, agent = id.Value,
                error = step.MatchesError ? "error" : "other",
            }),
        }).ToArray();
        return TaskAttention.Build([card], [session], events).SingleOrDefault();
    }
}

public sealed record AttentionStep(string Type, int At, int? Description = null, int? Revision = null,
    int? Criteria = null, int Priority = 0, bool Blocked = false, bool MatchesError = false);
