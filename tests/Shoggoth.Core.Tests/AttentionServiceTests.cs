using System.Text.Json;
using Shoggoth.Core.Board;
using Shoggoth.Core.Events;
using Shoggoth.Core.Notifications;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// USER_ATTENTION (волна 1): кольцевой буфер сигналов «агент закончил /
/// спрашивает» — живой путь (Record), восстановление из журнала (Restore),
/// кап и сниппет.
/// </summary>
public class AttentionServiceTests
{
    [Fact]
    public void Record_AddsItem_AndRaisesChanged()
    {
        var service = new AttentionService();
        var raised = 0;
        service.Changed += () => raised++;

        service.Record("agent-1", AttentionSignalKind.FinalReport, "готово");

        var item = Assert.Single(service.Items);
        Assert.Equal("agent-1", item.AgentId);
        Assert.Equal(AttentionSignalKind.FinalReport, item.Kind);
        Assert.Equal("готово", item.Snippet);
        Assert.Equal(1, raised);
    }

    [Fact]
    public void Cap_EvictsOldest()
    {
        var service = new AttentionService();

        for (var i = 0; i < AttentionService.Cap + 10; i++)
        {
            service.Record($"agent-{i}", AttentionSignalKind.FinalReport, "x");
        }

        Assert.Equal(AttentionService.Cap, service.Items.Count);
        Assert.DoesNotContain(service.Items, i => i.AgentId == "agent-0");
        Assert.Contains(service.Items, i => i.AgentId == $"agent-{AttentionService.Cap + 9}");
    }

    [Fact]
    public void Restore_ReadsFinalReportAndQuestion_FromLog()
    {
        var log = new FakeEventLog();
        log.Append(new DomainEvent
        {
            Type = DomainEventTypes.AgentFinalReport,
            Timestamp = DateTimeOffset.UtcNow.AddMinutes(-5),
            PayloadJson = JsonSerializer.Serialize(
                new { agent = "a1", report = "финальный ответ" }, DomainJson.Options),
        });
        log.Append(new DomainEvent
        {
            Type = DomainEventTypes.DecisionAsked,
            Timestamp = DateTimeOffset.UtcNow.AddMinutes(-1),
            PayloadJson = JsonSerializer.Serialize(
                new HumanDecision(
                    Guid.NewGuid(), "a2",
                    new DecisionRequest([new SurveyQuestion(
                        "заголовок", "вопрос?",
                        [new SurveyOption("да", null), new SurveyOption("нет", null)], false)])),
                DomainJson.Options),
        });
        // Мусор в журнале не должен ронять восстановление.
        log.Append(new DomainEvent
        {
            Type = DomainEventTypes.AgentFinalReport,
            PayloadJson = "{broken",
        });

        var service = new AttentionService();
        var raised = 0;
        service.Changed += () => raised++;
        service.Restore(log);

        Assert.Equal(0, raised); // восстановление молчит — подписчиков ещё нет
        Assert.Equal(2, service.Items.Count);
        Assert.Equal(AttentionSignalKind.FinalReport, service.Items[0].Kind);
        Assert.Equal("a1", service.Items[0].AgentId);
        Assert.Equal(AttentionSignalKind.Question, service.Items[1].Kind);
        Assert.Equal("a2", service.Items[1].AgentId);
        Assert.Equal("вопрос?", service.Items[1].Snippet);
    }

    [Fact]
    public void Restore_SkipsSuppressedFinalReport_AndKeepsOldPayloads()
    {
        var log = new FakeEventLog();
        log.Append(new DomainEvent
        {
            Type = DomainEventTypes.AgentFinalReport,
            PayloadJson = JsonSerializer.Serialize(
                new { agent = "a1", report = "промежуточный", signal = false }, DomainJson.Options),
        });
        log.Append(new DomainEvent
        {
            Type = DomainEventTypes.AgentFinalReport,
            PayloadJson = JsonSerializer.Serialize(
                new { agent = "a2", report = "финальный", signal = true }, DomainJson.Options),
        });
        // Старый журнал без поля signal — прежнее поведение: показываем.
        log.Append(new DomainEvent
        {
            Type = DomainEventTypes.AgentFinalReport,
            PayloadJson = JsonSerializer.Serialize(
                new { agent = "a3", report = "старый отчёт" }, DomainJson.Options),
        });

        var service = new AttentionService();
        service.Restore(log);

        Assert.Equal(["a2", "a3"], service.Items.Select(i => i.AgentId).ToArray());
    }

