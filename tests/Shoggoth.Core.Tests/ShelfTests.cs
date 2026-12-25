using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Compaction;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Shelf;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Скелет полок инструментов (TOOL_SHELVES волна 1): членство тулз в группах,
/// реклама/гейт по активным полкам, состояние (state.json), дефолты профиля,
/// тулзы активации. По умолчанию все тулзы Core — механика no-op.
/// </summary>
public class ShelfTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_shelf_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly JsonFileStore _store;
    private readonly FileAgentStore _agentStore;
    private readonly FileEventLog _events;
    private readonly InMemoryToolRegistry _tools = new();
    private readonly ScriptedLlmClient _llm = new();
    private readonly AgentSupervisor _supervisor;

    public ShelfTests()
    {
        _store = new JsonFileStore(_root);
        _agentStore = new FileAgentStore(_store);
        _events = new FileEventLog(_store);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => _llm);
        _supervisor = new AgentSupervisor(
            _tools, _events, slots, _agentStore,
            new CompactionOptions { MinMessagesToCompact = 4 });
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "shelves",
            Name = "Shelves",
            SystemPrompt = "Ты — исполнитель с полками.",
            // Неизвестное имя («garbage») должно быть отброшено нормализацией.
            DefaultShelves = ["browser", "garbage"],
        });

        // Полки тестируем напрямую через менеджер (CONSOLIDATION): flush/find
        // работают над сессией, а не над супервайзером.
        _shelves = new ShelfManager(_supervisor.FindSession, _agentStore, _tools, () => { });
    }

    private readonly ShelfManager _shelves;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    // ── Членство в группе (ToolDefinition.Group / атрибут / схема) ──────────

    [Fact]
    public void ToolSchema_Group_WiredFromAttribute()
    {
        Assert.Equal(ToolGroup.Browser, ToolSchema.From<GroupedTestTool>().Group);
        // По умолчанию Core → null в определении (экономия; null = всегда рекламируется).
        Assert.Null(ToolSchema.From<CoreTestTool>().Group);
    }

    [Fact]
    public void ShelfCatalog_Normalize_FiltersDedupesSorts()
    {
        Assert.Equal(
            ["Browser"],
            ShelfCatalog.Normalize(["browser", "BROWSER", "garbage", "core", null!]));
        Assert.Empty(ShelfCatalog.Normalize(null));
        Assert.Empty(ShelfCatalog.Normalize([]));
    }

    [Fact]
    public void ShelfCatalog_IsAdvertised_CoreAlways_GroupedOnlyWhenActive()
    {
        var core = new ToolDefinition { Name = "core", Description = "" };
        var grouped = new ToolDefinition { Name = "g", Description = "", Group = ToolGroup.Browser };

        Assert.True(ShelfCatalog.IsAdvertised(core, []));
        Assert.False(ShelfCatalog.IsAdvertised(grouped, []));
        Assert.True(ShelfCatalog.IsAdvertised(grouped, ["Browser"]));
        Assert.True(ShelfCatalog.IsAdvertised(grouped, ["browser"])); // регистронезависимо
    }

    // ── Состояние: дефолты профиля, активация/деактивация, персист, реставр ──

    [Fact]
    public void Spawn_InitializesActiveShelves_FromProfileDefaults()
    {
        var id = _supervisor.Spawn("shelves", "Agent");
        Assert.Equal(["Browser"], _supervisor.GetSession(id).ActiveShelves);
    }

    [Fact]
    public void Spawn_WithoutDefaults_EmptyShelves()
    {
        var id = _supervisor.Spawn("worker", "Agent");
        Assert.Empty(_supervisor.GetSession(id).ActiveShelves);
    }

    [Fact]
    public void ActivateDeactivate_StagedSemantics_Persists()
    {
        var id = _supervisor.Spawn("worker", "Agent");

        Assert.Equal(ShelfResult.Activated, _supervisor.ActivateShelf(id, ToolGroup.Browser));
        Assert.Equal(ShelfResult.AlreadyActive, _supervisor.ActivateShelf(id, ToolGroup.Browser));

        // Staged-деактивация: полка остаётся активной, помечается к снятию.
        Assert.Equal(ShelfResult.Deactivated, _supervisor.DeactivateShelf(id, ToolGroup.Browser));
        Assert.Equal(ShelfResult.Deactivated, _supervisor.DeactivateShelf(id, ToolGroup.Browser)); // идемпотентно
        var record = _agentStore.LoadState(id.Value)!;
        Assert.Equal(["Browser"], record.ActiveShelves);
        Assert.Equal(["Browser"], record.PendingShelves);

        // Пере-активация отменяет отложенную деактивацию (QP: Reactivated).
        Assert.Equal(ShelfResult.Reactivated, _supervisor.ActivateShelf(id, ToolGroup.Browser));
        record = _agentStore.LoadState(id.Value)!;
        Assert.Equal(["Browser"], record.ActiveShelves);
        Assert.Empty(record.PendingShelves);

        // Деактивация + flush (компакция/смена сервера/реставр) — полка снята.
        _supervisor.DeactivateShelf(id, ToolGroup.Browser);
        var session = _supervisor.GetSession(id);
        Assert.True(_shelves.FlushPending(session));
        Assert.Empty(session.ActiveShelves);
        Assert.Empty(session.PendingShelves);
    }

    [Fact]
    public void FlushPendingShelves_NoPending_Noop()
    {
        var id = _supervisor.Spawn("worker", "Agent");
        var session = _supervisor.GetSession(id);
        session.ActiveShelves.Add("Browser");

        Assert.False(_shelves.FlushPending(session));
        Assert.Equal(["Browser"], session.ActiveShelves);
    }

    [Fact]
    public void FindUnusedShelves_KeepsUsed_RemovesUnused()
    {
        _tools.Register(new GroupedTestTool()); // Group=Browser
        var id = _supervisor.Spawn("worker", "Agent");
        var session = _supervisor.GetSession(id);
        session.ActiveShelves.Add("Browser");

        // Полка использовалась (tool_call из её тулзы в разговоре) — остаётся.
        session.Conversation.Add(new ChatMessage
        {
            Role = ChatRole.Assistant,
            ToolCalls = [new ToolCall { Id = "1", Name = "grouped_tool" }],
        });
        Assert.False(_shelves.FindUnused(session));
        Assert.Equal(["Browser"], session.ActiveShelves);

        // Вызовов нет — снимается (QP FindUnused: бесплатно, компакция уже
        // пересобирает промпт).
        session.Conversation.Clear();
        Assert.True(_shelves.FindUnused(session));
        Assert.Empty(session.ActiveShelves);
    }

    [Fact]
    public void ActivateShelf_UnknownSession_Null()
    {
        Assert.Null(_supervisor.ActivateShelf(AgentId.New(), ToolGroup.Browser));
        Assert.Null(_supervisor.DeactivateShelf(AgentId.New(), ToolGroup.Browser));
    }

    [Fact]
    public void RestoreSessions_ActiveShelves_Filtered()
    {
        var id = _supervisor.Spawn("worker", "Agent");
        _supervisor.ActivateShelf(id, ToolGroup.Browser);

        // Битое имя в рекорде — как если бы state.json правил человек/будущая версия.
        var record = _agentStore.LoadState(id.Value)!;
        record.ActiveShelves.Add("garbage");
        _agentStore.SaveState(record);

        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => new ScriptedLlmClient());
        var restored = new AgentSupervisor(_tools, _events, slots, _agentStore);
        restored.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
        restored.RestoreSessions();

        Assert.Equal(["Browser"], restored.GetSession(id).ActiveShelves);
    }

    // ── Реклама: сгруппированная тулза видна только с активной полкой ───────

    [Fact]
    public async Task Turn_AdvertisesGroupedTool_OnlyWithActiveShelf()
    {
        _tools.Register(new CoreTestTool());
        _tools.Register(new GroupedTestTool());
        var id = _supervisor.Spawn("worker", "Agent");

        _llm.EnqueueText("ok");
        await _supervisor.RunTurnAsync(id);
        Assert.DoesNotContain(_llm.Requests[^1].Tools, t => t.Name == "grouped_tool");
        Assert.Contains(_llm.Requests[^1].Tools, t => t.Name == "core_tool");

        _supervisor.ActivateShelf(id, ToolGroup.Browser);
        _llm.EnqueueText("ok");
        await _supervisor.RunTurnAsync(id);
        Assert.Contains(_llm.Requests[^1].Tools, t => t.Name == "grouped_tool");
    }

    // ── Гейт исполнения: «рекламируется = разрешено» ────────────────────────

    [Fact]
    public async Task Loop_ShelfGate_DeniesGroupedToolWhenShelfInactive()
    {
        var registry = new InMemoryToolRegistry();
        var grouped = new GroupedTestTool();
        registry.Register(grouped);
        var client = new ScriptedLlmClient();
        client.EnqueueToolCall("grouped_tool", "{}");
        client.EnqueueText("done");
        var conversation = new List<ChatMessage>();

        await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            ToolRegistry = registry,
            Tools = registry.Definitions,
            Context = NewContext(),
            Profile = new AgentProfile { Id = "tester" },
            // ActiveShelves пуст — полка browser неактивна.
        });

        Assert.Equal(0, grouped.Executions);
        Assert.Contains(conversation, m =>
            m.Role == ChatRole.Tool && m.Content.Contains("не активна") && m.Content.Contains("activate_shelf"));
    }

    [Fact]
    public async Task Loop_ShelfGate_AllowsGroupedToolWhenShelfActive()
    {
        var registry = new InMemoryToolRegistry();
        var grouped = new GroupedTestTool();
        registry.Register(grouped);
        var client = new ScriptedLlmClient();
        client.EnqueueToolCall("grouped_tool", "{}");
        client.EnqueueText("done");
        var conversation = new List<ChatMessage>();

        await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            ToolRegistry = registry,
            Tools = registry.Definitions,
            Context = NewContext(),
            Profile = new AgentProfile { Id = "tester" },
            ActiveShelves = ["Browser"],
        });

        Assert.Equal(1, grouped.Executions);
        Assert.Contains(conversation, m => m.Role == ChatRole.Tool && m.Content.Contains("grouped ok"));
    }

    [Fact]
    public async Task Loop_CoreTool_UnaffectedByShelves()
    {
        var registry = new InMemoryToolRegistry();
        var core = new CoreTestTool();
        registry.Register(core);
        var client = new ScriptedLlmClient();
        client.EnqueueToolCall("core_tool", "{}");
        client.EnqueueText("done");

        await CollectAsync(new AgentLoopRequest
        {
            Conversation = [],
            Llm = client,
            ToolRegistry = registry,
            Tools = registry.Definitions,
            Context = NewContext(),
            Profile = new AgentProfile { Id = "tester" },
            // Полки пусты — core-тулза работает как раньше (no-op по умолчанию).
        });

        Assert.Equal(1, core.Executions);
    }

    [Fact]
    public async Task Loop_RefreshPrompt_ActivationTakesEffectImmediately()
    {
        // Mid-turn активация (TOOL_SHELVES §3.6 «активация немедленная»): после
        // переключения полки следующая итерация цикла получает новые тулзы и
        // открытый гейт — модель пользуется тулзой группы В ТОМ ЖЕ ходе, не дожидаясь
        // следующего (иначе промпт «тулзы со следующего хода» ставит работу на паузу).
        var shelves = new List<string>();
        var registry = new InMemoryToolRegistry();
        registry.Register(new ShelfFlipTool(shelves));
        var grouped = new GroupedTestTool();
        registry.Register(grouped);

        var client = new ScriptedLlmClient();
        client.EnqueueToolCall("shelf_flip", "{}");    // итерация 1: активация полки
        client.EnqueueToolCall("grouped_tool", "{}");  // итерация 2: тулза группы
        client.EnqueueText("done");

        IReadOnlyList<ToolDefinition> Advertised() =>
            registry.Definitions.Where(d => ShelfCatalog.IsAdvertised(d, shelves)).ToList();

        await CollectAsync(new AgentLoopRequest
        {
            Conversation = new List<ChatMessage>(),
            Llm = client,
            ToolRegistry = registry,
            Tools = Advertised(),
            Context = NewContext(),
            Profile = new AgentProfile { Id = "tester" },
            ActiveShelves = shelves.ToArray(),
            RefreshPrompt = current => shelves.SequenceEqual(current, StringComparer.OrdinalIgnoreCase)
                ? null
                : new AgentLoopPromptRefresh(Advertised(), null, null, [.. shelves]),
        });

        // Итерация 1: grouped_tool не рекламируется; итерация 2 (после активации) — да.
        Assert.DoesNotContain(client.Requests[0].Tools, t => t.Name == "grouped_tool");
        Assert.Contains(client.Requests[1].Tools, t => t.Name == "grouped_tool");
        // Гейт: тулза группы исполнена — активация подействовала сразу.
        Assert.Equal(1, grouped.Executions);
    }

    // ── Тулзы активации ─────────────────────────────────────────────────────

    [Fact]
    public async Task ActivateShelfTool_ActivatesAndListsGroupTools()
    {
        var registry = new InMemoryToolRegistry();
        registry.Register(new GroupedTestTool());
        var id = _supervisor.Spawn("worker", "Agent");
        var tool = new ActivateShelfTool(_supervisor, registry);

        var result = await tool.ExecuteAsync("""{"group":"browser"}""", NewContext(id));

        Assert.Contains("активирована", result);
        Assert.Contains("grouped_tool", result);
        Assert.Equal(["Browser"], _supervisor.GetSession(id).ActiveShelves);
    }

    [Fact]
    public async Task ActivateShelfTool_UnknownGroup_ErrorWithAvailable()
    {
        var registry = new InMemoryToolRegistry();
        var id = _supervisor.Spawn("worker", "Agent");
        var tool = new ActivateShelfTool(_supervisor, registry);

        var result = await tool.ExecuteAsync("""{"group":"nope"}""", NewContext(id));

        Assert.Contains("неизвестная полка", result);
        Assert.Contains("browser", result); // список доступных
        Assert.Empty(_supervisor.GetSession(id).ActiveShelves);
    }

    [Fact]
    public async Task DeactivateShelfTool_NotActive_Message()
    {
        var registry = new InMemoryToolRegistry();
        var id = _supervisor.Spawn("worker", "Agent");
        var tool = new DeactivateShelfTool(_supervisor, registry);

        var result = await tool.ExecuteAsync("""{"group":"browser"}""", NewContext(id));

        Assert.Contains("не активна", result);
    }

    [Fact]
    public async Task DeactivateShelfTool_StagesRemoval()
    {
        var registry = new InMemoryToolRegistry();
        registry.Register(new GroupedTestTool());
        var id = _supervisor.Spawn("worker", "Agent");
        _supervisor.ActivateShelf(id, ToolGroup.Browser);
        var tool = new DeactivateShelfTool(_supervisor, registry);

        var result = await tool.ExecuteAsync("""{"group":"browser"}""", NewContext(id));

        Assert.Contains("помечена на деактивацию", result);
        Assert.Contains("grouped_tool", result);
        var session = _supervisor.GetSession(id);
        Assert.Equal(["Browser"], session.ActiveShelves);  // ещё активна до flush
        Assert.Equal(["Browser"], session.PendingShelves); // помечена
    }

    [Fact]
    public void RestoreSessions_FlushesPendingShelves()
    {
        var id = _supervisor.Spawn("worker", "Agent");
        _supervisor.ActivateShelf(id, ToolGroup.Browser);
        _supervisor.DeactivateShelf(id, ToolGroup.Browser); // staged

        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => new ScriptedLlmClient());
        var restored = new AgentSupervisor(_tools, _events, slots, _agentStore);
        restored.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
        restored.RestoreSessions();

        // QP: «flush pending при первом запросе после рестарта» — после рестарта
        // кеш холодный, снятие бесплатно.
        var session = restored.GetSession(id);
        Assert.Empty(session.ActiveShelves);
        Assert.Empty(session.PendingShelves);
    }

    [Fact]
    public async Task CompactNow_FlushesStagedDeactivation()
    {
        var id = _supervisor.Spawn("worker", "Agent");
        var session = _supervisor.GetSession(id);
        _supervisor.ActivateShelf(id, ToolGroup.Browser);
        _supervisor.DeactivateShelf(id, ToolGroup.Browser); // staged

        // Разговор длиннее порога — компакция пройдёт (паттерн AgentCompactionTests).
        for (var i = 0; i < 5; i++)
        {
            session.Conversation.Add(new ChatMessage
            {
                Role = ChatRole.User,
                Content = $"сообщение {i}",
            });
        }

        _agentStore.SaveHistory(id.Value, session.ConversationSnapshot());
        _llm.EnqueueText("## Сводка\nрешение A");

        var (ok, _) = await _supervisor.CompactNowAsync(id);

        Assert.True(ok);
        // Компакция = естественная смена промпта: staged-деактивация батчится с ней.
        Assert.Empty(session.ActiveShelves);
        Assert.Empty(session.PendingShelves);
    }

    // ── Хелперы ─────────────────────────────────────────────────────────────

    private static ToolContext NewContext(AgentId? agentId = null) => new()
    {
        AgentId = agentId ?? AgentId.New(),
    };

    private static async Task CollectAsync(AgentLoopRequest request)
    {
        await foreach (var _ in new AgentLoop().RunAsync(request))
        {
            // соберём все события — важны Side-эффекты (разговор, счётчики тулз)
        }
    }
}

