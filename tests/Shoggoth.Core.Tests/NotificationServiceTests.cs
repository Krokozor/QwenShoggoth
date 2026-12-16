using Shoggoth.Core.Notifications;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// NOTIFICATIONS (волна 1): кольцевой буфер глобальных нотификаций — Post/Clear,
/// кап, монотонный Id, изоляция снимка, потокобезопасность, round-trip снапшота.
/// </summary>
public class NotificationServiceTests : IDisposable
{
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "shoggoth-notif-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private string SnapshotPath => Path.Combine(_tempDir, "notifications.json");

    [Fact]
    public void Post_AddsItem_WithMonotonicId_AndRaisesChanged()
    {
        var service = new NotificationService();
        var raised = 0;
        service.Changed += () => raised++;

        service.Post("Директор", NotificationSeverity.Info, "готово");

        var item = Assert.Single(service.Items);
        Assert.Equal("Директор", item.Source);
        Assert.Equal(NotificationSeverity.Info, item.Severity);
        Assert.Equal("готово", item.Text);
        Assert.Equal(1, raised);

        service.Post("Система", NotificationSeverity.Error, "упало");
        Assert.Equal(2, service.Items.Count);
        Assert.True(service.Items[1].Id > service.Items[0].Id, "Id монотонны");
        Assert.Equal(2, raised);
    }

    [Fact]
    public void Cap_EvictsOldest()
    {
        var service = new NotificationService();

        for (var i = 0; i < NotificationService.Cap + 10; i++)
        {
            service.Post($"src-{i}", NotificationSeverity.Info, "x");
        }

        Assert.Equal(NotificationService.Cap, service.Items.Count);
        Assert.DoesNotContain(service.Items, i => i.Source == "src-0");
        Assert.Contains(service.Items, i => i.Source == $"src-{NotificationService.Cap + 9}");
    }

    [Fact]
    public void Clear_Empties_AndRaisesChanged()
    {
        var service = new NotificationService();
        service.Post("a", NotificationSeverity.Info, "x");
        var raised = 0;
        service.Changed += () => raised++;

        service.Clear();

        Assert.Empty(service.Items);
        Assert.Equal(1, raised);
    }

    [Fact]
    public void Items_Snapshot_IsIsolatedFromBuffer()
    {
        var service = new NotificationService();
        service.Post("a", NotificationSeverity.Info, "x");

        var snapshot = service.Items;
        service.Post("b", NotificationSeverity.Info, "y");

        // Снимок — копия: последующий Post не мутирует уже отданный массив.
        Assert.Single(snapshot);
        Assert.Equal(2, service.Items.Count);
    }

    [Fact]
    public void Post_Concurrent_NoExceptions_UniqueIds_WithinCap()
    {
        var service = new NotificationService();
        var total = 1000;

        Parallel.For(0, total, i =>
        {
            service.Post($"src-{i}", NotificationSeverity.Info, "x");
        });

        Assert.True(service.Items.Count <= NotificationService.Cap);
        var ids = service.Items.Select(i => i.Id).ToList();
        Assert.Equal(ids.Distinct().Count(), ids.Count); // дублей Id нет
    }

    [Fact]
    public void Snapshot_RoundTrip_PreservesItems_AndTimestamps()
    {
        var service = new NotificationService { SnapshotPath = SnapshotPath };
        service.Post("Директор", NotificationSeverity.Warning, "говно случилось", "#ff0000", "/agents/x/chat");
        service.Post("Система", NotificationSeverity.Error, "упало");
        var before = service.Items;

        var restored = new NotificationService { SnapshotPath = SnapshotPath };
        restored.Restore();

        var after = restored.Items;
        Assert.Equal(before.Count, after.Count);
        for (var i = 0; i < before.Count; i++)
        {
            Assert.Equal(before[i].Id, after[i].Id);
            Assert.Equal(before[i].Source, after[i].Source);
            Assert.Equal(before[i].Severity, after[i].Severity);
            Assert.Equal(before[i].Color, after[i].Color);
            Assert.Equal(before[i].Text, after[i].Text);
            Assert.Equal(before[i].Ts, after[i].Ts);
            Assert.Equal(before[i].Link, after[i].Link);
        }
    }

