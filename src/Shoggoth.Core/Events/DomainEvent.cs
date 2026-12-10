namespace Shoggoth.Core.Events;

/// <summary>
/// Запись журнала событий (event-sourced канбан, DESIGN.md §6.2).
/// Append-only JSONL; материализованное состояние перестраивается при старте.
/// </summary>
public sealed class DomainEvent
{
    /// <summary>Порядковый номер в журнале (выдаёт писатель).</summary>
    public long Seq { get; set; }

    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>"task.created", "task.status_changed", "agent.spawned", "message.received", …</summary>
    public required string Type { get; init; }

    /// <summary>Payload как JSON (карточка задачи, сообщение и т.п.).</summary>
    public string PayloadJson { get; init; } = "{}";

    /// <summary>Кто сделал: "human", "director", "agent:&lt;id&gt;", "system" (канон — <see cref="Actors"/>).</summary>
    public string Actor { get; init; } = Actors.System;
}