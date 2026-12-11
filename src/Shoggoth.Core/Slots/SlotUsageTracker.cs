namespace Shoggoth.Core.Slots;

/// <summary>
/// Учёт аренды серверных слотов (DESIGN.md §16.2, «SlotUsageTracker — кто какой
/// слот занимал»): кто из агентов сейчас держит endpoint, какой слот (индекс)
/// и с какого момента. Ответ на «какой чат расходует ёмкость» (дашборд) и
/// диагностика «застывших» аренд. Потокобезопасен: аренды берутся/отпускаются
/// из задач стримов разных агентов. Аренда — на время стрима (до первого чанка
/// и после последнего), как и в <see cref="PriorityGate"/>.
/// </summary>
public sealed class SlotUsageTracker
{
    private readonly object _sync = new();
    private readonly List<Lease> _leases = [];

    /// <summary>
    /// Зарегистрировать аренду (после успешного AcquireAsync в шлюзе) и выдать
    /// индекс слота внутри endpoint'а: наименьший свободный в [0, capacity).
    /// Индекс — клиентский учёт (сервер своих id слотов не репортит), но при
    /// capacity = MaxParallel он 1:1 с параллельными слотами сервера: чип ноды
    /// на канве показывает, какой слот (кеш-слот) ушёл агенту. Свободные
    /// индексы выводятся из живых арен на каждом Acquire — освобождение
    /// возвращает индекс в пул само. Нет свободного индекса (ёмкость урезали
    /// на ходу, через шлюз так не бывает) — -1: UI покажет сервер без индекса.
    /// </summary>
    public void Acquire(string agentId, string serverId, int capacity)
    {
        lock (_sync)
        {
            var held = new HashSet<int>(
                _leases.Where(l => l.ServerId == serverId).Select(l => l.SlotIndex));
            var index = -1;
            for (var i = 0; i < capacity; i++)
            {
                if (!held.Contains(i))
                {
                    index = i;
                    break;
                }
            }

            _leases.Add(new Lease(agentId, serverId, index, capacity, DateTimeOffset.UtcNow));
        }
    }

    /// <summary>
    /// Снять аренду. Если аренда не найдена (не было agentId, или освободили
    /// дважды) — тихий no-op: трекер не должен ронять путь завершения стрима.
    /// Индекс слота освобождается сам: свободные индексы считаются из живых
    /// арен на каждом Acquire.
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
                .Select(l => new SlotLease(
                    l.AgentId, l.ServerId, l.SlotIndex, l.Capacity, l.AcquiredAt))
                .ToList();
        }
    }

    private sealed class Lease(
        string agentId,
        string serverId,
        int slotIndex,
        int capacity,
        DateTimeOffset acquiredAt)
    {
        public string AgentId { get; } = agentId;
        public string ServerId { get; } = serverId;
        public int SlotIndex { get; } = slotIndex;
        public int Capacity { get; } = capacity;
        public DateTimeOffset AcquiredAt { get; } = acquiredAt;
    }
}

/// <summary>Активная аренда: кто, на каком endpoint, какой слот и с какого момента.</summary>
/// <param name="AgentId">Id агента-держателя.</param>
/// <param name="ServerId">Id endpoint'а.</param>
/// <param name="SlotIndex">Индекс слота внутри endpoint'а (0-based, клиентский учёт);
/// -1 — свободного индекса не было (ёмкость урезали на ходу).</param>
/// <param name="Capacity">Ёмкость endpoint'а на момент аренды (MaxParallel): UI
/// показывает индекс только при Capacity >= 2 (однослотовый сервер — просто имя).</param>
/// <param name="AcquiredAt">Когда аренда взята (UTC).</param>
public sealed record SlotLease(
    string AgentId,
    string ServerId,
    int SlotIndex,
    int Capacity,
    DateTimeOffset AcquiredAt);
