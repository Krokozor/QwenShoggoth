using Shoggoth.Core.Board;
using Shoggoth.Core.Storage;

namespace Shoggoth.Infrastructure.Storage;

/// <summary>Канбан на JSON-файле: board/tasks.json (материализованное состояние, §8.2).</summary>
public sealed class JsonTaskBoard : ITaskBoard
{
    private const string FileName = "board/tasks.json";

    private readonly JsonFileStore _store;
    private readonly object _gate = new();

    public JsonTaskBoard(JsonFileStore store) => _store = store;

    public IReadOnlyList<TaskCard> Load()
    {
        lock (_gate)
        {
            var board = _store.Read<BoardFile>(FileName);
            return board?.Tasks ?? [];
        }
    }

    public void Save(TaskCard card)
    {
        lock (_gate)
        {
            var board = _store.Read<BoardFile>(FileName) ?? new BoardFile();
            var index = board.Tasks.FindIndex(t => t.Id == card.Id);
            if (index >= 0)
            {
                board.Tasks[index] = card;
            }
            else
            {
                board.Tasks.Add(card);
            }

            _store.Write(FileName, board);
        }
    }

    public void Delete(string taskId)
    {
        lock (_gate)
        {
            var board = _store.Read<BoardFile>(FileName);
            if (board is null)
            {
                return;
            }

            if (board.Tasks.RemoveAll(task => task.Id == taskId) > 0)
            {
                _store.Write(FileName, board);
            }
        }
    }

    private sealed class BoardFile
    {
        /// <summary>
        /// Версия формата tasks.json (миграции при эволюции схемы).
        /// Текущий формат — 1; файлы без поля считаются первыми.
        /// </summary>
        public int Version { get; set; } = 1;

        public List<TaskCard> Tasks { get; set; } = [];
    }
}