    [Fact]
    public void Record_UsesProvidedTimestamp()
    {
        var service = new AttentionService();
        var ts = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

        service.Record("a1", AttentionSignalKind.FinalReport, "x", ts);

        Assert.Equal(ts, Assert.Single(service.Items).Ts);
    }

    [Fact]
    public void Snippet_FlattensNewlines_AndTruncates()
    {
        var service = new AttentionService();
        var text = string.Join("\n", Enumerable.Repeat("слово ".PadRight(100), 5));

        service.Record("a", AttentionSignalKind.FinalReport, text);

        var snippet = Assert.Single(service.Items).Snippet;
        Assert.DoesNotContain("\n", snippet);
        Assert.True(snippet.Length <= 141); // 140 + многоточие
        Assert.EndsWith("…", snippet);
    }

    // — NOTIFICATIONS: зеркалирование живых сигналов в глобальную панель —

    [Fact]
    public void Record_MirrorsToNotifications_WithSeverityMapping()
    {
        var service = new AttentionService { Notifications = new NotificationService() };

        service.Record("a1", AttentionSignalKind.FinalReport, "готово");
        service.Record("a2", AttentionSignalKind.Question, "вопрос?");
        service.Record("a3", AttentionSignalKind.Failure, "упало");

        var items = service.Notifications!.Items;
        Assert.Equal(3, items.Count);
        // FinalReport → Info, Question → Warning, Failure → Error.
        Assert.Equal(NotificationSeverity.Info, items[0].Severity);
        Assert.Equal(NotificationSeverity.Warning, items[1].Severity);
        Assert.Equal(NotificationSeverity.Error, items[2].Severity);
        // Source — id агента (резолвер не задан), link — на чат.
        Assert.Equal("a1", items[0].Source);
        Assert.Equal("/agents/a1/chat", items[0].Link);
    }

    [Fact]
    public void Record_Mirrors_UsesDisplayResolver_ForSourceAndColor()
    {
        var service = new AttentionService
        {
            Notifications = new NotificationService(),
            DisplayResolver = id => id == "a1" ? ("Директор", "#ff0000") : null,
        };

        service.Record("a1", AttentionSignalKind.FinalReport, "готово");
        service.Record("zz", AttentionSignalKind.FinalReport, "готово");

        var items = service.Notifications!.Items;
        // Резолвер вернул имя + цвет → source = «Директор», цвет прокинут.
        Assert.Equal("Директор", items[0].Source);
        Assert.Equal("#ff0000", items[0].Color);
        // Агент не найден → фолбэк: id агента, цвет null.
        Assert.Equal("zz", items[1].Source);
        Assert.Null(items[1].Color);
    }

    [Fact]
    public void Restore_DoesNotMirror_ToNotifications()
    {
        var log = new FakeEventLog();
        log.Append(new DomainEvent
        {
            Type = DomainEventTypes.AgentFinalReport,
            Timestamp = DateTimeOffset.UtcNow,
            PayloadJson = System.Text.Json.JsonSerializer.Serialize(
                new { agent = "a1", report = "финал" }, DomainJson.Options),
        });

        var service = new AttentionService { Notifications = new NotificationService() };
        service.Restore(log);

        // Восстановление истории не должно засорять панель нотификаций.
        Assert.Single(service.Items);
        Assert.Empty(service.Notifications!.Items);
    }

    [Fact]
    public void Record_WithoutNotifications_DoesNotThrow()
    {
        var service = new AttentionService(); // Notifications = null
        service.Record("a1", AttentionSignalKind.FinalReport, "готово");
        Assert.Single(service.Items);
    }

    private sealed class FakeEventLog : IEventLog
    {
        public List<DomainEvent> Events { get; } = [];

        public void Append(DomainEvent ev) => Events.Add(ev);

        public IReadOnlyList<DomainEvent> Read() => Events;
    }
}
