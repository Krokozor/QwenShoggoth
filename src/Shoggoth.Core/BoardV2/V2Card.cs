namespace Shoggoth.Core.BoardV2;

/// <summary>Статусы карточки V2 (KANBAN_V2.md §3): пять бакетов, без Blocked.</summary>
public enum CardStatus
{
    /// <summary>«Надо сделать».</summary>
    Backlog,

    /// <summary>«Делаем».</summary>
    InProgress,

    /// <summary>«Проверить» — приёмка человеком/директором, не слияние веток.</summary>
    Review,

    /// <summary>«Готово».</summary>
    Done,

    /// <summary>«Больше не надо» — отвергнута/отменена, карточка остаётся как запись.</summary>
    Cancelled,
}

/// <summary>
/// Скелет карточки V2 (KANBAN_V2.md §5): точка входа в папку карточки.
/// Назначений здесь нет — отношения «карточка ↔ агент» владеет менеджер
/// канбана (`assignments.json`). Активное описание — указатель на файл
/// версии, а не копия текста.
/// </summary>
public sealed class V2Card
{
    /// <summary>Целый ID. Отображение — `T-{Id}` на границе (UI, API, тулзы).</summary>
    public int Id { get; set; }

    public CardStatus Status { get; set; } = CardStatus.Backlog;

    /// <summary>Явный или сгенерированный заголовок; `null` — первая строка активной версии.</summary>
    public string? Title { get; set; }

    /// <summary>Имя файла активной версии в `versions/`, например `"v2.md"`.</summary>
    public required string ActiveDescription { get; set; }

    /// <summary>"human" | "director" | "agent:&lt;id&gt;" (канон — <see cref="Shoggoth.Core.Events.Actors"/>).</summary>
    public string CreatedBy { get; set; } = Shoggoth.Core.Events.Actors.Human;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? UpdatedAt { get; set; }

    /// <summary>Защита от перезатирания: правка отклоняется, если ревизия не совпала.</summary>
    public long Revision { get; set; }

    /// <summary>Tombstone: удаление человеком (KANBAN_V2.md §5). `null`/`null` — живая карточка.</summary>
    public DateTimeOffset? DeletedAt { get; set; }

    public string? DeletedBy { get; set; }

    public bool IsDeleted => DeletedAt is not null;

    /// <summary>
    /// Копия для читателей вне лока сервиса (карточка в памяти — не мутировать).
    /// Все поля — неизменяемые строки или значения, поверхностного клона хватит.
    /// </summary>
    internal V2Card Snapshot() => (V2Card)MemberwiseClone();
}

/// <summary>
/// Файл вложения — факт из папки `attachments/`, а не запись в скелете.
/// Источник правды — файловая система (KANBAN_V2.md §5, решение владельца
/// 2026-12-22): список вложений выводится сканированием папки, рассинхрона
/// «список в card.json vs файлы на диске» больше нет.
/// </summary>
public sealed record AttachmentInfo(string Name, long Size, DateTimeOffset ModifiedAt);

/// <summary>
/// Пункт todo карточки (`todo.json`, KANBAN_V2.md §4–§5): рабочая память всех,
/// кто над карточкой работает. Закрытый пункт получает Done/DoneBy/DoneAt.
/// </summary>
public sealed record TodoItem(
    string Id,
    string Text,
    bool Done = false,
    string? DoneBy = null,
    DateTimeOffset? DoneAt = null);

/// <summary>Список todo карточки (`todo.json`). Пункты не удаляются, а закрываются.</summary>
public sealed record TodoList(List<TodoItem> Items);

/// <summary>
/// Метаданные версии описания (в `versions/index.json`). Файл версии — чистый Markdown.
/// <paramref name="JobId"/> — якорь авто-сверки: id фоновой джобы, создавшей версию
/// (бьютифай/реролл); null — версия не из джобы (оригинал/ручная правка) или запись
/// старше поля (BACKGROUND_JOBS.md).
/// </summary>
public sealed record DescriptionVersion(
    string File,
    string Author,
    string Source,
    DateTimeOffset CreatedAt,
    bool Hidden = false,
    string? JobId = null);

/// <summary>Отношение «карточка ↔ агент» (в `assignments.json`). Владелец — менеджер канбана.</summary>
public sealed record CardAssignment(int CardId, string AgentId);

/// <summary>
/// Строка журнала карточки (`journal.jsonl`): структурный payload, не
/// JSON-строка внутри JSON. Поля From/To/Reason/Agent/Version — по типу события.
/// </summary>
public sealed record JournalEntry(
    long Seq,
    DateTimeOffset Timestamp,
    string Type,
    string Actor,
    string? From = null,
    string? To = null,
    string? Reason = null,
    string? Agent = null,
    string? Version = null,
    string? File = null);

/// <summary>`card.json` существует, но не парсится: карточка «повреждённая», не «отсутствующая».</summary>
public sealed class DamagedCardException(int cardId)
    : InvalidOperationException($"Карточка {cardId} повреждена: card.json не читается");
