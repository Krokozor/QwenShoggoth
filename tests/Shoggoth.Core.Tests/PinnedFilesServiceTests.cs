using Shoggoth.Core.Runtime;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Закреплённые файлы (WORKSPACE_V2): pin/unpin, дедупликация, персист.
/// </summary>
public class PinnedFilesServiceTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), $"shoggoth-pin-{Guid.NewGuid():N}");

    public PinnedFilesServiceTests() => Directory.CreateDirectory(_root);

    private string FilePath => Path.Combine(_root, "pinned.json");

    [Fact]
    public void Pin_AddsAndLists()
    {
        var service = new PinnedFilesService();
        Assert.True(service.Pin("agent1", "report.md", "director"));
        var pins = service.List();
        Assert.Single(pins);
        Assert.Equal("agent1", pins[0].AgentId);
        Assert.Equal("report.md", pins[0].Path);
    }

    [Fact]
    public void Pin_Duplicate_Ignored()
    {
        var service = new PinnedFilesService();
        Assert.True(service.Pin("a", "f.md", "x"));
        Assert.False(service.Pin("a", "f.md", "x"));
        Assert.Single(service.List());
    }

    [Fact]
    public void Unpin_Removes()
    {
        var service = new PinnedFilesService();
        service.Pin("a", "f.md", "x");
        Assert.True(service.Unpin("a", "f.md"));
        Assert.False(service.Unpin("a", "f.md"));
        Assert.Empty(service.List());
    }

    [Fact]
    public void Pin_EmptyPath_Rejected()
    {
        // Пустой agentId больше не отказ: это проектный пин (null).
        var service = new PinnedFilesService();
        Assert.False(service.Pin("a", "", "x"));
        Assert.False(service.Pin(null, "  ", "x"));
        Assert.Empty(service.List());
    }

    [Fact]
    public void Pin_ProjectLevel_NullAgent_Allowed()
    {
        // WORKSPACE_V2: пин с диска (документация проекта) — без агента-владельца.
        var service = new PinnedFilesService();
        Assert.True(service.Pin(null, @"V:\docs\arch.md", "human"));
        var pins = service.List();
        Assert.Single(pins);
        Assert.Null(pins[0].AgentId);
        Assert.Equal(@"V:\docs\arch.md", pins[0].Path);
    }

    [Fact]
    public void Pin_ProjectLevel_EmptyAgent_NormalizedToNull()
    {
        var service = new PinnedFilesService();
        Assert.True(service.Pin("  ", "f.md", "human"));
        Assert.Null(service.List()[0].AgentId);
    }

    [Fact]
    public void Pin_ProjectLevel_Duplicate_Ignored()
    {
        var service = new PinnedFilesService();
        Assert.True(service.Pin(null, @"V:\docs\a.md", "human"));
        Assert.False(service.Pin(null, @"V:\docs\a.md", "human"));
        Assert.Single(service.List());
    }

    [Fact]
    public void Unpin_ProjectLevel_Removes()
    {
        var service = new PinnedFilesService();
        service.Pin(null, @"V:\docs\a.md", "human");
        Assert.True(service.Unpin(null, @"V:\docs\a.md"));
        Assert.Empty(service.List());
    }

    [Fact]
    public void PersistsAcrossInstances()
    {
        var first = new PinnedFilesService(FilePath);
        first.Pin("a", "report.md", "director");
        first.Pin("b", "notes.txt", "human");

        var second = new PinnedFilesService(FilePath);
        var pins = second.List();
        Assert.Equal(2, pins.Count);
        Assert.Contains(pins, p => p.AgentId == "a" && p.Path == "report.md");
        Assert.Contains(pins, p => p.AgentId == "b" && p.Path == "notes.txt");
    }

    [Fact]
    public void CorruptFile_StartsEmpty()
    {
        File.WriteAllText(FilePath, "{ not json");
        var service = new PinnedFilesService(FilePath);
        Assert.Empty(service.List());
    }

    [Fact]
    public void CorruptFile_WarningReported()
    {
        // D-15 (волна 4): битый файл виден оператору, а не молча съеден.
        File.WriteAllText(FilePath, "{ not json");
        var warnings = new List<string>();
        var service = new PinnedFilesService(FilePath, warnings.Add);

        Assert.Empty(service.List());
        Assert.Contains(warnings, w => w.Contains("pinned-files.json", StringComparison.Ordinal));
    }

    [Fact]
    public void LockedFile_DoesNotThrow_StartsEmpty()
    {
        // D-15 (волна 4): IOException при чтении (файл занят) не должен ронять
        // старт хоста — конструктор вызывается при разрешении DI.
        File.WriteAllText(FilePath, "[]");
        using var blocker = new FileStream(
            FilePath, FileMode.Open, FileAccess.Read, FileShare.None);

        var warnings = new List<string>();
        var service = new PinnedFilesService(FilePath, warnings.Add);

        Assert.Empty(service.List());
        Assert.NotEmpty(warnings);
    }

    [Fact]
    public void Close_AfterDelete_PinDoesNotRecreateFile()
    {
        // Удаление проекта (ClosePersistence): Close глушит персист.
        // AtomicFile.WriteAllText СОЗДАЁТ каталог при записи — запоздалый пин
        // идущего хода (тулза pin_file) восставил бы удалённый каталог проекта.
        var service = new PinnedFilesService(FilePath);
        service.Pin("a", "report.md", "director");
        service.Close();
        File.Delete(FilePath); // «каталог проекта удалён»

        service.Pin("b", "notes.txt", "human"); // запоздалый пин

        Assert.False(File.Exists(FilePath)); // файл не восставил
        Assert.Equal(2, service.List().Count); // in-memory состояние живо (контейнер ещё работает)
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* best effort */ }
    }
}