using Shoggoth.Core.Events;

namespace Shoggoth.Core.Storage;

/// <summary>Журнал событий: append-only JSONL (DESIGN.md §6.2, §8.2).</summary>
public interface IEventLog
{
    void Append(DomainEvent ev);

    IReadOnlyList<DomainEvent> Read();
}