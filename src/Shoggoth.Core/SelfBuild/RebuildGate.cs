using Shoggoth.Core.Agents;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.SelfBuild;

public sealed record GateResult(bool Ok, string Reason);

/// <summary>
/// Квота тишины (DESIGN.md §17.1, решение владельца): самосборка доступна,
/// когда все агенты отчитались — нет Running-агентов, inbox'ы пусты.
/// Детерминированная проверка в рантайме, не правило в промпте.
///
/// Канбан здесь НЕ проверяется (решение владельца): квота — про активность
/// рантайма, а не про состояние доски. Реальная опасность ребилда — что кто-то
/// сейчас работает или вот-вот начнёт (снапшот поймает полу-правку, ребилд
/// оборвёт живой ход); это видно по Running-агентам и inbox. Задача в InProgress
/// при простом агенте — не работа, а агент без карточки — работа без канбана.
/// Поэтому канбан-проверка и ложно срабатывала, и пропускала.
/// </summary>
/// <param name="CallerAgentId">
/// Агент, инициатор ребилда (директор, вызывающий rebuild_harness). Его ход
/// НЕ считается работой: иначе директор, который сам и вызывает ребилд,
/// вечно блокировал бы квоту — «последний активный агент не может
/// пересобрать харнесс» (логическая ошибка, инцидент 2026-12-17).
/// Null — не исключать никого (проверка из кода/тестов).
/// </param>
public static class RebuildGate
{
    public static GateResult Check(
        AgentSupervisor supervisor,
        AgentId? callerAgentId = null)
    {
        var running = supervisor.Sessions
            .Where(session => session.Running || session.Agent.State == AgentState.Running)
            .Where(session => callerAgentId is null || session.Agent.Id != callerAgentId)
            .ToList();
        if (running.Count > 0)
        {
            return new GateResult(false,
                "Агенты работают: " +
                string.Join(", ", running.Select(session => session.Agent.Name)));
        }

        var withInbox = supervisor.Sessions
            .Where(session => session.Inbox.Count > 0)
            .Where(session => callerAgentId is null || session.Agent.Id != callerAgentId)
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