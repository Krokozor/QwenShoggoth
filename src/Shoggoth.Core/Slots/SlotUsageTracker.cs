namespace Shoggoth.Core.Slots;

/// <summary>
/// Учёт аренды серверных слотов (DESIGN.md §16.2, «SlotUsageTracker — кто какой
/// слот занимал»): кто из агентов сейчас держит endpoint и с какого момента.
/// Ответ на «какой чат расходует ёмкость» (дашборд) и диагностика «застывших»
/// аренд. Потокобезопасен: аренды берутся/отпускаются из задач стримов разных
/// агентов. Аренда — на время стрима (до первого чанка и после последнего),
/// как и в <see cref="PriorityGate"/>.
/// </summary>
public sealed class SlotUsageTracker
{
    private readonly object _sync = new();
    private readonly List<Lease> _leases = [];

    /// <summary>Зарегистрировать аренду (после успешного AcquireAsync в шлюзе).</summary>
    public void Acquire(string agentId, string serverId)
    {
        lock (_sync)
        {
            _leases.Add(new Lease(agentId, serverId, DateTimeOffset.UtcNow));
        }
    }

    /// <summary>
    /// Снять аренду. Если аренда не найдена (не было agentId, или освободили
    /// дважды) — тихий no-op: трекер не должен ронять путь завершения стрима.
    /// </summary>
    public void Release(string agentId, string serverId)
    {
        lock (_sync)
        {
            // Один агент может держать несколько аренд на одном endpoint
            // (ход + компакция) — снимаем ровно одну за вызов.
            var index = _leases.FindIndex(l => l.AgentId == agentId && l.ServerId == serverId);
            if (index >= 0)
            {
                _leases.RemoveAt(index);
            }
        }
    }

    /// <summary>Снимок всех активных арен (старейшие первыми) — для UI/дашборда.</summary>
    public IReadOnlyList<SlotLease> List()
    {
        lock (_sync)
        {
            return _leases
                .OrderBy(l => l.AcquiredAt)
                .Select(l => new SlotLease(l.AgentId, l.ServerId, l.AcquiredAt))
                .ToList();
        }
    }

    private sealed class Lease(string agentId, string serverId, DateTimeOffset acquiredAt)
    {
        public string AgentId { get; } = agentId;
        public string ServerId { get; } = serverId;
        public DateTimeOffset AcquiredAt { get; } = acquiredAt;
    }
}

/// <summary>Активная аренда: кто, на каком endpoint и с какого момента.</summary>
/// <param name="AgentId">Id агента-держателя.</param>
/// <param name="ServerId">Id endpoint'а.</param>
/// <param name="AcquiredAt">Когда аренда взята (UTC).</param>
public sealed record SlotLease(string AgentId, string ServerId, DateTimeOffset AcquiredAt);
