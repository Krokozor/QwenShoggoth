using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// SLOT_LIFETIME: аренда слота живёт весь ход (не стрим) и освобождается по интенту
/// финального ответа. Отчёт наверх / директор после ответа человеку / ошибка / отмена
/// → слот свободен; ответ человеку воркеру/менеджеру → слот удерживается (тёплый KV)
/// и переиспользуется следующим ходом. Юнит-тест аренды + интеграция через супервайзер.
/// </summary>
public class SlotLifetimeTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_slotlife_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly JsonFileStore _store;
    private readonly FileEventLog _events;
    private readonly KanbanService _kanban;
    private readonly InMemoryToolRegistry _tools = new();
    private readonly ScriptedLlmClient _llm = new();
    private readonly SlotManager _slots;
    private readonly AgentSupervisor _supervisor;

    public SlotLifetimeTests()
    {
        _store = new JsonFileStore(_root);
        _events = new FileEventLog(_store);
        _kanban = new KanbanService(new JsonTaskBoard(_store), _events);
        _slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1", MaxParallel = 4 }],
            _ => _llm);
        _supervisor = new AgentSupervisor(_tools, _events, _kanban, _slots);
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "director",
            Name = "Director",
            SystemPrompt = "Ты — директор.",
        });
    }

    private int ActiveSlots => _slots.GetGate("test")!.Active;

    // — Юнит: аренда на весь ход —

    [Fact]
    public async Task TurnLease_HoldsSlotAcrossStreams_ReleasedExplicitly()
    {
        // Два стрима на одной аренде: слот берётся один раз и держится между стримами.
        _llm.EnqueueText("первый").EnqueueText("второй");
        var lease = _slots.AcquireTurnLease(null, slotPriority: 0, agentId: "agent-1");

        await DrainAsync(lease.Client);
        Assert.Equal(1, ActiveSlots);          // слот занят
        Assert.True(lease.IsHeld);

        await DrainAsync(lease.Client);
        Assert.Equal(1, ActiveSlots);          // НЕ второй слот — переиспользование

        lease.Release();
        Assert.Equal(0, ActiveSlots);          // явное освобождение
        Assert.False(lease.IsHeld);

        lease.Release();                       // идемпотентно
        Assert.Equal(0, ActiveSlots);
    }

    [Fact]
    public async Task TurnLease_ReleaseWithoutStream_IsNoOp()
    {
        // Аренда взята, но стрима не было (ход не дошёл до генерации) — Release no-op,
        // gate не уходит в минус.
        var lease = _slots.AcquireTurnLease(null, slotPriority: 0, agentId: "agent-1");
        lease.Release();
        Assert.Equal(0, ActiveSlots);
    }

    // — Интеграция: освобождение/удержание по интенту —

    [Fact]
    public async Task Worker_AnsweringHuman_HoldsSlot()
    {
        // Воркер с живым спавнером, тогл «Юзер» + юзер-ход → ответ человеку →
        // слот УДЕРЖАН (тёплый KV для следующего хода человека).
        var directorId = _supervisor.Spawn("director", "Dir");
        var workerId = _supervisor.Spawn("worker", "W-1", spawnedBy: directorId);
        _supervisor.SetFinalAnswerToUser(workerId, true);

        _supervisor.Send(workerId, "Привет, ответь мне"); // human-источник → юзер-ход
        _llm.EnqueueText("Ответ юзеру в чат.");

        await _supervisor.RunTurnAsync(workerId);

        Assert.NotNull(_supervisor.GetSession(workerId).HeldSlotLease);
        Assert.Equal(1, ActiveSlots); // слот всё ещё занят воркером
    }

    [Fact]
    public async Task Worker_ReportToSpawner_ReleasesSlot()
    {
        // Автономный ход (источник — агент) → отчёт уходит спавнеру → слот ОСВОБОЖДЁН.
        var directorId = _supervisor.Spawn("director", "Dir");
        var workerId = _supervisor.Spawn("worker", "W-1", spawnedBy: directorId);

        _supervisor.Send(workerId, "Работай над задачей", $"agent:{directorId.Value}");
        _llm.EnqueueText("Отчёт по задаче.");

        await _supervisor.RunTurnAsync(workerId);

        Assert.Null(_supervisor.GetSession(workerId).HeldSlotLease);
        Assert.Equal(0, ActiveSlots);
    }

    [Fact]
    public async Task Director_AnsweringHuman_ReleasesSlot()
    {
        // Директор без спавнера: отчитываться некому → даже ответ человеку освобождает слот.
        var directorId = _supervisor.Spawn("director", "Dir");
        _llm.EnqueueText("Ответ человеку.");

        await _supervisor.RunTurnAsync(directorId); // пустой inbox → юзер-ход

        Assert.Null(_supervisor.GetSession(directorId).HeldSlotLease);
        Assert.Equal(0, ActiveSlots);
    }

    [Fact]
    public async Task HeldLease_ReusedOnNextTurn_NotDoubleAcquired()
    {
        // Воркер удержал слот (ответ человеку). Второй ход (снова ответ человеку)
        // ПЕРЕИСПОЛЬЗУЕТ аренду — слот не удваивается (иначе утечка capacity).
        var directorId = _supervisor.Spawn("director", "Dir");
        var workerId = _supervisor.Spawn("worker", "W-1", spawnedBy: directorId);
        _supervisor.SetFinalAnswerToUser(workerId, true);

        _supervisor.Send(workerId, "Вопрос 1");
        _llm.EnqueueText("Ответ 1.");
        await _supervisor.RunTurnAsync(workerId);
        Assert.Equal(1, ActiveSlots);

        _supervisor.Send(workerId, "Вопрос 2");
        _llm.EnqueueText("Ответ 2.");
        await _supervisor.RunTurnAsync(workerId);

        Assert.Equal(1, ActiveSlots); // всё ещё одна аренда, не две
        Assert.NotNull(_supervisor.GetSession(workerId).HeldSlotLease);
    }

    [Fact]
    public async Task Kill_ReleasesHeldLease()
    {
        // Убитый агент не должен вечно держать слот.
        var directorId = _supervisor.Spawn("director", "Dir");
        var workerId = _supervisor.Spawn("worker", "W-1", spawnedBy: directorId);
        _supervisor.SetFinalAnswerToUser(workerId, true);

        _supervisor.Send(workerId, "Привет");
        _llm.EnqueueText("Ответ.");
        await _supervisor.RunTurnAsync(workerId);
        Assert.Equal(1, ActiveSlots); // удерживает

        await _supervisor.Kill(workerId);

        Assert.Equal(0, ActiveSlots); // Kill освободил
    }

    [Fact]
    public async Task TurnError_ReleasesSlot()
    {
        // Ход упал с ошибкой (модель вернула пустой ответ MaxEmptyRerolls раз подряд) —
        // слот освобождён, не «завис» за упавшим ходом.
        var directorId = _supervisor.Spawn("director", "Dir");
        var workerId = _supervisor.Spawn("worker", "W-1", spawnedBy: directorId);

        // Пустые ответы → рероллы → AgentErrorEvent (MaxEmptyRerolls по умолчанию = 2:
        // исходный пустой + 2 рерола = 3 пустых ответа, потом ошибка).
        _llm.EnqueueText(string.Empty)
            .EnqueueText(string.Empty)
            .EnqueueText(string.Empty);

        var outcome = await _supervisor.RunTurnAsync(workerId);

        Assert.NotNull(outcome.Error); // ход завершился ошибкой
        Assert.Null(_supervisor.GetSession(workerId).HeldSlotLease);
        Assert.Equal(0, ActiveSlots);
    }

    private static async Task DrainAsync(ILlmClient client)
    {
        await foreach (var _ in client.StreamAsync(new LlmRequest { Messages = [] }))
        {
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }
}