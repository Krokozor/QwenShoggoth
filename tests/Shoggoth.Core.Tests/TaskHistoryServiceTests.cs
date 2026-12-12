using Shoggoth.Core.Board;
using Shoggoth.Core.Events;
using Shoggoth.Infrastructure.Storage;
using Xunit;
using TaskStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Журнал карточки (CARD_JOURNAL): фильтрация по задаче, порядок, причины.
/// </summary>
public class TaskHistoryServiceTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_history_" + Guid.NewGuid().ToString("N")[..8]);

    private KanbanService CreateKanban(out JsonFileStore store, out FileEventLog events)
    {
        store = new JsonFileStore(_root);
        events = new FileEventLog(store);
        return new KanbanService(new JsonTaskBoard(store), events);
    }

    [Fact]
    public void ForTask_ExactMatch_T1DoesNotCatchT12()
    {
        // Старый греп по подстроке в TaskDetails ловил бы «T-1» внутри «T-12».
        var kanban = CreateKanban(out _, out _);
        for (var i = 0; i < 12; i++)
        {
            kanban.Create($"Задача {i + 1}");
        }

        kanban.Move("T-12", TaskStatus.InProgress, "director", reason: "взяли в работу");

        var history = new TaskHistoryService(new FileEventLog(new JsonFileStore(_root)));
        var t1 = history.ForTask("T-1");
        var t12 = history.ForTask("T-12");

        Assert.Single(t1); // только создание
        Assert.Equal(2, t12.Count); // создание + перемещение
        Assert.Equal("взяли в работу", t12[0].Reason); // новые сверху
    }

    [Fact]
    public void ForTask_NewestFirst_WithSummaries()
    {
        var kanban = CreateKanban(out _, out _);
        var card = kanban.Create("Задача");
        kanban.Move(card.Id, TaskStatus.InProgress, "director");
        kanban.Move(card.Id, TaskStatus.Review, "director");

        var history = new TaskHistoryService(new FileEventLog(new JsonFileStore(_root)));
        var entries = history.ForTask(card.Id);

        Assert.Equal(3, entries.Count);
        Assert.Equal("Бэклог → В работе", entries[1].Summary);
        Assert.Equal("В работе → Ревью", entries[0].Summary);
        Assert.Equal("Карточка создана", entries[2].Summary);
        Assert.True(entries[0].Seq > entries[1].Seq && entries[1].Seq > entries[2].Seq);
    }

    [Fact]
    public void ForTask_Limit_TakesNewest()
    {
        var kanban = CreateKanban(out _, out _);
        var card = kanban.Create("Задача");
        kanban.Move(card.Id, TaskStatus.InProgress, "director");
        kanban.Move(card.Id, TaskStatus.Review, "director");

        var history = new TaskHistoryService(new FileEventLog(new JsonFileStore(_root)));
        var entries = history.ForTask(card.Id, limit: 2);

        Assert.Equal(2, entries.Count);
        Assert.Equal("В работе → Ревью", entries[0].Summary);
    }

    [Fact]
    public void ForTask_ReviewEventsIncluded_ReasonFromComments()
    {
        var kanban = CreateKanban(out _, out var events);
        var card = kanban.Create("Задача");

        // review.rejected — событие ReviewService; журнал карточки его показывает.
        events.Append(new DomainEvent
        {
            Type = DomainEventTypes.ReviewRejected,
            PayloadJson = """{"task":"T-1","comments":"тесты не прошли"}""",
            Actor = "director",
        });

        var history = new TaskHistoryService(events);
        var entries = history.ForTask(card.Id);

        Assert.Equal(2, entries.Count);
        Assert.Equal("Ревью: отклонено", entries[0].Summary);
        Assert.Equal("тесты не прошли", entries[0].Reason);
    }

    [Fact]
    public void ForTask_UnknownCard_Empty()
    {
        var kanban = CreateKanban(out _, out _);
        kanban.Create("Задача");

        var history = new TaskHistoryService(new FileEventLog(new JsonFileStore(_root)));
        Assert.Empty(history.ForTask("T-999"));
    }

    [Fact]
    public void CountsByTask_OnePassPerCard()
    {
        var kanban = CreateKanban(out _, out _);
        var a = kanban.Create("A");
        kanban.Create("B");
        kanban.Move(a.Id, TaskStatus.InProgress, "director");

        var history = new TaskHistoryService(new FileEventLog(new JsonFileStore(_root)));
        var counts = history.CountsByTask();

        Assert.Equal(2, counts["T-1"]); // создание + перемещение
        Assert.Equal(1, counts["T-2"]); // только создание
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }
}