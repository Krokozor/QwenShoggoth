using Shoggoth.Core.Board;
using Shoggoth.Core.Events;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Регрессии D-2 и D-14 (аудит волны 4):
/// — битый/отсутствующий tasks.json не должен сбрасывать счётчик id задач
///   (переиспользование T-N → коллизии с чужими worktree/ветками);
/// — битый файл уходит в карантин и виден в логе, а не исчезает молча;
/// — журнал событий после ротации читается целиком (архивы + текущий файл),
///   а счётчик seq не дублируется после рестарта в окне ротации.
/// </summary>
public class BoardCorruptionTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_corrupt_" + Guid.NewGuid().ToString("N")[..8]);

    private JsonFileStore NewStore(out string boardDir)
    {
        var store = new JsonFileStore(_root);
        boardDir = store.Resolve("board");
        return store;
    }

    private static KanbanService NewService(JsonFileStore store) =>
        new(new JsonTaskBoard(store), new FileEventLog(store));

    [Fact]
    public void CorruptTasksJson_CounterRestoredFromJournal()
    {
        var store = new JsonFileStore(_root);
        var service = NewService(store);
        service.Create("A");
        service.Create("B");
        service.Create("C"); // T-1..T-3

        File.WriteAllText(store.Resolve("board/tasks.json"), "{ это не json");

        // «рестарт»: доска пуста (файл битый), но счётчик должен подняться из журнала
        var restarted = NewService(store);
        Assert.Empty(restarted.List());

        var next = restarted.Create("D");
        Assert.Equal("T-4", next.Id); // не T-1!
    }

    [Fact]
    public void CorruptTasksJson_Quarantined_AndWarned()
    {
        var store = new JsonFileStore(_root);
        NewService(store).Create("A"); // файл доски существует

        var path = store.Resolve("board/tasks.json");
        File.WriteAllText(path, "{ битый");

        var warnings = new List<string>();
        var reader = new JsonFileStore(_root);
        reader.CorruptFile = warnings.Add;

        Assert.Null(reader.Read<Dictionary<string, object>>("board/tasks.json"));
        Assert.Single(warnings);
        Assert.Contains("битый JSON", warnings[0], StringComparison.Ordinal);

        // Файл, уехав в карантин, освободил исходный путь
        Assert.False(File.Exists(path));
        Assert.Single(Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "tasks.json.corrupt-*"));
    }

    [Fact]
    public void CorruptTasksJson_OverwritesWithSingleCard_ButIdDoesNotCollide()
    {
        var store = new JsonFileStore(_root);
        var service = NewService(store);
        service.Create("A");
        service.Create("B"); // T-1, T-2

        File.WriteAllText(store.Resolve("board/tasks.json"), "[[[");

        var restarted = NewService(store);
        var next = restarted.Create("C");

        Assert.Equal("T-3", next.Id);
        // Доска после перезаписи содержит ровно одну карточку — остальные задачи
        // сохранены в карантине битого файла (см. CorruptTasksJson_Quarantined).
        Assert.Single(restarted.List());
    }

    [Fact]
    public void DeletedLastCard_NoIdReuse()
    {
        var store = new JsonFileStore(_root);
        var service = NewService(store);
        service.Create("A");
        service.Create("B");
        service.Create("C");
        service.Delete("T-3", "human"); // на доске T-1, T-2

        var restarted = NewService(store);
        Assert.Equal("T-4", restarted.Create("D").Id); // журнал помнит T-3
    }

    [Fact]
    public void MissingTasksJson_CounterRestoredFromJournal()
    {
        var store = new JsonFileStore(_root);
        var service = NewService(store);
        service.Create("A");
        service.Create("B");

        File.Delete(store.Resolve("board/tasks.json"));

        var restarted = NewService(store);
        Assert.Equal("T-3", restarted.Create("C").Id);
    }

    [Fact]
    public void HealthyBoard_CounterUnaffected()
    {
        var store = new JsonFileStore(_root);
        var service = NewService(store);
        service.Create("A");
        service.Create("B");

        // Журнал и доска согласованы — счётчик обычный
        Assert.Equal("T-3", NewService(store).Create("C").Id);
    }

    [Fact]
    public void EventLog_AfterRotation_ReadIncludesArchives()
    {
        var store = new JsonFileStore(_root);
        var log = new FileEventLog(store, maxFileSizeBytes: 300);
        for (var i = 0; i < 5; i++)
        {
            log.Append(new DomainEvent { Type = "test.event", PayloadJson = $"{{\"n\":{i}}}" });
        }

        // Ротация гарантированно случилась (5 событий > 300 байт)
        var boardDir = store.Resolve("board");
        Assert.NotEmpty(Directory.EnumerateFiles(boardDir, "events-*.jsonl"));

        var all = log.Read();
        Assert.Equal(5, all.Count); // один текущий файл видел бы меньше
        Assert.Equal(new long[] { 1, 2, 3, 4, 5 }, all.Select(e => e.Seq)); // seq монотонен по цепочке
    }

    [Fact]
    public void EventLog_RestartAfterRotation_ContinuesSeqWithoutDuplicates()
    {
        var store = new JsonFileStore(_root);
        var log = new FileEventLog(store, maxFileSizeBytes: 300);
        for (var i = 0; i < 5; i++)
        {
            log.Append(new DomainEvent { Type = "test.event" });
        }

        // Окно «ротация случилась, новый Append ещё не был»: текущий файл отсутствует
        File.Delete(store.Resolve("board/events.jsonl"));

        // «рестарт»: счётчик seq должен восстановиться из свежего архива
        var restarted = new FileEventLog(store, maxFileSizeBytes: 300);
        restarted.Append(new DomainEvent { Type = "after.restart" });

        var all = restarted.Read();
        Assert.Equal(all.Count, all.Select(e => e.Seq).Distinct().Count()); // нет дублей
        var last = all[^1];
        Assert.Equal("after.restart", last.Type);
        Assert.Equal(all.Max(e => e.Seq), last.Seq);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }
}
