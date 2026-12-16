using System.Runtime.CompilerServices;
using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Events;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Горячая смена сервера (CHAT_SLOTS волна 4) + учёт занятости слотов в AUTO:
/// - переключение пиннинга во время хода действует со СЛЕДУЮЩЕГО шага генерации
///   (без ручной остановки/продолжения хода);
/// - старая аренда слота освобождается до стрима на новом сервере; модель и
///   подписи сообщений хода следуют за endpoint'ом;
/// - тёплая аренда не переиспользуется после смены пиннинга (и переиспользуется,
///   если пиннинг не менялся);
/// - AUTO берёт сервер со свободным слотом, а не садится в очередь насыщенного
///   приоритетного сервера (приоритет сохраняется среди endpoint'ов со слотами).
/// </summary>
public class HotServerSwitchTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_hotswitch_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly JsonFileStore _fileStore;
    private readonly FileAgentStore _agentStore;
    private readonly FileEventLog _events;
    private readonly KanbanService _kanban;
    private readonly InMemoryToolRegistry _tools = new();
    private readonly ScriptedLlmClient _llmA = new();
    private readonly ScriptedLlmClient _llmB = new();
    private readonly ScriptedLlmClient _llmC = new();

    public HotServerSwitchTests()
    {
        _fileStore = new JsonFileStore(_root);
        _agentStore = new FileAgentStore(_fileStore);
        _events = new FileEventLog(_fileStore);
        _kanban = new KanbanService(new JsonTaskBoard(_fileStore), _events);
    }

    /// <summary>
    /// Харнесс «a/b/c»: приоритеты 10/5/1, ёмкость по умолчанию (4), короткие
    /// таймауты ожидания слота — тесты не висят при регрессе.
    /// </summary>
    private (AgentSupervisor Supervisor, SlotManager Slots) CreateHarness(
        Func<ServerEndpoint, ILlmClient>? clientFactory = null)
    {
        var slots = new SlotManager(
            [
                new ServerEndpoint { Id = "a", BaseUrl = "http://a/v1", Model = "model-a", Priority = 10 },
                new ServerEndpoint { Id = "b", BaseUrl = "http://b/v1", Model = "model-b", Priority = 5 },
                new ServerEndpoint { Id = "c", BaseUrl = "http://c/v1", Model = "model-c", Priority = 1 },
            ],
            clientFactory ?? (endpoint => endpoint.Id switch
            {
                "a" => _llmA,
                "b" => _llmB,
                _ => _llmC,
            }),
            slotWaitTimeout: TimeSpan.FromSeconds(2));

        var supervisor = new AgentSupervisor(_tools, _events, _kanban, slots, _agentStore);
        supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
        supervisor.RegisterProfile(new AgentProfile
        {
            Id = "director",
            Name = "Director",
            SystemPrompt = "Ты — директор.",
        });
        return (supervisor, slots);
    }

    /// <summary>Харнесс ёмкости: «busy» (приоритет 10, слот 1) и «free» (приоритет 5, слотов 4).</summary>
    private (AgentSupervisor Supervisor, SlotManager Slots, ScriptedLlmClient LlmBusy, ScriptedLlmClient LlmFree)
        CreateCapacityHarness()
    {
        var llmBusy = new ScriptedLlmClient();
        var llmFree = new ScriptedLlmClient();
        var slots = new SlotManager(
            [
                new ServerEndpoint { Id = "busy", BaseUrl = "http://busy/v1", Model = "model-busy", Priority = 10, MaxParallel = 1 },
                new ServerEndpoint { Id = "free", BaseUrl = "http://free/v1", Model = "model-free", Priority = 5, MaxParallel = 4 },
            ],
            endpoint => endpoint.Id == "busy" ? llmBusy : llmFree,
            slotWaitTimeout: TimeSpan.FromSeconds(2));
        var supervisor = new AgentSupervisor(_tools, _events, _kanban, slots, _agentStore);
        supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
        return (supervisor, slots, llmBusy, llmFree);
    }

    private List<DomainEvent> EventsOfType(string type) =>
        _events.Read().Where(e => e.Type == type).ToList();

    // — Горячая смена пиннинга посредине хода —

    [Fact]
    public async Task MidTurn_PinChange_NextStepGoesToNewServer()
    {
        var (supervisor, slots) = CreateHarness();
        var directorId = supervisor.Spawn("director", "Dir");
        var workerId = supervisor.Spawn("worker", "W-1", spawnedBy: directorId, serverPreference: ["a"]);
        _tools.Register(new SwitchPinTool(supervisor, ["b"]));

        _llmA.EnqueueToolCall("switch_pin", "{}"); // шаг 1 на «a»: приоритет уезжает на «b»
        _llmB.EnqueueText("Ответ с B");             // шаг 2 уже должен быть на «b»

        await supervisor.RunTurnAsync(workerId);

        // Генерация ушла на новый сервер без остановки/продолжения хода.
        Assert.Single(_llmA.Requests);
        Assert.Single(_llmB.Requests);
        Assert.Equal("b", supervisor.GetSession(workerId).LastServerId);

        // Модель в запросе следует за endpoint'ом (старая — чужая модель).
        Assert.Equal("model-a", _llmA.Requests[0].Model);
        Assert.Equal("model-b", _llmB.Requests[0].Model);

        // Атрибуция сообщений хода — на новый сервер/модель.
        var lastAssistant = supervisor.GetSession(workerId).ConversationSnapshot()
            .Last(m => m.Role == ChatRole.Assistant);
        Assert.Equal("b", lastAssistant!.ServerId);
        Assert.Equal("model-b", lastAssistant.Model);

        // Слоты по окончании хода свободны (аренда не утекла).
        Assert.Equal(0, slots.GetGate("a")!.Active);
        Assert.Equal(0, slots.GetGate("b")!.Active);
    }

    [Fact]
    public async Task MidTurn_PinChange_OldSlotReleased_BeforeNewStream()
    {
        var stubB = new BlockingStubClient();
        var (supervisor, slots) = CreateHarness(
            endpoint => endpoint.Id == "b" ? stubB : _llmA);
        var directorId = supervisor.Spawn("director", "Dir");
        var workerId = supervisor.Spawn("worker", "W-1", spawnedBy: directorId, serverPreference: ["a"]);
        _tools.Register(new SwitchPinTool(supervisor, ["b"]));
        _llmA.EnqueueToolCall("switch_pin", "{}");

        var turn = supervisor.RunTurnAsync(workerId);
        await stubB.Entered.WaitAsync(TimeSpan.FromSeconds(5));

        // Миграция уже случилась: старая аренда на «a» освобождена, новая на «b»
        // взята (Usage — держатели аренды, §16.2).
        Assert.Equal(0, slots.GetGate("a")!.Active);
        Assert.Equal(1, slots.GetGate("b")!.Active);
        Assert.DoesNotContain(slots.Usage.List(), l => l.ServerId == "a");
        Assert.Contains(slots.Usage.List(), l => l.ServerId == "b");

        stubB.Release();
        await turn;

        Assert.Equal("b", supervisor.GetSession(workerId).LastServerId);
        Assert.Equal(0, slots.GetGate("b")!.Active); // по концу хода освобождён
    }

    [Fact]
    public async Task MidTurn_TargetDown_StaysOnCurrent_NoAutoFallback()
    {
        var (supervisor, slots) = CreateHarness();
        var directorId = supervisor.Spawn("director", "Dir");
        var workerId = supervisor.Spawn("worker", "W-1", spawnedBy: directorId, serverPreference: ["c"]);
        _tools.Register(new SwitchPinTool(supervisor, ["b"]));

        // «b» лёг — цель миграции недоступна. Явный список — ограничение:
        // ход НЕ падает на авто-выбор («a»), а остаётся на текущем сервере.
        for (var i = 0; i < 3; i++)
        {
            slots.ReportFailure("b");
        }

        _llmC.EnqueueToolCall("switch_pin", "{}");
        _llmC.EnqueueText("Ответ с C");
        await supervisor.RunTurnAsync(workerId);

        Assert.Equal("c", supervisor.GetSession(workerId).LastServerId);
        Assert.Empty(_llmA.Requests);
        Assert.Empty(_llmB.Requests);
        Assert.Empty(EventsOfType("slot.fallback"));
    }

    [Fact]
    public async Task MidTurn_ListHeadDown_MigratesToNextInList()
    {
        var (supervisor, slots) = CreateHarness();
        var directorId = supervisor.Spawn("director", "Dir");
        var workerId = supervisor.Spawn("worker", "W-1", spawnedBy: directorId, serverPreference: ["c"]);
        _tools.Register(new SwitchPinTool(supervisor, ["b", "a"]));

        // Голова списка «b» легла — миграция на следующий доступный («a»).
        for (var i = 0; i < 3; i++)
        {
            slots.ReportFailure("b");
        }

        _llmC.EnqueueToolCall("switch_pin", "{}");
        _llmA.EnqueueText("Ответ с A");
        await supervisor.RunTurnAsync(workerId);

        Assert.Equal("a", supervisor.GetSession(workerId).LastServerId);
        Assert.Single(_llmA.Requests);
        Assert.Empty(_llmB.Requests);

        // Видимость зафиксирована: голова была «b», факт — «a».
        var fallbacks = EventsOfType("slot.fallback");
        Assert.Single(fallbacks);
        using var doc = JsonDocument.Parse(fallbacks[0].PayloadJson);
        Assert.Equal("b", doc.RootElement.GetProperty("pinned").GetString());
        Assert.Equal("a", doc.RootElement.GetProperty("actual").GetString());
    }

    // — Тёплая аренда и смена пиннинга —

    [Fact]
    public async Task WarmLease_PinChanged_NotReused()
    {
        var (supervisor, slots) = CreateHarness();
        var directorId = supervisor.Spawn("director", "Dir");
        var workerId = supervisor.Spawn("worker", "W-1", spawnedBy: directorId, serverPreference: ["a"]);
        supervisor.SetFinalAnswerToUser(workerId, true);

        // Ход 1: ответ человеку → тёплая аренда на «a».
        supervisor.Send(workerId, "Вопрос 1");
        _llmA.EnqueueText("Ответ 1");
        await supervisor.RunTurnAsync(workerId);
        Assert.NotNull(supervisor.GetSession(workerId).HeldSlotLease);
        Assert.Equal(1, slots.GetGate("a")!.Active);

        // Горячая смена: приоритеты → «b».
        supervisor.SetServerPreference(workerId, ["b"]);

        // Ход 2: тёплая аренда на «a» НЕ переиспользуется — ход уходит на «b».
        supervisor.Send(workerId, "Вопрос 2");
        _llmB.EnqueueText("Ответ 2");
        await supervisor.RunTurnAsync(workerId);

        Assert.Equal("b", supervisor.GetSession(workerId).LastServerId);
        Assert.Single(_llmB.Requests);
        Assert.Equal(0, slots.GetGate("a")!.Active); // тёплая аренда снята
        Assert.Equal(1, slots.GetGate("b")!.Active); // ответ человеку → тёплая на «b»
    }

    [Fact]
    public async Task WarmLease_PinUnchanged_Reused()
    {
        var (supervisor, slots) = CreateHarness();
        var directorId = supervisor.Spawn("director", "Dir");
        var workerId = supervisor.Spawn("worker", "W-1", spawnedBy: directorId, serverPreference: ["a"]);
        supervisor.SetFinalAnswerToUser(workerId, true);

        supervisor.Send(workerId, "Вопрос 1");
        _llmA.EnqueueText("Ответ 1");
        await supervisor.RunTurnAsync(workerId);

        // Пиннинг не менялся — тёплая аренда переиспользуется: второго слота нет.
        supervisor.Send(workerId, "Вопрос 2");
        _llmA.EnqueueText("Ответ 2");
        await supervisor.RunTurnAsync(workerId);

        Assert.Equal("a", supervisor.GetSession(workerId).LastServerId);
        Assert.Equal(2, _llmA.Requests.Count);
        Assert.Equal(1, slots.GetGate("a")!.Active);
    }

    // — AUTO: учёт занятости слотов —

    [Fact]
    public async Task AutoMode_PreferredSaturated_TakesServerWithFreeSlot()
    {
        var (supervisor, slots, llmBusy, llmFree) = CreateCapacityHarness();

        // Занимаем единственный слот приоритетного «busy».
        await slots.GetGate("busy")!.AcquireAsync(0);

        var id = supervisor.Spawn("worker", "W-1"); // AUTO
        llmFree.EnqueueText("Готово");
        await supervisor.RunTurnAsync(id);

        // AUTO берёт сервер со свободным слотом, а не садится в очередь
        // насыщенного приоритетного сервера.
        Assert.Equal("free", supervisor.GetSession(id).LastServerId);
        Assert.Single(llmFree.Requests);
        Assert.Empty(llmBusy.Requests);

        slots.GetGate("busy")!.Release();
    }

    [Fact]
    public async Task AutoMode_BothFree_PicksHighestPriority()
    {
        var (supervisor, _, llmBusy, _) = CreateCapacityHarness();

        // Свободны оба — приоритет по-прежнему решает («busy», 10 > «free», 5).
        var id = supervisor.Spawn("worker", "W-1");
        llmBusy.EnqueueText("Готово");
        await supervisor.RunTurnAsync(id);

        Assert.Equal("busy", supervisor.GetSession(id).LastServerId);
    }

    // — Вспомогательные —

    /// <summary>Тестовая тулза: переключает приоритеты серверов исполняющего агента посредине хода.</summary>
    private sealed class SwitchPinTool : ITool
    {
        private readonly AgentSupervisor _supervisor;
        private readonly IReadOnlyList<string> _target;

        public SwitchPinTool(AgentSupervisor supervisor, IReadOnlyList<string> target)
        {
            _supervisor = supervisor;
            _target = target;
        }

        public ToolDefinition Definition { get; } = new()
        {
            Name = "switch_pin",
            Description = "Тест: переключить приоритеты серверов чата.",
        };

        public Task<string> ExecuteAsync(
            string argumentsJson,
            ToolContext context,
            CancellationToken cancellationToken = default)
        {
            _supervisor.SetServerPreference(context.AgentId, _target);
            return Task.FromResult("приоритеты переключены");
        }
    }

    /// <summary>Клиент, блокирующий стрим до ручного Release (детерминированные ассерты «во время хода»).</summary>
    private sealed class BlockingStubClient : ILlmClient
    {
        private readonly TaskCompletionSource _entered = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;

        public void Release() => _release.TrySetResult();

        public async IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            _entered.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            yield return new LlmChunk { Kind = LlmChunkKind.ContentDelta, Text = "Ответ с B" };
            yield return new LlmChunk
            {
                Kind = LlmChunkKind.Final,
                FinishReason = "stop",
                Usage = new LlmUsage(0, 0),
            };
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }
}
