using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// JsonFileStore.Resolve (W5-8, волна 5): defense-in-depth — путь обязан
/// оставаться под корнем хранилища. Сейчас все вызовы внутренне-сгенерированные,
/// но Resolve — публичный seam хранилища.
/// </summary>
public class JsonFileStoreTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_jsonstore_" + Guid.NewGuid().ToString("N")[..8]);

    public JsonFileStoreTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
            // best-effort
        }
    }

    [Fact]
    public void Resolve_NormalPath_UnderRoot()
    {
        var store = new JsonFileStore(_root);

        var full = store.Resolve(Path.Combine("agents", "abc123", "state.json"));

        Assert.StartsWith(_root, full);
        Assert.EndsWith(Path.Combine("agents", "abc123", "state.json"), full);
    }

    [Fact]
    public void Resolve_Traversal_Throws()
    {
        var store = new JsonFileStore(_root);

        Assert.Throws<ArgumentException>(() => store.Resolve(Path.Combine("agents", "..", "..", "evil.json")));
        Assert.Throws<ArgumentException>(() => store.Resolve("..\\evil.json"));
    }

    [Fact]
    public void Resolve_AbsolutePathOutsideRoot_Throws()
    {
        var store = new JsonFileStore(_root);
        var outside = Path.Combine(Path.GetTempPath(), "outside-" + Guid.NewGuid().ToString("N")[..8] + ".json");

        Assert.Throws<ArgumentException>(() => store.Resolve(outside));
    }

    [Fact]
    public void Resolve_RootItself_Allowed()
    {
        var store = new JsonFileStore(_root);

        // Resolve("") → корень хранилища — легитимный случай (обход каталога).
        var full = store.Resolve(string.Empty);

        Assert.Equal(Path.GetFullPath(_root), full.TrimEnd(Path.DirectorySeparatorChar));
    }

    [Fact]
    public void Close_WritesAreNoOps_DirectoryNotRecreated()
    {
        // Удаление проекта закрывает хранилище: запоздалые записи (персист
        // идущего хода) не должны восставать удалённый каталог —
        // AtomicFile/AppendText создают каталог при записи.
        var projectDir = Path.Combine(_root, "projects", "test");
        Directory.CreateDirectory(projectDir);
        var store = new JsonFileStore(projectDir);

        store.Write("board/tasks.json", new { marker = 1 });
        Assert.True(File.Exists(Path.Combine(projectDir, "board", "tasks.json")));

        store.Close();
        Assert.True(store.IsClosed);

        // Все пути записи — no-op; каталог не пересоздаётся.
        Directory.Delete(projectDir, true);
        store.Write("board/tasks.json", new { marker = 2 });
        store.WriteText("board/events.jsonl", "строка\n");
        store.AppendText("agents/x/history.jsonl", "строка\n");

        Assert.False(Directory.Exists(projectDir));
    }

    [Fact]
    public void Close_ReadsStillWork()
    {
        // Читатели не блокируются закрытием (чтение с диска возможно всегда).
        var store = new JsonFileStore(_root);
        store.WriteText("file.txt", "содержимое");
        store.Close();

        Assert.Equal("содержимое", store.ReadText("file.txt"));
    }
}