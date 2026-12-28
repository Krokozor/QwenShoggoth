using System.Text.Json;
using Shoggoth.Core.Agents;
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
/// wait_for_answer — суспендирующее ожидание подчинённого: ход завершается
/// без отчёта наверх, finally хода освобождает слот; ожидание персистится
/// (WaitingForAgentId/WaitExpiresAt), wake — при отчёте цели (FinalTextRouter),
/// её ошибке/убийстве (супервайзер) или таймауте (ScheduleWaitTimeout).
///
/// Границы с супервайзером: inbox-операции (EnqueueToAgent/FindAgent) — через
/// <see cref="AgentInbox"/>; поиск сессий и планировщик таймаута — делегаты.
///
/// Недоставка (SEND_ADDRESSING): неизвестный получатель или вызов без
/// to/text больше НЕ глотается молча (раньше сообщение терялось бесследно — ответ
/// директору через to: «agent:{id}» не доходил, а модель считала его
/// отправленным). Каждый дроп пишется в журнал (agent.message_dropped) и
/// отправителю — уведомление в его inbox (wake): адресат не найден, поправить
/// адрес или ответить чистовым текстом (он маршрутизируется начальству).
/// </summary>
public sealed class TerminalRouter
{
    private readonly AgentInbox _inbox;
    private readonly IEventLog _events;
    private readonly Func<AgentId, AgentSession?> _findSession;
    private readonly Func<IReadOnlyCollection<AgentSession>> _allSessions;
    private readonly Action<AgentSession, long, DateTimeOffset> _scheduleWaitTimeout;

    public TerminalRouter(
        AgentInbox inbox,
        IEventLog events,
        Func<AgentId, AgentSession?> findSession,
        Func<IReadOnlyCollection<AgentSession>> allSessions,
        Action<AgentSession, long, DateTimeOffset> scheduleWaitTimeout)
    {
        _inbox = inbox;
        _events = events;
        _findSession = findSession;
        _allSessions = allSessions;
        _scheduleWaitTimeout = scheduleWaitTimeout;
    }

    /// <summary>Маршрутизация терминальных тулз (DESIGN.md §4.3, §7).</summary>
    public void RouteTerminal(AgentSession session, TerminalToolCalledEvent called)
    {
        switch (called.Name)
        {
            case TerminalTools.SendMessage:
                RouteSendMessage(session, called);
                break;
            case TerminalTools.WaitForAnswer:
                RouteWaitForAnswer(session, called);
                break;
        }
    }

