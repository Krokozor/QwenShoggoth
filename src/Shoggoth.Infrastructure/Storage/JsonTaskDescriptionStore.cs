using Shoggoth.Core.Board;

namespace Shoggoth.Infrastructure.Storage;

/// <summary>
/// Версии описаний на JSON-файле: board/task-descriptions.json (паттерн
/// <c>JsonTaskBoard</c>: снимок в памяти + write-through). Отдельный файл, НЕ
/// tasks.json — версии не должны раздувать материализованный кэш доски.
/// </summary>
public sealed class JsonTaskDescriptionStore : ITaskDescriptionStore
{
    private const string FileName = "board/task-descriptions.json";

    private readonly JsonFileStore _store;
    private readonly object _gate = new();
    private List<TaskDescriptionVersion>? _snapshot;

    public JsonTaskDescriptionStore(JsonFileStore store) => _store = store;

    public IReadOnlyList<TaskDescriptionVersion> Load()
    {
        lock (_gate)
        {
            return Snapshot.ToList();
        }
    }

    public void Save(TaskDescriptionVersion version)
    {
        lock (_gate)
        {
            var index = Snapshot.FindIndex(existing => existing.Id == version.Id);
            if (index >= 0)
            {
                Snapshot[index] = version;
            }
            else
            {
                Snapshot.Add(version);
            }

            _store.Write(FileName, new VersionsFile { Versions = Snapshot });
        }
    }

    private List<TaskDescriptionVersion> Snapshot
    {
        get
        {
            _snapshot ??= _store.Read<VersionsFile>(FileName)?.Versions ?? [];
            return _snapshot;
        }
    }

    private sealed class VersionsFile
    {
        /// <summary>Версия формата (миграции при эволюции схемы).</summary>
        public int Version { get; set; } = 1;

        public List<TaskDescriptionVersion> Versions { get; set; } = [];
    }
}