namespace Shoggoth.Core.BoardV2;

/// <summary>
/// Хранилище карточек V2 (KANBAN_V2.md §5): папка на карточку.
/// Все операции вызываются под локом менеджера канбана — стор сам не
/// синхронизируется, кроме атомарности записи отдельных файлов.
/// </summary>
public interface IV2CardStore
{
    /// <summary>Скелет карточки или `null`, если папки/`card.json` нет. Битый `card.json` — <see cref="DamagedCardException"/>.</summary>
    V2Card? Load(int id);

    /// <summary>Атомарно записать скелет (временный файл + замена).</summary>
    void Save(V2Card card);

    /// <summary>Все живые скелеты (без tombstone). Повреждённые — в <see cref="DamagedIds"/>.</summary>
    IReadOnlyList<V2Card> List(bool includeDeleted = false);

    /// <summary>ID карточек с отсутствующим/битым `card.json` при последнем <see cref="List"/>.</summary>
    IReadOnlyList<int> DamagedIds { get; }

    /// <summary>Выдать следующий ID из сериализованного счётчика (под локом вызывающего).</summary>
    int AllocateId();

    /// <summary>Все отношения «карточка ↔ агент».</summary>
    IReadOnlyList<CardAssignment> LoadAssignments();

    /// <summary>Атомарно заменить весь список назначений.</summary>
    void SaveAssignments(IReadOnlyList<CardAssignment> assignments);

    /// <summary>Дописать событие в журнал карточки (строка append-only, `Seq` проставляет вызывающий).</summary>
    void AppendJournal(int id, JournalEntry entry);

    /// <summary>Прочитать журнал карточки (битые строки пропускаются).</summary>
    IReadOnlyList<JournalEntry> ReadJournal(int id);

    /// <summary>Текст версии описания по имени файла (`versions/&lt;file&gt;`); `null`, если файла нет.</summary>
    string? ReadDescription(int id, string file);

    /// <summary>Создать файл версии описания. Если файл уже есть — исключение (версии не перезаписываются).</summary>
    void WriteVersion(int id, string file, VersionFile version);

    /// <summary>Перезаписать метаданные существующей версии (контент не меняется) — для флага Hidden.</summary>
    void UpdateVersion(int id, string file, VersionFile version);

    /// <summary>Версия описания по имени файла или `null` (нет файла / битый JSON).</summary>
    VersionFile? ReadVersion(int id, string file);

    /// <summary>Имена файлов версий (`vN.json`) — источник правды о существовании версий.</summary>
    IReadOnlyList<string> ListVersionFiles(int id);

    /// <summary>Записать файл вложения (`attachments/&lt;fileName&gt;`).</summary>
    void WriteAttachment(int id, string fileName, byte[] bytes);

    /// <summary>Удалить файл вложения (нет файла — не ошибка).</summary>
    void DeleteAttachment(int id, string fileName);

    /// <summary>
    /// Файлы в папке `attachments/` — источник правды о вложениях. Список
    /// выводится сканированием папки, а не хранится в скелете карточки.
    /// </summary>
    IReadOnlyList<AttachmentInfo> ListAttachments(int id);

    /// <summary>Содержимое файла вложения (для смотрелки/скачивания) или `null`, если файла нет.</summary>
    byte[]? ReadAttachment(int id, string fileName);

    /// <summary>Список todo карточки (`todo.json`) или `null`, если файла нет / он битый.</summary>
    TodoList? ReadTodo(int id);

    /// <summary>Атомарно записать список todo карточки.</summary>
    void WriteTodo(int id, TodoList todo);

    /// <summary>Абсолютный путь к папке карточки (для вложений и shell-работы агента).</summary>
    string GetCardDir(int id);
}
