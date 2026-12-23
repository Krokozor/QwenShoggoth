using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Storage;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

public class FileAgentStoreTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_store_" + Guid.NewGuid().ToString("N")[..8]);

    private FileAgentStore CreateStore() => new(new JsonFileStore(_root));

    [Fact]
    public void State_RoundTrip()
    {
        var store = CreateStore();
        store.SaveState(new AgentStateRecord
        {
            Id = "abc12345",
            Name = "Worker-1",
            ProfileId = "worker",
            Persistent = true,
            State = AgentState.Idle,
            NextMessageId = 7,
            LastReport = "готово",
        });

        var loaded = store.LoadState("abc12345");

        Assert.NotNull(loaded);
        Assert.Equal("abc12345", loaded!.Id);
        Assert.Equal("Worker-1", loaded.Name);
        Assert.True(loaded.Persistent);
        Assert.Equal(AgentState.Idle, loaded.State);
        Assert.Equal(7, loaded.NextMessageId);
        Assert.Equal("готово", loaded.LastReport);
    }

    [Fact]
    public void LoadAllStates_FindsAllAgents()
    {
        var store = CreateStore();
        store.SaveState(new AgentStateRecord { Id = "aaa11111", ProfileId = "worker" });
        store.SaveState(new AgentStateRecord { Id = "bbb22222", ProfileId = "worker" });

        var all = store.LoadAllStates();

        Assert.Equal(2, all.Count);
        Assert.Contains(all, record => record.Id == "aaa11111");
        Assert.Contains(all, record => record.Id == "bbb22222");
    }

    [Fact]
    public void History_RoundTrip_WithToolCalls()
    {
        var store = CreateStore();
        var messages = new List<ChatMessage>
        {
            new() { Id = 1, Role = ChatRole.System, Content = "Ты — исполнитель." },
            new() { Id = 2, Role = ChatRole.User, Content = "Сделай задачу" },
            new()
            {
                Id = 3,
                Role = ChatRole.Assistant,
                Content = "",
                ToolCalls =
                [
                    new ToolCall { Id = "call_1", Name = "read_file", ArgumentsJson = "{\"path\":\"a.txt\"}" },
                ],
            },
            new() { Id = 4, Role = ChatRole.Tool, Content = "содержимое файла", ToolCallId = "call_1" },
        };

        store.SaveHistory("agent1", messages);
        var loaded = store.LoadHistory("agent1");

        Assert.Equal(4, loaded.Count);
        Assert.Equal(ChatRole.System, loaded[0].Role);
        Assert.Single(loaded[2].ToolCalls);
        Assert.Equal("read_file", loaded[2].ToolCalls[0].Name);
        Assert.Equal("call_1", loaded[3].ToolCallId);
    }

    [Fact]
    public void History_RoundTrip_UsageAndTimestamp()
    {
        // Волна 2: мета-строка сообщения (время + токены) переживает персист.
        // Старая история (полей нет) — null, рендер не ломается.
        var store = CreateStore();
        var ts = new DateTimeOffset(2026, 12, 10, 12, 34, 56, TimeSpan.Zero);
        var messages = new List<ChatMessage>
        {
            new()
            {
                Id = 1,
                Role = ChatRole.Assistant,
                Content = "hi",
                Usage = new LlmUsage(120, 34),
                Timestamp = ts,
                PromptSnapshot = "=== user ===\nПривет!\n",
            },
            new() { Id = 2, Role = ChatRole.User, Content = "старое сообщение" },
        };

        store.SaveHistory("agent1", messages);
        var loaded = store.LoadHistory("agent1");

        Assert.Equal(2, loaded.Count);
        Assert.Equal(new LlmUsage(120, 34), loaded[0].Usage);
        Assert.Equal(ts, loaded[0].Timestamp);
        Assert.Equal("=== user ===\nПривет!\n", loaded[0].PromptSnapshot);
        Assert.Null(loaded[1].Usage);
        Assert.Null(loaded[1].Timestamp);
        Assert.Null(loaded[1].PromptSnapshot);
    }

    [Fact]
    public void History_CorruptedLine_Skipped()
    {
        var store = CreateStore();
        store.SaveHistory("agent1",
        [
            new ChatMessage { Id = 1, Role = ChatRole.User, Content = "first" },
            new ChatMessage { Id = 2, Role = ChatRole.User, Content = "second" },
        ]);

        // Бьём файл: дописываем битую строку (§16.16 — битое не роняет).
        var path = Path.Combine(_root, "agents", "agent1", "history.jsonl");
        File.AppendAllText(path, "{broken json\n");

        var loaded = store.LoadHistory("agent1");

        Assert.Equal(2, loaded.Count);
    }

    [Fact]
    public void Inbox_RoundTrip()
    {
        var store = CreateStore();
        var now = DateTimeOffset.UtcNow;
        store.SaveInbox("agent1",
        [
            new InboxMessage("hello", "human", now),
            new InboxMessage("world", "agent:abc", now),
        ]);

        var loaded = store.LoadInbox("agent1");

        Assert.Equal(2, loaded.Count);
        Assert.Equal("hello", loaded[0].Text);
        Assert.Equal("agent:abc", loaded[1].From);
    }

    [Fact]
    public void BackupHistory_CopiesFile()
    {
        var store = CreateStore();
        store.SaveHistory("agent1",
            [new ChatMessage { Id = 1, Role = ChatRole.User, Content = "x" }]);

        store.BackupHistory("agent1");

        var backup = Path.Combine(_root, "agents", "agent1", "history.backup.jsonl");
        Assert.True(File.Exists(backup));
    }

    [Fact]
    public void AppendHistory_AppendsToExisting_OrderPreserved()
    {
        // Аудит (append-only история): SaveHistory кладёт базу, AppendHistory
        // дописывает хвост — LoadHistory отдаёт всё по порядку, без дублей.
        var store = CreateStore();
        store.SaveHistory("agent1",
        [
            new ChatMessage { Id = 1, Role = ChatRole.System, Content = "sys" },
            new ChatMessage { Id = 2, Role = ChatRole.User, Content = "u1" },
        ]);

        store.AppendHistory("agent1",
        [
            new ChatMessage { Id = 3, Role = ChatRole.Assistant, Content = "a1" },
            new ChatMessage { Id = 4, Role = ChatRole.Tool, Content = "t1", ToolCallId = "c1" },
        ]);

        var loaded = store.LoadHistory("agent1");

        Assert.Equal(4, loaded.Count);
        Assert.Equal([1, 2, 3, 4], loaded.Select(m => m.Id));
        Assert.Equal("a1", loaded[2].Content);
        Assert.Equal("c1", loaded[3].ToolCallId);
    }

    [Fact]
    public void AppendHistory_ToMissingFile_CreatesIt()
    {
        // Файла истории ещё нет (первый ход) — AppendHistory создаёт его.
        var store = CreateStore();

        store.AppendHistory("agent1",
            [new ChatMessage { Id = 1, Role = ChatRole.System, Content = "sys" }]);

        var loaded = store.LoadHistory("agent1");
        Assert.Single(loaded);
        Assert.Equal("sys", loaded[0].Content);
    }

    [Fact]
    public void AppendHistory_EmptyList_NoOp()
    {
        // Пустой батч (ход без новых сообщений) — файл не создаётся и не растёт.
        var store = CreateStore();

        store.AppendHistory("agent1", []);

        Assert.Empty(store.LoadHistory("agent1"));
        Assert.False(File.Exists(Path.Combine(_root, "agents", "agent1", "history.jsonl")));
    }

    [Fact]
    public void AppendHistory_ThenSaveHistory_FullRewriteWins()
    {
        // Surgery/компакция после дозаписей делают полный SaveHistory — он
        // замещает содержимое (append-only хвост больше не «прилипает»).
        var store = CreateStore();
        store.AppendHistory("agent1",
        [
            new ChatMessage { Id = 1, Role = ChatRole.User, Content = "old1" },
            new ChatMessage { Id = 2, Role = ChatRole.User, Content = "old2" },
        ]);

        store.SaveHistory("agent1",
            [new ChatMessage { Id = 1, Role = ChatRole.System, Content = "compacted" }]);

        var loaded = store.LoadHistory("agent1");
        Assert.Single(loaded);
        Assert.Equal("compacted", loaded[0].Content);
    }

    [Fact]
    public void SaveUpload_WritesBytes_ReturnsDataRootRelativePath()
    {
        // MULTIMODAL (волна 2): байты на диск, путь — data-root-относительный
        // (portable history.jsonl + resolver клиента), НЕ абсолютный.
        var store = CreateStore();
        var bytes = new byte[] { 1, 2, 3, 4, 5 };

        var relative = store.SaveUpload("agent1", "photo.png", bytes);

        Assert.False(Path.IsPathRooted(relative));
        Assert.StartsWith(Path.Combine("agents", "agent1", "uploads"), relative);

        var full = Path.Combine(_root, relative);
        Assert.True(File.Exists(full));
        Assert.Equal(bytes, File.ReadAllBytes(full));
    }

    [Fact]
    public void SaveUpload_SanitizesFileName_NoTraversal()
    {
        // Враждебное имя с путями — берётся только file name, вне uploads/ не
        // выходим.
        var store = CreateStore();

        var relative = store.SaveUpload("agent1", "../../evil.png", new byte[] { 9 });

        Assert.DoesNotContain("..", relative);
        Assert.StartsWith(Path.Combine("agents", "agent1", "uploads"), relative);
        Assert.True(File.Exists(Path.Combine(_root, relative)));
    }

    [Fact]
    public void LoadHistory_CorruptLine_ReportsButSkips()
    {
        // Культура D-2 для JSONL: битая строка пропускается (журнал цела),
        // но НЕ молча — хук CorruptLine получает предупреждение.
        var store = CreateStore();
        store.SaveHistory("agent1",
            [new ChatMessage { Id = 1, Role = ChatRole.User, Content = "ok" }]);

        // Дописываем битую строку в history.jsonl.
        var historyPath = Path.Combine(_root, "agents", "agent1", "history.jsonl");
        File.AppendAllText(historyPath, "{битый json\n");

        var warnings = new List<string>();
        store.CorruptLine = warnings.Add;

        var loaded = store.LoadHistory("agent1");

        Assert.Single(loaded); // битая строка пропущена, валидная цела
        Assert.Single(warnings);
        Assert.Contains("history.jsonl", warnings[0]);
    }

    [Fact]
    public void LoadHistory_CorruptLine_DeduplicatesWarnings()
    {
        // Повторные чтения не спамят лог (дедупликация как у JsonFileStore).
        var store = CreateStore();
        store.SaveHistory("agent1", []);
        var historyPath = Path.Combine(_root, "agents", "agent1", "history.jsonl");
        File.AppendAllText(historyPath, "{битый json\n");

        var warnings = new List<string>();
        store.CorruptLine = warnings.Add;

        store.LoadHistory("agent1");
        store.LoadHistory("agent1");

        Assert.Single(warnings);
    }

    [Fact]
    public void ClosedStore_SaveUploadAndAttachment_ThrowWithoutResurrecting()
    {
        // Удаление проекта глушит персист (ClosePersistence). SaveUpload и
        // SaveAttachment пишут МИМО JsonFileStore (CreateDirectory+WriteAllBytes /
        // WriteText) — после закрытия они обязаны бросать, а не восставивать
        // удалённый каталог проекта («зомби-каталог», тот же класс, что глушит
        // ClosePersistence для history/inbox/state).
        var jsonStore = new JsonFileStore(_root);
        var store = new FileAgentStore(jsonStore);
        store.SaveUpload("agent1", "pic.png", [1, 2, 3]); // uploads/ создан

        jsonStore.Close();
        Assert.True(store.IsClosed); // делегирование закрытия стора

        // «Каталог проекта удалён» — между Close и удалением каталогов.
        Directory.Delete(Path.Combine(_root, "agents", "agent1"), true);

        Assert.Throws<IOException>(() => store.SaveUpload("agent1", "pic.png", [1, 2, 3]));
        Assert.Throws<IOException>(() => store.SaveAttachment("agent1", "содержимое"));

        Assert.False(Directory.Exists(Path.Combine(_root, "agents", "agent1")));
    }

    [Fact]
    public void LoadTurns_StringVersion_ReturnsEmpty_NotThrow()
    {
        // Аудит 2026-12-23 #5: нечисловой Version бросал InvalidOperationException
        // из GetInt32() — TurnJournal.Restore застревал с _restorePending
        // навсегда, и SaveTurns не вызывался. Нечитаемый файл → пустой список.
        var store = CreateStore();
        var dir = Path.Combine(_root, "agents", "agent1");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "turns.json"), """{"Version":"1","Turns":[]}""");

        Assert.Empty(store.LoadTurns("agent1"));
    }

    [Fact]
    public void LoadTurns_LegacyArray_StillReads()
    {
        // Ранние снимки (массив без Version) читаются как раньше — фикс
        // не должен ломать легаси-путь.
        var store = CreateStore();
        var dir = Path.Combine(_root, "agents", "agent1");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "turns.json"), "[]");

        Assert.Empty(store.LoadTurns("agent1"));
    }

    [Theory]
    [InlineData("""{"Version":1}""")]               // нет Turns → KeyNotFoundException
    [InlineData("42")]                              // скалярный корень → JsonException
    [InlineData("""{"Version":1,"Turns":"nope"}""")] // Turns не массив
    [InlineData("[1,2,3]")]                         // битые элементы массива
    public void LoadTurns_StructurallyCorrupt_ReturnsEmpty_NotThrow(string json)
    {
        // Аудит 2026-12-23 (раунд 2) #2: структурно битый turns.json (валидный
        // JSON, чужая форма) — LoadTurns бросал, и TurnJournal.Restore застревал
        // с _restorePending навсегда (SaveTurns не вызывался бы никогда).
        // Нечитаемый файл → пустой список (как при отсутствии файла).
        var store = CreateStore();
        var dir = Path.Combine(_root, "agents", "agent1");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "turns.json"), json);

        Assert.Empty(store.LoadTurns("agent1"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }
}