    [Fact]
    public void Restore_ContinuesIdSequence_AfterSnapshot()
    {
        var service = new NotificationService { SnapshotPath = SnapshotPath };
        service.Post("a", NotificationSeverity.Info, "x");
        var lastId = service.Items[^1].Id;

        var restored = new NotificationService { SnapshotPath = SnapshotPath };
        restored.Restore();
        restored.Post("b", NotificationSeverity.Info, "y");

        Assert.True(restored.Items[^1].Id > lastId, "Id после восстановления монотонны");
    }

    [Fact]
    public void Restore_CorruptFile_YieldsEmptyBuffer_NoThrow()
    {
        Directory.CreateDirectory(_tempDir);
        File.WriteAllText(SnapshotPath, "{ это не json ");

        var service = new NotificationService { SnapshotPath = SnapshotPath };
        var errors = new List<string>();
        service.OnError = errors.Add;
        service.Restore();

        Assert.Empty(service.Items);
        Assert.NotEmpty(errors); // сбой залогирован, а не проглочен молча
    }

    [Fact]
    public void Restore_NullElements_Skipped_NoThrow()
    {
        // Битый, но валидный JSON ([null, …]) — null-элементы не попадают в
        // буфер (иначе Items отравлен, а Max(Id) бросает после Clear).
        Directory.CreateDirectory(_tempDir);
        File.WriteAllText(SnapshotPath,
            """
            [null, {"Id":1,"Source":"a","Severity":"Info","Color":null,
            "Text":"x","Ts":"2026-12-16T00:00:00Z","Link":null}]
            """);

        var service = new NotificationService { SnapshotPath = SnapshotPath };
        service.Restore();

        Assert.Single(service.Items);
        Assert.Equal("a", service.Items[0].Source);
    }

    [Fact]
    public void Restore_MissingFile_YieldsEmptyBuffer_NoThrow()
    {
        var service = new NotificationService { SnapshotPath = SnapshotPath };
        service.Restore();
        Assert.Empty(service.Items);
    }

    [Fact]
    public void Save_WithoutSnapshotPath_IsNoOp()
    {
        var service = new NotificationService(); // SnapshotPath = null
        service.Post("a", NotificationSeverity.Info, "x");
        service.Save(); // не бросает, ничего не пишет
        Assert.Single(service.Items);
    }

    [Fact]
    public void Post_SubscriberThrows_DoesNotThrow_ItemRecorded_FailureLogged()
    {
        // Гонка Dispose/OnChanged: InvokeAsync по мёртвому circuit может бросить.
        // Контракт сервиса — «нотификация не роняет продюсера»: исключение
        // подписчика гасится и логируется, запись остаётся в буфере.
        var service = new NotificationService();
        var errors = new List<string>();
        service.OnError = errors.Add;
        service.Changed += () => throw new InvalidOperationException("circuit disposed");

        service.Post("a", NotificationSeverity.Info, "x");

        Assert.Single(service.Items);
        Assert.Contains(errors, e => e.Contains("subscriber failed"));
    }

    [Fact]
    public void Post_Concurrent_WithSnapshot_NoSaveErrors_ValidFile()
    {
        // Параллельные Post → параллельные Save: temp-файл сериализуется
        // _saveGate'ом, сбоев записи быть не должно, файл валиден.
        var service = new NotificationService { SnapshotPath = SnapshotPath };
        var errors = new List<string>();
        service.OnError = errors.Add;

        Parallel.For(0, 200, i => service.Post($"src-{i}", NotificationSeverity.Info, "x"));

        Assert.Empty(errors);
        var restored = new NotificationService { SnapshotPath = SnapshotPath };
        restored.Restore();
        Assert.True(restored.Items.Count > 0);
        Assert.True(restored.Items.Count <= NotificationService.Cap);
    }
}