using Shoggoth.Core.Agents;
using Shoggoth.Core.Events;
using Shoggoth.Core.Runtime;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// BROWSER.md §4.4: архивация скачиваний при удалении агента — файлы
/// перемещаются (не копируются) в архив проекта под айдишником агента,
/// событие agent.downloads_archived — в журнал. Пустая/отсутствующая помойка
/// — no-op (архив не создаётся).
/// </summary>
public class AgentArchiveTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_archive_" + Guid.NewGuid().ToString("N")[..8]);

    private readonly string _downloads;
    private readonly string _archive;
    private readonly FileEventLog _events;

    public AgentArchiveTests()
    {
        _downloads = Path.Combine(_root, "agents", "a1", "downloads");
        _archive = Path.Combine(_root, "archive", "agents", "a1", "downloads");
        Directory.CreateDirectory(_downloads);
        _events = new FileEventLog(new JsonFileStore(_root));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Fact]
    public void Archive_MovesFiles_AndLogsEvent()
    {
        File.WriteAllText(Path.Combine(_downloads, "report.pdf"), "data");
        Directory.CreateDirectory(Path.Combine(_downloads, "sub"));
        File.WriteAllText(Path.Combine(_downloads, "sub", "note.txt"), "n");

        var moved = AgentArchive.ArchiveDownloads(
            _downloads, _archive, _events, new AgentId("a1"));

        Assert.True(moved);
        Assert.False(Directory.Exists(_downloads), "помойка перенесена, а не скопирована");
        Assert.True(File.Exists(Path.Combine(_archive, "report.pdf")));
        Assert.True(File.Exists(Path.Combine(_archive, "sub", "note.txt")));
        Assert.Contains(
            _events.Read(),
            e => e.Type == DomainEventTypes.AgentDownloadsArchived);
    }

    [Fact]
    public void Archive_EmptyDir_NoOp()
    {
        var moved = AgentArchive.ArchiveDownloads(
            _downloads, _archive, _events, new AgentId("a1"));

        Assert.False(moved);
        Assert.False(Directory.Exists(_archive), "пустая помойка не создаёт архив");
        Assert.DoesNotContain(
            _events.Read(),
            e => e.Type == DomainEventTypes.AgentDownloadsArchived);
    }

    [Fact]
    public void Archive_MissingDir_NoOp()
    {
        var moved = AgentArchive.ArchiveDownloads(
            Path.Combine(_root, "nope"), _archive, _events, new AgentId("a1"));

        Assert.False(moved);
    }

    [Fact]
    public void Archive_Collision_Suffixes()
    {
        Directory.CreateDirectory(_archive);
        File.WriteAllText(Path.Combine(_archive, "report.pdf"), "old");
        File.WriteAllText(Path.Combine(_downloads, "report.pdf"), "new");

        var moved = AgentArchive.ArchiveDownloads(
            _downloads, _archive, _events, new AgentId("a1"));

        Assert.True(moved);
        Assert.Equal("old", File.ReadAllText(Path.Combine(_archive, "report.pdf")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(_archive, "report_1.pdf")));
    }
}