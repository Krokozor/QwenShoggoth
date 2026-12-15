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
/// <see cref="AgentInbox"/>.
///
/// Недоставка (SEND_ADDRESSING): неизвестный получатель или вызов без
/// to/text больше НЕ глотается молча (раньше сообщение терялось бесследно —
/// ответ директору через to: «agent:{id}» не доходил, а модель считала его
/// отправленным). Каждый дроп пишется в журнал (agent.message_dropped) и
/// отправителю — уведомление в его inbox (wake): адресат не найден, поправить
/// адрес или ответить чистовым текстом (он маршрутизируется начальству).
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
            DropMessage(session, to ?? "", "вызов без обязательного параметра to/text",
                "Проверь параметры тулзы: to — получатель, text — сообщение.");
            return;
        }

        // M-11: пустой/пробельный reference не должен матчить первого
        // попавшегося агента — FindAgent("") → StartsWith("") истина для всех.
        if (string.IsNullOrWhiteSpace(to))
        {
            DropMessage(session, to, "пустой получатель",
                "Получатель (to) обязателен: id агента или имя.");
            return;
        }

        var target = _inbox.FindAgent(to);
        if (target is null)
        {
            // SEND_ADDRESSING: неизвестный получатель — не молча пропускаем
            // (инцидент: ответ директору через to: «agent:{id}» терялся, а
            // модель считала его отправленным). Журнал + уведомление отправителю.
            DropMessage(session, to, "получатель не найден",
                $"Проверь адрес «{to}»: id агента или имя (формат «agent:{{id}}» тоже принимается).");
            return;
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

    /// <summary>
    /// Недоставка send_message (SEND_ADDRESSING): событие в журнал (audit-след
    /// «сообщение отправляли, но оно не дошло») + уведомление отправителю в
    /// его inbox (wake — отправитель узнаёт о дропе на следующем ходе и может
    /// поправить адрес или ответить чистовым текстом). Уведомление — от
    /// «runtime»: источник системный, не агент.
    /// </summary>
    /// <param name="hint">Конкретная подсказка отправителю (какой параметр/адрес починить).</param>
    private void DropMessage(AgentSession session, string to, string reason, string hint)
    {
        var actor = Actors.Agent(session.Agent.Id.Value);
        _events.Append(new DomainEvent
        {
            Type = DomainEventTypes.AgentMessageDropped,
            PayloadJson = JsonSerializer.Serialize(
                new { from = session.Agent.Id.Value, to, reason },
                DomainJson.Options),
            Actor = actor,
        });

        var notice = string.Concat(
            "⚠️ Твой вызов send_message не доставлен: ", reason, ". ",
            hint, " ",
            "Не повторяй этот вызов с тем же адресом. ",
            "Чтобы ответить начальству (тому, кто тебя заспавнил), — просто напиши ",
            "чистовой текст хода: он маршрутизируется начальству автоматически.");
        _inbox.EnqueueToAgent(
            session.Agent.Id,
            new InboxMessage(notice, Actors.Runtime, DateTimeOffset.UtcNow));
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