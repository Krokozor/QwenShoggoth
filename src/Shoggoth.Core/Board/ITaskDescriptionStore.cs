namespace Shoggoth.Core.Board;

/// <summary>
/// Хранилище версий описаний карточек (board/task-descriptions.json). Единственный
/// писатель — рантайм (§8.1). Реализация — Infrastructure (in-memory snapshot +
/// write-through, паттерн <c>JsonTaskBoard</c>).
/// </summary>
public interface ITaskDescriptionStore
{
    /// <summary>Все версии (сервис фильтрует по taskId).</summary>
    IReadOnlyList<TaskDescriptionVersion> Load();

    void Save(TaskDescriptionVersion version);
}