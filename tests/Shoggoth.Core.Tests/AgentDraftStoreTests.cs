using Shoggoth.Core.Chat;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Серверное хранение состояния композера (COMPOSER_STATE.md): текст драфта +
/// отложенные вложения. Round-trip, пустое → удаление файла, изоляция по агенту,
/// стойкость к битому манифесту, пропуск записи на закрытом хранилище.
/// </summary>
public sealed class AgentDraftStoreTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), $"shoggoth-draft-{Guid.NewGuid():N}");
    private readonly JsonFileStore _jsonStore;
    private readonly FileAgentStore _agentStore;
    private readonly AgentDraftStore _drafts;

    public AgentDraftStoreTests()
    {
        Directory.CreateDirectory(_root);
        _jsonStore = new JsonFileStore(_root);
        _agentStore = new FileAgentStore(_jsonStore);
        _drafts = new AgentDraftStore(_agentStore);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch
        {
            // best-effort
        }
    }

    private static ChatAttachment Att(string name, string mime = "image/png", long size = 100) => new()
    {
        Path = $"agents/test/uploads/{name}",
        Mime = mime,
        SizeBytes = size,
        Caption = name,
    };

    private string DraftPath(string agentId) =>
        _agentStore.ResolveAgentPath(agentId, Path.Combine("draft", "draft.txt"));

    private string PendingPath(string agentId) =>
        _agentStore.ResolveAgentPath(agentId, Path.Combine("draft", "pending.json"));

    // ── Текст драфта ─────────────────────────────────────────────────────────

    [Fact]
    public void Draft_RoundTrip()
    {
        _drafts.SaveDraft("a1", "hello world");
        Assert.Equal("hello world", _drafts.LoadDraft("a1"));
    }

    [Fact]
    public void Draft_Missing_ReturnsNull()
    {
        Assert.Null(_drafts.LoadDraft("nobody"));
    }

    [Fact]
    public void Draft_Empty_RemovesFile()
    {
        _drafts.SaveDraft("a1", "text");
        _drafts.SaveDraft("a1", "");
        Assert.Null(_drafts.LoadDraft("a1"));
        Assert.False(File.Exists(DraftPath("a1")));
    }

    [Fact]
    public void Draft_Clear_Removes()
    {
        _drafts.SaveDraft("a1", "text");
        _drafts.ClearDraft("a1");
        Assert.Null(_drafts.LoadDraft("a1"));
    }

    [Fact]
    public void Draft_IsolatedPerAgent()
    {
        _drafts.SaveDraft("a1", "draft-one");
        _drafts.SaveDraft("a2", "draft-two");
        Assert.Equal("draft-one", _drafts.LoadDraft("a1"));
        Assert.Equal("draft-two", _drafts.LoadDraft("a2"));
    }

    // ── Отложенные вложения ──────────────────────────────────────────────────

    [Fact]
    public void Pending_RoundTrip()
    {
        var list = new[] { Att("a.png"), Att("b.txt", "text/plain", 42) };
        _drafts.SavePending("a1", list);
        var loaded = _drafts.LoadPending("a1");
        Assert.Equal(2, loaded.Count);
        Assert.Equal("a.png", loaded[0].Caption);
        Assert.Equal("image/png", loaded[0].Mime);
        Assert.Equal(42, loaded[1].SizeBytes);
    }

    [Fact]
    public void Pending_Missing_ReturnsEmpty()
    {
        Assert.Empty(_drafts.LoadPending("nobody"));
    }

    [Fact]
    public void Pending_Empty_RemovesFile()
    {
        _drafts.SavePending("a1", [Att("a.png")]);
        _drafts.SavePending("a1", []);
        Assert.Empty(_drafts.LoadPending("a1"));
        Assert.False(File.Exists(PendingPath("a1")));
    }

    [Fact]
    public void Pending_Corrupt_ReturnsEmpty()
    {
        var path = PendingPath("a1");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{ not json");
        Assert.Empty(_drafts.LoadPending("a1"));
    }

    [Fact]
    public void Pending_IsolatedPerAgent()
    {
        _drafts.SavePending("a1", [Att("one.png")]);
        _drafts.SavePending("a2", [Att("two.png")]);
        Assert.Equal("one.png", Assert.Single(_drafts.LoadPending("a1")).Caption);
        Assert.Equal("two.png", Assert.Single(_drafts.LoadPending("a2")).Caption);
    }

    // ── Закрытое хранилище (проект удаляется) ───────────────────────────────

    [Fact]
    public void ClosedStore_WritesSkipped_NoThrow()
    {
        _drafts.SaveDraft("a1", "before");
        _jsonStore.Close();

        // Записи на закрытом сторе — no-op, исключения нет (чат не роняем).
        _drafts.SaveDraft("a1", "after");
        _drafts.SavePending("a1", [Att("x.png")]);

        Assert.Equal("before", _drafts.LoadDraft("a1"));
        Assert.Empty(_drafts.LoadPending("a1"));
    }

    // ── Хелперы для тестов чистки с реальными файлами ───────────────────────

    private string SaveRealUpload(string agentId, string name) =>
        _agentStore.SaveUpload(agentId, name, [1, 2, 3]);

    private static ChatAttachment AttFrom(string dataRelativePath) => new()
    {
        Path = dataRelativePath,
        Mime = "image/png",
        SizeBytes = 3,
        Caption = Path.GetFileName(dataRelativePath),
    };

    private void AgeFile(string agentId, string dataRelativePath, TimeSpan age)
    {
        var uploadsDir = _agentStore.ResolveAgentPath(agentId, "uploads");
        File.SetLastWriteTimeUtc(
            Path.Combine(uploadsDir, Path.GetFileName(dataRelativePath)),
            DateTime.UtcNow - age);
    }

    // ── TTL-чистка сирот (COMPOSER_STATE фаза 1) ────────────────────────────

    [Fact]
    public void Cleanup_StalePending_DeletedAndDroppedFromManifest()
    {
        var path = SaveRealUpload("a1", "old.png");
        _drafts.SavePending("a1", [AttFrom(path)]);
        AgeFile("a1", path, TimeSpan.FromDays(8));

        var removed = _drafts.CleanupStale("a1", TimeSpan.FromDays(7));

        Assert.Equal(1, removed);
        Assert.Empty(_drafts.LoadPending("a1"));
    }

    [Fact]
    public void Cleanup_FreshPending_Kept()
    {
        var path = SaveRealUpload("a1", "new.png");
        _drafts.SavePending("a1", [AttFrom(path)]);

        var removed = _drafts.CleanupStale("a1", TimeSpan.FromDays(7));

        Assert.Equal(0, removed);
        Assert.Single(_drafts.LoadPending("a1"));
    }

    [Fact]
    public void Cleanup_StalePartOrphan_Deleted_Fresh_Kept()
    {
        var uploadsDir = _agentStore.ResolveAgentPath("a1", "uploads");
        Directory.CreateDirectory(uploadsDir);
        var stalePart = Path.Combine(uploadsDir, "up_stale.png.part");
        var freshPart = Path.Combine(uploadsDir, "up_fresh.png.part");
        File.WriteAllBytes(stalePart, [1]);
        File.WriteAllBytes(freshPart, [1]);
        File.SetLastWriteTimeUtc(stalePart, DateTime.UtcNow.AddDays(-8));

        var removed = _drafts.CleanupStale("a1", TimeSpan.FromDays(7));

        Assert.Equal(1, removed);
        Assert.False(File.Exists(stalePart));
        Assert.True(File.Exists(freshPart));
    }

    [Fact]
    public void Cleanup_SentFile_NotInManifest_Untouched()
    {
        var path = SaveRealUpload("a1", "sent.png");
        AgeFile("a1", path, TimeSpan.FromDays(30));

        var removed = _drafts.CleanupStale("a1", TimeSpan.FromDays(7));

        Assert.Equal(0, removed);
        var uploadsDir = _agentStore.ResolveAgentPath("a1", "uploads");
        Assert.True(File.Exists(Path.Combine(uploadsDir, Path.GetFileName(path))));
    }

    [Fact]
    public void DropPending_DeletesFileAndManifestEntry()
    {
        var path = SaveRealUpload("a1", "chip.png");
        _drafts.SavePending("a1", [AttFrom(path)]);

        _drafts.DropPending("a1", AttFrom(path));

        Assert.Empty(_drafts.LoadPending("a1"));
        var uploadsDir = _agentStore.ResolveAgentPath("a1", "uploads");
        Assert.False(File.Exists(Path.Combine(uploadsDir, Path.GetFileName(path))));
    }

    [Fact]
    public void DropPending_NotInManifest_FileNotDeleted()
    {
        // Кросс-таб: другой таб уже отправил файл (манифест cleared), а у этого
        // вкладки ещё висит старый чип — DropPending НЕ удаляет файл (он в истории).
        var path = SaveRealUpload("a1", "sent.png");
        _drafts.SavePending("a1", [AttFrom(path)]);
        _drafts.ClearPending("a1"); // имитация отправки в другом табе

        _drafts.DropPending("a1", AttFrom(path));

        var uploadsDir = _agentStore.ResolveAgentPath("a1", "uploads");
        Assert.True(File.Exists(Path.Combine(uploadsDir, Path.GetFileName(path))));
    }

    [Fact]
    public void Cleanup_StaleTmpOrphan_Deleted_Fresh_Kept()
    {
        // .tmp-сирота AtomicFile (крах между записью и Replace) в draft/.
        var draftDir = _agentStore.ResolveAgentPath("a1", "draft");
        Directory.CreateDirectory(draftDir);
        var staleTmp = Path.Combine(draftDir, "draft.txt.oldguid.tmp");
        var freshTmp = Path.Combine(draftDir, "draft.txt.newguid.tmp");
        File.WriteAllText(staleTmp, "x");
        File.WriteAllText(freshTmp, "x");
        File.SetLastWriteTimeUtc(staleTmp, DateTime.UtcNow.AddDays(-8));

        var removed = _drafts.CleanupStale("a1", TimeSpan.FromDays(7));

        Assert.Equal(1, removed);
        Assert.False(File.Exists(staleTmp));
        Assert.True(File.Exists(freshTmp));
    }
}