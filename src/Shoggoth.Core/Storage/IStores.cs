using Shoggoth.Core.Board;
using Shoggoth.Core.Events;

namespace Shoggoth.Core.Storage;

/// <summary>
/// Канбан: карточки задач (DESIGN.md §6). Единственный писатель — рантайм
/// (§8.1); UI читает через API рантайма, а не напрямую из файлов.
/// </summary>
public interface ITaskBoard
{
    IReadOnlyList<TaskCard> Load();

    void Save(TaskCard card);

    void Delete(string taskId);
}

/// <summary>Журнал событий: append-only JSONL (DESIGN.md §6.2, §8.2).</summary>
public interface IEventLog
{
    void Append(DomainEvent ev);

    IReadOnlyList<DomainEvent> Read();
}