    private void RouteSendMessage(AgentSession session, TerminalToolCalledEvent called)
    {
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

    private void RouteWaitForAnswer(AgentSession session, TerminalToolCalledEvent called)
    {
        var agentRef = ExtractString(called.ArgumentsJson, "agent");
        if (string.IsNullOrWhiteSpace(agentRef))
        {
            RejectWait(session, "вызов без обязательного параметра agent",
                "wait_for_answer требует agent — подчинённый, чей ответ вы ждёте.");
            return;
        }

        var target = _inbox.FindAgent(agentRef);
        if (target is null)
        {
            RejectWait(session, $"агент «{agentRef}» не найден",
                "Проверь адрес: id агента или имя (формат «agent:{id}» тоже принимается).");
            return;
        }

        if (target.Agent.Id == session.Agent.Id)
        {
            RejectWait(session, "нельзя ждать самого себя", "Выберите подчинённого агента.");
            return;
        }

        if (!IsDescendantOf(target, session.Agent.Id))
        {
            RejectWait(session, $"«{target.Agent.Name}» не ваш подчинённый",
                "wait_for_answer — только для агента, которого вы заспавнили (прямо или через цепочку). " +
                "Для других агентов используйте send_to_agent.");
            return;
        }

        if (WaitCycleReaches(session, target.Agent.Id))
        {
            RejectWait(session, "ожидание создало бы цикл",
                "Цель уже (прямо или через цепочку) ждёт вас — взаимное ожидание дедлок. " +
                "Дождитесь её отчёта или убейте/переспавните агента.");
            return;
        }

        var timeoutSeconds = ExtractInt(called.ArgumentsJson, "timeout_seconds") ?? 300;
        timeoutSeconds = Math.Clamp(timeoutSeconds, 10, 3600);
        var expiresAt = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(timeoutSeconds);
        long generation;
        lock (session)
        {
            session.WaitingForAgentId = target.Agent.Id;
            session.WaitExpiresAt = expiresAt;
            generation = ++session.WaitGeneration;
        }

        _events.Append(new DomainEvent
        {
            Type = DomainEventTypes.AgentWaitingForAnswer,
            PayloadJson = JsonSerializer.Serialize(
                new
                {
                    from = session.Agent.Id.Value,
                    waiting_for = target.Agent.Id.Value,
                    expires_at = expiresAt,
                    timeout_seconds = timeoutSeconds,
                },
                DomainJson.Options),
            Actor = Actors.Agent(session.Agent.Id.Value),
        });
        _scheduleWaitTimeout(session, generation, expiresAt);
    }

    /// <summary>Цель — потомок вызывающего по цепочке SpawnedBy (guard от циклов в данных).</summary>
    private bool IsDescendantOf(AgentSession target, AgentId ancestor)
    {
        var cur = target.Agent.SpawnedBy;
        for (var guard = 0; cur is not null && guard < 64; guard++)
        {
            if (cur.Value == ancestor)
                return true;
            if (_findSession(cur.Value) is not { } parent)
                return false;
            cur = parent.Agent.SpawnedBy;
        }
        return false;
    }

    /// <summary>
    /// Цепочка ожиданий от цели: цель → кого она ждёт → ... Если цепочка
    /// достигает вызывающего — взаимное ожидание (дедлок).
    /// </summary>
    private bool WaitCycleReaches(AgentSession caller, AgentId targetId)
    {
        var cur = _findSession(targetId);
        for (var guard = 0; cur is not null && guard < 64; guard++)
        {
            if (cur.WaitingForAgentId is not { } next)
                return false;
            if (next == caller.Agent.Id)
                return true;
            cur = _findSession(next);
        }
        return false;
    }

    /// <summary>
    /// Отказ wait_for_answer: журнал + уведомление отправителю в inbox (wake —
    /// отправитель узнаёт на следующем ходе и может исправить адрес/выбор).
    /// Ход при этом уже завершён терминальной тулзой — слот освобождён.
    /// </summary>
    private void RejectWait(AgentSession session, string reason, string hint)
    {
        _events.Append(new DomainEvent
        {
            Type = DomainEventTypes.AgentMessageDropped,
            PayloadJson = JsonSerializer.Serialize(
                new { from = session.Agent.Id.Value, tool = TerminalTools.WaitForAnswer, reason },
                DomainJson.Options),
            Actor = Actors.Agent(session.Agent.Id.Value),
        });
        _inbox.EnqueueToAgent(
            session.Agent.Id,
            new InboxMessage(
                $"⚠️ Твой вызов wait_for_answer отклонён: {reason}. {hint} " +
                "Ожидание не зарегистрировано — слот освобождён, но ты не ждёшь никого.",
                Actors.Runtime, DateTimeOffset.UtcNow));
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
        _events.Append(new DomainEvent
        {
            Type = DomainEventTypes.AgentMessageDropped,
            PayloadJson = JsonSerializer.Serialize(
                new { from = session.Agent.Id.Value, to, reason },
                DomainJson.Options),
            Actor = Actors.Agent(session.Agent.Id.Value),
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

    private static int? ExtractInt(string argumentsJson, string property)
    {
        try
        {
            using var document = JsonDocument.Parse(
                string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty(property, out var element) &&
                   element.ValueKind == JsonValueKind.Number &&
                   element.TryGetInt32(out var value)
                ? value
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
