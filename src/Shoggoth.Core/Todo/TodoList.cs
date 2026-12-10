namespace Shoggoth.Core.Todo;

/// <summary>
/// Статус пункта TODO-плана агента (opencode-семантика, без cancelled:
/// удаление пункта покрывает «отменено»). Сериализуется snake_case
/// (pending / in_progress / completed) — JsonFileStore.JsonStringEnumConverter.
/// </summary>
public enum TodoStatus
{
    Pending,
    InProgress,
    Completed,
}

/// <summary>
/// Пункт TODO-плана агента. Content — цель (одна строка), Status — статус.
/// </summary>
public sealed class TodoItem
{
    public string Content { get; set; } = string.Empty;

    public TodoStatus Status { get; set; } = TodoStatus.Pending;
}

/// <summary>
/// TODO-план агента: файл todo.json в каталоге агента (data/agents/&lt;id&gt;/todo.json).
/// Пер-агент: каждый агент ведёт свой индивидуальный план (папка агента = его дом,
/// модель владения QP sessions/&lt;id&gt;/). Если файла нет — плана нет (не создаём пустой).
///
/// LastModifiedBy — кто изменил план в последний раз: "agent" (тулза todo_write)
/// или "user" (правка в UI / API). штамп QP: источник виден и для отладки, и для
/// v2-напоминаний («план отредактировал пользователь»).
/// </summary>
public sealed class TodoList
{
    /// <summary>Версия формата (миграции при эволюции схемы; текущий — 1).</summary>
    public int Version { get; set; } = 1;

    public List<TodoItem> Items { get; set; } = [];

    public string LastModifiedBy { get; set; } = SourceAgent;

    public DateTimeOffset UpdatedAt { get; set; }

    public const string SourceAgent = "agent";

    public const string SourceUser = "user";

    /// <summary>Пункт «в работе» для pill-бейджа: первый in_progress.</summary>
    public TodoItem? Current => Items.Find(i => i.Status == TodoStatus.InProgress);

    public int DoneCount => Items.Count(i => i.Status == TodoStatus.Completed);
}