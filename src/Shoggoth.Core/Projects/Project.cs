namespace Shoggoth.Core.Projects;

/// <summary>
/// Статус проекта (docs/internal/plans/PROJECTS.md). Active — единственный
/// рабочий проект (wake-цикл крутится); Paused — агенты спят (не потребляют
/// слоты, история цела). Архивации нет: проект либо существует и используется,
/// либо удаляется вместе со своими чатами.
/// </summary>
public enum ProjectStatus
{
    Active,
    Paused,
}

/// <summary>
/// Источник имени проекта (PROJECTS.md «Именование»). User — задал человек
/// (при создании или переименовал): авто-именование его не перекрывает;
/// Pending — временное имя, ждём джобу project_name; Auto — дала джоба.
/// </summary>
public enum ProjectNameSource
{
    User,
    Pending,
    Auto,
}

/// <summary>
/// Проект — изолированное рабочее пространство (PROJECTS.md): свой борд,
/// агенты, чаты, закреплённые файлы, git-ворктри. Метаданные — в
/// data/projects/&lt;id&gt;/project.json; data/projects.json — материализованный
/// кэш (<see cref="IProjectStore"/>).
/// </summary>
public sealed class Project
{
    /// <summary>Короткий id (имя каталога в data/projects/).</summary>
    public required string Id { get; init; }

    public string Name { get; set; } = "";

    public ProjectNameSource NameSource { get; set; } = ProjectNameSource.Pending;

    public ProjectStatus Status { get; set; } = ProjectStatus.Paused;

    /// <summary>
    /// Папка проекта (PROJECTS.md «Рабочая папка»): где проект «херачит». Задаёт
    /// директор (тулза set_project_workdir) или владелец (UI/API); известна всем
    /// агентам проекта (блок в системном промпте) и служит рабочей директорией
    /// агента по умолчанию (явный set_workdir агента важнее). Null — не задана:
    /// агент без явного set_workdir получает «нет рабочей директории» (молчаливого
    /// фолбэка в корень харнесса нет — урок KANBAN_V2 §471).
    /// </summary>
    public string? WorkDir { get; set; }

    /// <summary>Версия формата project.json (миграции при эволюции схемы).</summary>
    public int Version { get; set; } = 1;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Когда проект последний раз переключали в active.</summary>
    public DateTimeOffset? LastActiveAt { get; set; }

    /// <summary>Новый id проекта — короткий guid (8 hex-символов, как AgentId).</summary>
    public static string NewId() => Guid.NewGuid().ToString("N")[..8];
}
