using Shoggoth.Core.Projects;

namespace Shoggoth.Infrastructure.Storage;

/// <summary>
/// Файловый индекс проектов (PROJECTS.md): источник истины —
/// data/projects/&lt;id&gt;/project.json; data/projects.json — материализованный
/// кэш (LoadAll его НЕ читает: скан каталогов дёшев и исключает устаревание;
/// кэш перезаписывается при Save/Delete и <see cref="RebuildCache"/> — для
/// человека и диагностики). Отсутствующий/битый project.json → запись из
/// имени каталога
/// (name = id каталога, nameSource = user — авто-именование не трогает).
/// </summary>
public sealed class JsonProjectStore : IProjectStore
{
    private const string IndexFile = "projects.json";
    private const string ProjectsDir = "projects";
    private const string ProjectFileName = "project.json";

    private readonly JsonFileStore _store;
    private readonly object _gate = new();

    public JsonProjectStore(JsonFileStore store) => _store = store;

    public IReadOnlyList<Project> LoadAll()
    {
        lock (_gate)
        {
            return Scan();
        }
    }

    public Project? Find(string projectId)
    {
        lock (_gate)
        {
            return Scan().FirstOrDefault(p => p.Id == projectId);
        }
    }

    public void Save(Project project)
    {
        lock (_gate)
        {
            _store.Write(ProjectRelative(project.Id), project);
            _store.Write(IndexFile, Scan());
        }
    }

    public bool Delete(string projectId)
    {
        lock (_gate)
        {
            var cache = _store.Read<List<Project>>(IndexFile);
            if (cache is null)
            {
                return false;
            }

            var removed = cache.RemoveAll(p => p.Id == projectId);
            if (removed > 0)
            {
                _store.Write(IndexFile, cache);
            }

            return removed > 0;
        }
    }

    /// <summary>Перезаписать кэш (projects.json) сканом каталогов проектов.</summary>
    public void RebuildCache()
    {
        lock (_gate)
        {
            _store.Write(IndexFile, Scan());
        }
    }

    private List<Project> Scan()
    {
        var root = _store.Resolve(ProjectsDir);
        if (!Directory.Exists(root))
        {
            return [];
        }

        var result = new List<Project>();
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            var id = Path.GetFileName(dir);
            var project = _store.Read<Project>(ProjectRelative(id));
            result.Add(project is null || string.IsNullOrWhiteSpace(project.Id)
                ? new Project { Id = id, Name = id, NameSource = ProjectNameSource.User }
                : project);
        }

        result.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
        return result;
    }

    private static string ProjectRelative(string projectId) =>
        Path.Combine(ProjectsDir, projectId, ProjectFileName);
}
