using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Storage;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Runtime;

/// <summary>
/// Управление полками тулзов (TOOL_SHELVES), вынесено из
/// <see cref="AgentSupervisor"/> (CONSOLIDATION, фронт AgentSupervisor).
/// Полка — группа тулзов, включённая в промпт агента: активация меняет
/// промпт немедленно, деактивация staged — снимается батчем при ближайшей
/// естественной смене промпта (компакция/смена сервера/реставр), а не
/// отдельным rebuild'ом. Состояние живёт в <see cref="AgentSession"/>
/// (<c>ActiveShelves</c>/<c>PendingShelves</c>); менеджер владеет только
/// переходами состояния, персистентностью и уведомлением UI.
/// </summary>
public sealed class ShelfManager
{
    private readonly Func<AgentId, AgentSession?> _findSession;
    private readonly IAgentStore? _store;
    private readonly IToolRegistry _tools;
    private readonly Action _notifySessionsChanged;

    public ShelfManager(
        Func<AgentId, AgentSession?> findSession,
        IAgentStore? store,
        IToolRegistry tools,
        Action notifySessionsChanged)
    {
        _findSession = findSession;
        _store = store;
        _tools = tools;
        _notifySessionsChanged = notifySessionsChanged;
    }

    /// <summary>
    /// Активировать полку (TOOL_SHELVES §3.2). Уже активна — без изменений;
    /// null — сессия не найдена.
    /// </summary>
    public ShelfResult? Activate(AgentId agentId, ToolGroup group)
    {
        if (_findSession(agentId) is not { } session)
        {
            return null;
        }

        var name = group.ToString();
        var wasPending = session.PendingShelves.Contains(name, StringComparer.OrdinalIgnoreCase);
        if (session.ActiveShelves.Contains(name, StringComparer.OrdinalIgnoreCase) && !wasPending)
        {
            return ShelfResult.AlreadyActive;
        }

        // Пере-активация откатывает решение на выключение: группа понадобилась
        // снова → pending снимается, active не меняется (реbuild не нужен).
        session.PendingShelves.RemoveAll(
            existing => string.Equals(existing, name, StringComparison.OrdinalIgnoreCase));
        if (!session.ActiveShelves.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            session.ActiveShelves.Add(name);
        }

        _store?.SaveState(SessionRecordMapper.ToRecord(session));
        _notifySessionsChanged();
        return wasPending ? ShelfResult.Reactivated : ShelfResult.Activated;
    }

    /// <summary>
    /// Деактивировать полку (staged): пометить к снятию при ближайшей естественной
    /// смене промпта. Группа остаётся в промпте до того момента, тулзы по-прежнему
    /// доступны. Идемпотентно. Null — сессия не найдена.
    /// </summary>
    public ShelfResult? Deactivate(AgentId agentId, ToolGroup group)
    {
        if (_findSession(agentId) is not { } session)
        {
            return null;
        }

        var name = group.ToString();
        if (!session.ActiveShelves.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            return ShelfResult.NotActive;
        }

        if (!session.PendingShelves.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            session.PendingShelves.Add(name);
            _store?.SaveState(SessionRecordMapper.ToRecord(session));
            _notifySessionsChanged();
        }

        return ShelfResult.Deactivated;
    }

    /// <summary>
    /// Применить отложенные деактивации: снять помеченные полки из активных.
    /// Вызывается ТОЛЬКО при естественной смене промпта (компакция/смена сервера/
    /// реставр) — деактивация не создаёт собственного rebuild, а батчится с
    /// неизбежным. Возвращает true, если были изменения (вызывающий персистит).
    /// </summary>
    internal bool FlushPending(AgentSession session)
    {
        if (session.PendingShelves.Count == 0)
        {
            return false;
        }

        foreach (var pending in session.PendingShelves)
        {
            session.ActiveShelves.RemoveAll(
                name => string.Equals(name, pending, StringComparison.OrdinalIgnoreCase));
        }

        session.PendingShelves.Clear();
        return true;
    }

    /// <summary>
    /// QP-паттерн (FindUnused): снять полки, тулзы которых не вызывались ни разу в
    /// оставшемся разговоре. Вызывается после компакции — сжатый сегмент (с его
    /// tool_call'ами) уже не в контексте; снятие бесплатно (компакция и так
    /// пересобирает промпт). Возвращает true, если были изменения.
    /// </summary>
    internal bool FindUnused(AgentSession session)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var message in session.ConversationSnapshot())
        {
            if (message.Role == ChatRole.Assistant && message.ToolCalls.Count > 0)
            {
                foreach (var call in message.ToolCalls)
                {
                    used.Add(call.Name);
                }
            }
        }

        var definitions = _tools.Definitions;
        var removed = false;
        foreach (var name in session.ActiveShelves.ToList())
        {
            if (!ShelfCatalog.TryParse(name, out var group))
            {
                continue; // не должно случаться (нормализация) — не трогаем
            }

            var inUse = false;
            foreach (var definition in definitions)
            {
                if (definition.Group == group && used.Contains(definition.Name))
                {
                    inUse = true;
                    break;
                }
            }

            if (!inUse)
            {
                session.ActiveShelves.Remove(name);
                removed = true;
            }
        }

        return removed;
    }

    /// <summary>
    /// Компакция — естественная смена промпта (TOOL_SHELVES §3.6): батчим с ней
    /// staged-деактивации и снимаем неиспользуемые полки (бесплатно — rebuild
    /// и так неизбежен). Вызывается координатором компакции после успешного
    /// сжатия.
    /// </summary>
    internal void OnCompacted(AgentSession session)
    {
        var changed = FlushPending(session);
        changed |= FindUnused(session);
        if (changed)
        {
            _store?.SaveState(SessionRecordMapper.ToRecord(session));
        }
    }
}
