using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Compaction;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Ручная компакция из UI («Сжать контекст»): состояние сессии, слои памяти,
/// ротация L1/L2/L3, события CompactionChanged, отказные пути.
/// </summary>
public class AgentCompactionTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_compact_" + Guid.NewGuid().ToString("N")[..8]);

    private readonly ScriptedLlmClient _llm = new();
    private readonly FileAgentStore _agentStore;
    private readonly AgentSupervisor _supervisor;

    public AgentCompactionTests()
    {
        Directory.CreateDirectory(_root);
        var store = new JsonFileStore(_root);
        _agentStore = new FileAgentStore(store);
        var events = new FileEventLog(store);
        var kanban = new KanbanService(new JsonTaskBoard(store), events);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => _llm);
        _supervisor = new AgentSupervisor(
            new InMemoryToolRegistry(), events, kanban, slots, _agentStore,
            new CompactionOptions { MinMessagesToCompact = 4 });
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* best effort */ }
    }

    private AgentId SpawnWorker() => _supervisor.Spawn("worker", "W");

    /// <summary>Набросать n пользовательских сообщений в разговор (минует цикл).</summary>
    private static void AddMessages(AgentSession session, int count)
    {
        for (var i = 0; i < count; i++)
        {
            session.Conversation.Add(new ChatMessage
            {
                Role = ChatRole.User,
                Content = $"сообщение {i}",
            });
        }
    }

    [Fact]
    public async Task CompactNow_LongConversation_Compacts_UpdatesStateAndLayers()
    {
        var id = SpawnWorker();
        var session = _supervisor.GetSession(id);
        AddMessages(session, 5); // system + 5 > MinMessagesToCompact=4

        // История на диске — чтобы компакция сняла бэкап (§16.5).
        _agentStore.SaveHistory(id.Value, session.ConversationSnapshot());

        _llm.EnqueueText("## Сводка\nрешение A");

        var (ok, message) = await _supervisor.CompactNowAsync(id);

        Assert.True(ok, message);
        Assert.NotNull(session.LastCompactedAt);
        Assert.Equal(1, session.CompactionCount);
        Assert.False(session.Compacting);
        Assert.Null(session.CompactionPreview);

        // Разговор заменён: system со слоями + хвост (KeepRatio=0.3 от 5 → 2).
        var conversation = session.ConversationSnapshot();
        Assert.Equal(ChatRole.System, conversation[0].Role);
        Assert.Contains("Слой памяти", conversation[0].Content); // блок слоёв в system
        Assert.True(conversation.Count < 6, $"ожидался сжатый разговор, получено {conversation.Count}");

        // Слои сохранены: L3 — сводка.
        var layers = _agentStore.LoadLayers(id.Value);
        Assert.NotNull(layers);
        Assert.Contains("решение A", layers!.L3);

        // Бэкап истории снят (§16.5: без бэкапа не сжимаем).
        Assert.True(File.Exists(_agentStore.ResolveAgentPath(id.Value, "history.backup.jsonl")));
    }

    [Fact]
    public async Task CompactNow_SecondCompaction_RotatesLayers()
    {
        var id = SpawnWorker();
        var session = _supervisor.GetSession(id);
        AddMessages(session, 5);
        _llm.EnqueueText("Сводка-1");
        Assert.True((await _supervisor.CompactNowAsync(id)).Ok);

        // Ещё сообщений — вторая компакция: L3(сводка-1) → L2, новая сводка → L3.
        AddMessages(session, 5);
        _llm.EnqueueText("Сводка-2");
        Assert.True((await _supervisor.CompactNowAsync(id)).Ok);

        var layers = _agentStore.LoadLayers(id.Value);
        Assert.NotNull(layers);
        Assert.Contains("Сводка-1", layers!.L2);
        Assert.Contains("Сводка-2", layers.L3);
        Assert.Equal(2, session.CompactionCount);
    }

    [Fact]
    public async Task CompactNow_ShortConversation_NothingToCompact()
    {
        var id = SpawnWorker();
        AddMessages(_supervisor.GetSession(id), 1); // меньше MinMessagesToCompact

        var (ok, message) = await _supervisor.CompactNowAsync(id);

        Assert.False(ok);
        Assert.Contains("нечего", message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(_supervisor.GetSession(id).LastCompactedAt);
    }

    [Fact]
    public async Task CompactNow_UnknownAgent_Fails()
    {
        var (ok, message) = await _supervisor.CompactNowAsync(AgentId.New());
        Assert.False(ok);
        Assert.Contains("не найден", message);
    }

    [Fact]
    public async Task CompactNow_RaisesCompactionChanged_StartAndEnd()
    {
        var id = SpawnWorker();
        AddMessages(_supervisor.GetSession(id), 5);
        _llm.EnqueueText("Сводка");

        var raises = 0;
        void OnChanged(AgentId _) => raises++;
        _supervisor.CompactionChanged += OnChanged;
        try
        {
            Assert.True((await _supervisor.CompactNowAsync(id)).Ok);
        }
        finally
        {
            _supervisor.CompactionChanged -= OnChanged;
        }

        // Минимум: старт + конец (превью-порции троттлятся и могут не попасть).
        Assert.True(raises >= 2, $"raises: {raises}");
    }

    [Fact]
    public async Task CompactNow_PreviewStreamsSummary()
    {
        var id = SpawnWorker();
        AddMessages(_supervisor.GetSession(id), 5);
        _llm.EnqueueText("часть-1", "часть-2");

        string? seenPreview = null;
        void OnChanged(AgentId _)
        {
            // Превью читается в момент события (после конца оно очищается).
            var preview = _supervisor.GetSession(id).CompactionPreview;
            if (!string.IsNullOrEmpty(preview))
            {
                seenPreview = preview;
            }
        }

        _supervisor.CompactionChanged += OnChanged;
        try
        {
            Assert.True((await _supervisor.CompactNowAsync(id)).Ok);
        }
        finally
        {
            _supervisor.CompactionChanged -= OnChanged;
        }

        Assert.NotNull(seenPreview);
        Assert.Contains("часть", seenPreview);
    }

    [Fact]
    public async Task CompactAll_LongConversation_OnlySystemRemains()
    {
        // «Сжать весь контекст»: вся история после system уходит в слои,
        // в разговоре остаётся только system с блоком слоёв.
        var id = SpawnWorker();
        var session = _supervisor.GetSession(id);
        AddMessages(session, 5);
        _agentStore.SaveHistory(id.Value, session.ConversationSnapshot());

        _llm.EnqueueText("## Сводка\nвесь разговор");

        var (ok, message) = await _supervisor.CompactAllNowAsync(id);

        Assert.True(ok, message);
        Assert.NotNull(session.LastCompactedAt);
        Assert.Equal(1, session.CompactionCount);
        Assert.False(session.Compacting);

        var conversation = session.ConversationSnapshot();
        Assert.Single(conversation);
        Assert.Equal(ChatRole.System, conversation[0].Role);
        Assert.Contains("весь разговор", conversation[0].Content);

        var layers = _agentStore.LoadLayers(id.Value);
        Assert.NotNull(layers);
        Assert.Contains("весь разговор", layers!.L3);

        // Бэкап истории снят (§16.5: без бэкапа не сжимаем).
        Assert.True(File.Exists(_agentStore.ResolveAgentPath(id.Value, "history.backup.jsonl")));
    }

    [Fact]
    public async Task CompactAll_ShortConversation_StillCompacts()
    {
        // Полный режим явный: MinMessagesToCompact не применяется —
        // сжимается даже разговор короче порога частичной компакции.
        var id = SpawnWorker();
        AddMessages(_supervisor.GetSession(id), 1); // меньше MinMessagesToCompact=4

        _llm.EnqueueText("Сводка");

        var (ok, _) = await _supervisor.CompactAllNowAsync(id);

        Assert.True(ok);
        Assert.Single(_supervisor.GetSession(id).ConversationSnapshot());
    }

    [Fact]
    public async Task CompactAll_UnknownAgent_Fails()
    {
        var (ok, message) = await _supervisor.CompactAllNowAsync(AgentId.New());
        Assert.False(ok);
        Assert.Contains("не найден", message);
    }
}