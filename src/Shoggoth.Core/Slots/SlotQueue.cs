using Shoggoth.Core.Events;

namespace Shoggoth.Core.Slots;

/// <summary>Позиция среди ожидающих. Уже занятые слоты в неё не входят.</summary>
public sealed record SlotWait(string ServerId, bool Gateway, int Position)
{
    public int Ahead => Position - 1;
    public string Label => $"{(Gateway ? "На шлюзе" : "В Shoggoth")} · место {Position} · впереди {Ahead}";
}

public sealed partial class SlotManager
{
    // Агент может вести ход и компакцию одновременно. Позднее завершение одного
    // стрима не должно снять показания другого.
    private readonly Dictionary<GatewayWait, SlotWait> _gatewayWaits = [];

    public event Action? QueueChanged;

    public SlotWait? QueueFor(string agentId)
    {
        lock (_gate)
        {
            foreach (var (stream, wait) in _gatewayWaits)
                if (stream.AgentId == agentId) return wait;
            foreach (var (serverId, gate) in _gates)
                if (gate.PositionOf(agentId) is int position) return new(serverId, false, position);
            return null;
        }
    }

    private void NotifyQueueChanged() => SafeEvents.Invoke(QueueChanged);

    private sealed class GatewayWait(SlotManager manager, string serverId, string agentId) : IDisposable
    {
        public string AgentId { get; } = agentId;

        public void Update(int? position)
        {
            lock (manager._gate)
            {
                if (position is > 0)
                {
                    if (manager._gatewayWaits.TryGetValue(this, out var old) && old.Position == position) return;
                    manager._gatewayWaits[this] = new(serverId, true, position.Value);
                }
                else if (!manager._gatewayWaits.Remove(this)) return;
            }
            manager.NotifyQueueChanged();
        }

        public void Dispose() => Update(null);
    }
}
