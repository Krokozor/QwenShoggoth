using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Events;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Storage;

namespace Shoggoth.Core.Runtime;

/// <summary>
/// Маршрутизация терминальных тулз (DESIGN.md §4.3, §7) — вынесено из
/// AgentSupervisor (аудит, разрез бог-класса): send_message → inbox цели.
/// report_done/ask_director удалены (DIRECTOR_PROTOCOL, волна 1): чистовой
/// текст хода маршрутизирует начальству RouteFinalText.
///
/// Границы с супервайзером: inbox-операции (EnqueueToAgent/FindAgent) — через
/// <see cref="AgentInbox"/>. Ход не ломается на неизвестном получателе
/// (best-effort).
/// </summary>
public sealed class TerminalRouter
{
    private readonly AgentInbox _inbox;
    private readonly IEventLog _events;

    private readonly KanbanService _kanban;

    public TerminalRouter(AgentInbox inbox, IEventLog events, KanbanService kanban)
    {
        _kanban = kanban;
        _inbox = inbox;
        _events = events;
    }

    /// <summary>Маршрутизация терминальных тулз (DESIGN.md §4.3, §7).</summary>
    public void RouteTerminal(AgentSession session, TerminalToolCalledEvent called)
    {
        if (called.Name == ToolNames.AskHuman)
        {
            if (!ToolPolicy.IsTerminalAllowed(session.Profile, called.Name))
                throw new InvalidOperationException("Запрос решения доступен только директору.");
            _kanban.AskHuman(session.Agent.Id, called.ArgumentsJson);
            return;
        }

        if (called.Name != TerminalTools.SendMessage)
        {
            return;
        }

        var actor = Actors.Agent(session.Agent.Id.Value);
        var to = ExtractString(called.ArgumentsJson, "to");
        var text = ExtractString(called.ArgumentsJson, "text");
        if (to is null || text is null)
        {
            return;
        }

        // M-11: пустой/пробельный reference не должен матчить первого
        // попавшегося агента — FindAgent("") → StartsWith("") истина для всех.
        if (string.IsNullOrWhiteSpace(to))
        {
            return;
        }

        var target = _inbox.FindAgent(to);
        if (target is null)
        {
            return; // неизвестный получатель — молча пропускаем (инцидент позже)
        }

        _inbox.EnqueueToAgent(
            target.Agent.Id,
            new InboxMessage(text, actor, DateTimeOffset.UtcNow));
        _events.Append(new DomainEvent
        {
            Type = DomainEventTypes.AgentSentMessage,
            PayloadJson = JsonSerializer.Serialize(
                new { from = session.Agent.Id.Value, to = target.Agent.Id.Value, text },
                DomainJson.Options),
            Actor = actor,
        });
    }

    private static string? ExtractString(string argumentsJson, string property)
    {
        try
        {
            using var document = JsonDocument.Parse(
                string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty(property, out var element) &&
                   element.ValueKind == JsonValueKind.String
                ? element.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}