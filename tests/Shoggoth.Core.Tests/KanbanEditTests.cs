using Shoggoth.Core.Board;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// P1: правка и удаление карточек канбана (события task.updated / task.deleted).
/// </summary>
public class KanbanEditTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), $"shoggoth-kanban-{Guid.NewGuid():N}");
    private readonly JsonFileStore _store;
    private readonly FileEventLog _events;
    private readonly KanbanService _kanban;

    public KanbanEditTests()
    {
        Directory.CreateDirectory(_root);
        _store = new JsonFileStore(_root);
        _events = new FileEventLog(_store);
        _kanban = new KanbanService(new JsonTaskBoard(_store), _events);
    }

    [Fact]
    public void Update_ChangesFields_AndLogsEvent()
    {
        var card = _kanban.Create("Старое название");

        var updated = _kanban.Update(card.Id, "Новое", null, 5, "приёмка", "human");

        Assert.NotNull(updated);
        Assert.Equal("Новое", updated!.Title);
        Assert.Equal(5, updated.Priority);
        Assert.Equal("приёмка", updated.AcceptanceCriteria);
        Assert.Contains(_events.Read(), e => e.Type == "task.updated");
    }

    [Fact]
    public void Update_NullFields_KeepValues()
    {
        var card = _kanban.Create("Задача", description: "описание", priority: 3);

        var updated = _kanban.Update(card.Id, null, "новое описание", null, null, "human");

        Assert.Equal("Задача", updated!.Title);
        Assert.Equal("новое описание", updated.Description);
        Assert.Equal(3, updated.Priority);
    }

    [Fact]
    public void Update_UnknownCard_ReturnsNull()
    {
        Assert.Null(_kanban.Update("T-999", "x", null, null, null, "human"));
    }

    [Fact]
    public void Delete_RemovesCard_AndLogsEvent()
    {
        var card = _kanban.Create("Временная");

        Assert.True(_kanban.Delete(card.Id, "human"));
        Assert.Null(_kanban.Find(card.Id));
        Assert.Contains(_events.Read(), e => e.Type == "task.deleted");
    }

    [Fact]
    public void Delete_UnknownCard_ReturnsFalse()
    {
        Assert.False(_kanban.Delete("T-999", "human"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* best effort */ }
    }
}