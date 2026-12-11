namespace Shoggoth.Core.Projects;

/// <summary>
/// Индекс проектов (data/projects.json + data/projects/&lt;id&gt;/project.json,
/// PROJECTS.md). Единственный писатель — рантайм-процесс (§8.1). Источник
/// истины — каталоги проектов; projects.json — материализованный кэш
/// (перезаписывается при Save/Delete — для человека и диагностики).
/// </summary>
public interface IProjectStore
{
    /// <summary>Все проекты (скан каталогов data/projects/; сортировка по id).</summary>
    IReadOnlyList<Project> LoadAll();

    Project? Find(string projectId);

    void Save(Project project);

    /// <summary>
    /// Убрать проект из индекса (кэша). Удаление каталога данных
    /// (data/projects/&lt;id&gt;/, ворктри) — забота реестра: удаление сносит
    /// проект вместе с чатами (решение владельца 2026-12-11).
    /// </summary>
    bool Delete(string projectId);
}
