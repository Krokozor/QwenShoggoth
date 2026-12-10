using Shoggoth.Core.Board;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// D-12 (волна 4): доска живёт в памяти как снимок — List()/Find() не читают
/// файл; файл — персистентный слой (единственный писатель — рантайм-процесс).
/// </summary>
public class JsonTaskBoardTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_board_" + Guid.NewGuid().ToString("N")[..8]);

    [Fact]
    public void Load_CachesSnapshot_NoFileReread()
    {
        var store = new JsonFileStore(_root);
        var board = new JsonTaskBoard(store);
        board.Save(new TaskCard { Id = "T-1", Title = "Первая" });

        // Имитация внешнего удаления файла: снимок — источник истины в процессе.
        File.Delete(store.Resolve("board/tasks.json"));

        var loaded = board.Load();
        Assert.Single(loaded);
        Assert.Equal("T-1", loaded[0].Id);
    }

    [Fact]
    public void Save_PersistsFullBoard()
    {
        var store = new JsonFileStore(_root);
        var board = new JsonTaskBoard(store);
        board.Save(new TaskCard { Id = "T-1", Title = "Первая" });
        board.Save(new TaskCard { Id = "T-2", Title = "Вторая" });

        // Новый экземпляр (имитация рестарта) читает файл.
        var restarted = new JsonTaskBoard(store);
        Assert.Equal(2, restarted.Load().Count);
    }

    [Fact]
    public void Delete_RemovesFromSnapshotAndFile()
    {
        var store = new JsonFileStore(_root);
        var board = new JsonTaskBoard(store);
        board.Save(new TaskCard { Id = "T-1", Title = "Первая" });
        board.Save(new TaskCard { Id = "T-2", Title = "Вторая" });

        board.Delete("T-1");

        Assert.Single(board.Load());
        var restarted = new JsonTaskBoard(store);
        Assert.Equal("T-2", Assert.Single(restarted.Load()).Id);
    }

    [Fact]
    public void Save_ExistingId_ReplacesCard()
    {
        var store = new JsonFileStore(_root);
        var board = new JsonTaskBoard(store);
        board.Save(new TaskCard { Id = "T-1", Title = "Старое" });
        board.Save(new TaskCard { Id = "T-1", Title = "Новое" });

        var card = Assert.Single(board.Load());
        Assert.Equal("Новое", card.Title);
    }

    [Fact]
    public async Task Load_ConcurrentWithSave_NeverThrows()
    {
        // Аудит (гонка чтения/записи): Load() отдаёт защитную копию, поэтому
        // конкурентное перечитывание доски не должно падать «Collection was
        // modified», пока другой поток добавляет/удаляет карточки.
        var store = new JsonFileStore(_root);
        var board = new JsonTaskBoard(store);
        for (var i = 1; i <= 50; i++)
        {
            board.Save(new TaskCard { Id = $"T-{i}", Title = $"Карточка {i}" });
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        Exception? readError = null;
        var readTask = Task.Run(() =>
        {
            try
            {
                while (!cts.Token.IsCancellationRequested)
                {
                    // Полное перечисление — именно оно падало бы на живом List
                    // («Collection was modified») при конкурентной мутации.
                    _ = board.Load().Count;
                }
            }
            catch (Exception ex)
            {
                readError = ex;
            }
        });

        var writeTask = Task.Run(() =>
        {
            for (var i = 51; i <= 400 && !cts.IsCancellationRequested; i++)
            {
                board.Save(new TaskCard { Id = $"T-{i}", Title = $"Карточка {i}" });
                if (i % 3 == 0)
                {
                    board.Delete($"T-{i - 50}");
                }
            }
        });

        await Task.WhenAll(readTask, writeTask);
        Assert.Null(readError);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }
}