/// <summary>Тестовая тулза на полке browser (волна 1: жилец ещё не приехал).</summary>
[Tool("grouped_tool", "Тестовая тулза на полке browser", Group = ToolGroup.Browser)]
public sealed class GroupedTestTool : ITool
{
    public sealed class Args
    {
    }

    public int Executions { get; private set; }

    public ToolDefinition Definition { get; } = ToolSchema.From<GroupedTestTool>();

    public Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        Executions++;
        return Task.FromResult("grouped ok");
    }
}

/// <summary>
/// Тестовая тулза, «активирующая полку browser» (добавляет Browser в общий
/// список) — для теста mid-turn refresh (AgentLoopRequest.RefreshPrompt).
/// </summary>
[Tool("shelf_flip", "Активирует полку browser (тест)")]
public sealed class ShelfFlipTool : ITool
{
    public sealed class Args
    {
    }

    private readonly List<string> _shelves;

    public ShelfFlipTool(List<string> shelves) => _shelves = shelves;

    public ToolDefinition Definition { get; } = ToolSchema.From<ShelfFlipTool>();

    public Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        _shelves.Add("Browser");
        return Task.FromResult("shelf activated");
    }
}

/// <summary>Тестовая core-тулза (группа не задана — рекламируется всегда).</summary>
[Tool("core_tool", "Тестовая core-тулза")]
public sealed class CoreTestTool : ITool
{
    public sealed class Args
    {
    }

    public int Executions { get; private set; }

    public ToolDefinition Definition { get; } = ToolSchema.From<CoreTestTool>();

    public Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        Executions++;
        return Task.FromResult("core ok");
    }
}