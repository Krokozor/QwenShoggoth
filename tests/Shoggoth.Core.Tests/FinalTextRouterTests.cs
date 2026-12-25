using System.Collections.Concurrent;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Events;
using Shoggoth.Core.Runtime;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Characterization-тесты <see cref="FinalTextRouter"/> (CONSOLIDATION, фронт
/// AgentSupervisor): ветки маршрутизации финального текста, включая
/// недостижимые через публичный API супервайзера (мёртвый спавнер, агент —
/// сам себе спавнер). Роутер тестируется изолированно: сессии — в памяти,
/// inbox — настоящий <see cref="AgentInbox"/> поверх того же словаря.
/// </summary>
public class FinalTextRouterTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_router_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly JsonFileStore _store;
    private readonly FileEventLog _events;
    private readonly ConcurrentDictionary<AgentId, AgentSession> _sessions = new();
    private readonly List<AgentId> _woken = [];
    private readonly FinalTextRouter _router;
    private readonly AttentionService _attention = new();

    public FinalTextRouterTests()
    {
        _store = new JsonFileStore(_root);
        _events = new FileEventLog(_store);
        var inbox = new AgentInbox(
            _sessions, new FileAgentStore(_store), _events, new AgentLinkTracker(),
            id => _woken.Add(id), () => { });
        _router = new FinalTextRouter(
            id => _sessions.TryGetValue(id, out var session) ? session : null,
            () => _sessions.Values.ToList(),
            _events, inbox, id => _woken.Add(id),
            new AgentLinkTracker(), () => _attention);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private AgentSession NewSession(
        string name,
        AgentId? spawnedBy = null,
        bool finalAnswerToUser = false)
    {
        var id = AgentId.New();
        var session = new AgentSession
        {
            Agent = new Agent
            {
                Id = id,
                Name = name,
                ProfileId = "worker",
                SpawnedBy = spawnedBy,
            },
            Profile = new AgentProfile { Id = "worker", Name = "Worker", SystemPrompt = "x" },
            FinalAnswerToUser = finalAnswerToUser,
        };
        _sessions[id] = session;
        return session;
    }

    [Fact]
    public void Director_NoSpawner_StaysInChat()
    {
        var director = NewSession("Dir");

        var route = _router.Route(director, "готово", isUserTurn: false);

        Assert.Equal(FinalTextRoute.DirectorChat, route);
        Assert.Equal("готово", director.LastReport);
        Assert.Contains(_events.Read(), e => e.Type == DomainEventTypes.AgentFinalReport);
    }

    [Fact]
    public void Worker_Autonomous_GoesToSpawnerInbox()
    {
        var director = NewSession("Dir");
        var worker = NewSession("W1", spawnedBy: director.Agent.Id);

        var route = _router.Route(worker, "отчёт", isUserTurn: false);

        Assert.Equal(FinalTextRoute.ToSpawner, route);
        var message = Assert.Single(director.Inbox);
        // Статус подчинённых получателя (сам воркер) всегда дописывается.
        Assert.StartsWith("отчёт\n\n[Статус подчинённых — 1 агент:", message.Text);
        Assert.Contains(director.Agent.Id, _woken);
    }

    [Fact]
    public void Worker_UserTurn_FinalAnswerToUser_LiveSpawner_HoldsSlot()
    {
        var director = NewSession("Dir");
        var worker = NewSession("W1", spawnedBy: director.Agent.Id, finalAnswerToUser: true);

        var route = _router.Route(worker, "ответ человеку", isUserTurn: true);

        Assert.Equal(FinalTextRoute.AnsweredHuman, route);
        Assert.Empty(director.Inbox);
    }

    [Fact]
    public void Director_UserTurn_FinalAnswerToUser_NoSpawner_DirectorChat()
    {
        var director = NewSession("Dir", finalAnswerToUser: true);

        Assert.Equal(FinalTextRoute.DirectorChat, _router.Route(director, "x", isUserTurn: true));
    }

    [Fact]
    public void UserTurn_FinalAnswerToUser_DeadSpawner_DirectorChat()
    {
        var worker = NewSession("W1", spawnedBy: AgentId.New(), finalAnswerToUser: true);

        Assert.Equal(FinalTextRoute.DirectorChat, _router.Route(worker, "x", isUserTurn: true));
    }

    [Fact]
    public void AutonomousTurn_FinalAnswerToUserIgnored_GoesToSpawner()
    {
        var director = NewSession("Dir");
        var worker = NewSession("W1", spawnedBy: director.Agent.Id, finalAnswerToUser: true);

        Assert.Equal(FinalTextRoute.ToSpawner, _router.Route(worker, "x", isUserTurn: false));
        Assert.Single(director.Inbox);
    }

    [Fact]
    public void SelfSpawner_DirectorChat()
    {
        var session = NewSession("Dir");
        session.Agent.SpawnedBy = session.Agent.Id;

        Assert.Equal(FinalTextRoute.DirectorChat, _router.Route(session, "x", isUserTurn: false));
    }

    [Fact]
    public void DeadSpawner_DirectorChat()
    {
        var worker = NewSession("W1", spawnedBy: AgentId.New());

        Assert.Equal(FinalTextRoute.DirectorChat, _router.Route(worker, "x", isUserTurn: false));
    }

    [Fact]
    public void ToSpawner_AppendsSubordinateStatusOfRecipient()
    {
        var director = NewSession("Dir");
        var worker = NewSession("W1", spawnedBy: director.Agent.Id);
        NewSession("Child", spawnedBy: worker.Agent.Id);

        _router.Route(worker, "отчёт", isUserTurn: false);

        var message = Assert.Single(director.Inbox);
        Assert.Contains("[Статус подчинённых — 2 агента:", message.Text);
        Assert.Contains("- Child", message.Text);
    }

    [Fact]
    public void Route_SenderLine_UsesCurrentTurnDiagnostic_NotStaleLastError()
    {
        // #136: строка статуса ОТПРАВИТЕЛЯ берёт результат текущего хода
        // (senderDiagnostic), а не устаревший session.LastError — иначе новый
        // успешный отчёт нёс бы ОШИБКУ прошлого хода. Остальные подчинённые
        // сохраняют свои ошибки.
        var director = NewSession("Dir");
        var worker = NewSession("W1", spawnedBy: director.Agent.Id);
        var other = NewSession("W2", spawnedBy: director.Agent.Id);
        worker.LastError = "ошибка прошлого хода"; // устарела (отправитель)
        other.LastError = "ошибка другого";        // должна остаться

        // Текущий ход воркера чистый (ошибки/предупреждений нет) → senderDiagnostic = null.
        _router.Route(worker, "отчёт", isUserTurn: false, senderDiagnostic: null);

        var message = Assert.Single(director.Inbox);
        // Отправитель (W1): свежий отчёт, без устаревшей ОШИБКИ.
        Assert.Contains("отчёт: отчёт", message.Text);
        Assert.DoesNotContain("ошибка прошлого хода", message.Text);
        // Другой подчинённый (W2): его ошибка сохранена.
        Assert.Contains("ошибка другого", message.Text);
    }

    [Fact]
    public void Route_SenderLine_ShowsCurrentTurnDiagnostic_WhenPresent()
    {
        // Предупреждение текущего хода видно в строке отправителя (вместо
        // устаревшего LastError) — результат хода не теряется.
        var director = NewSession("Dir");
        var worker = NewSession("W1", spawnedBy: director.Agent.Id);
        worker.LastError = "старая";

        _router.Route(
            worker, "отчёт", isUserTurn: false,
            senderDiagnostic: "предупреждение текущего хода");

        var message = Assert.Single(director.Inbox);
        Assert.Contains("предупреждение текущего хода", message.Text);
        Assert.DoesNotContain("старая", message.Text);
    }

    [Fact]
    public void Route_SenderLine_MultilineReport_FlattenedToOneLine()
    {
        // Отчёт подчинённого — markdown с переносами. Срез в статус-блоке не
        // должен сохранять переносы: иначе «## Заголовок» рендерится заголовком
        // (обрывая список подчинённых), а «**жирный» — висячим, и сообщение в
        // чате выглядит обрезанным на полуслове.
        var director = NewSession("Dir");
        var worker = NewSession("W1", spawnedBy: director.Agent.Id);

        // Финальный отчёт воркера — markdown с переносами (как реальный отчёт:
        // заголовки, списки, жирный). Route пишет его в LastReport, и статус-блок
        // режет его же — переносы не должны пережить срез.
        _router.Route(
            worker, "**T-11 → review.** Отчёт:\n\n## Сделано\n\n**1. Ядро — порт",
            isUserTurn: false);

        var message = Assert.Single(director.Inbox);
        var statusLine = message.Text
            .Split('\n')
            .First(l => l.Contains("отчёт: **T-11"));
        Assert.Contains("## Сделано", statusLine); // срез схлопнут в одну строку
        Assert.StartsWith("- W1", statusLine);
    }

    [Fact]
    public void AttentionSignal_RecordedWhenNoActiveDescendant()
    {
        var director = NewSession("Dir");
        NewSession("W1", spawnedBy: director.Agent.Id);

        _router.Route(director, "финал", isUserTurn: false);

        var item = Assert.Single(_attention.Items);
        Assert.Equal(AttentionSignalKind.FinalReport, item.Kind);
    }

    [Fact]
    public void AttentionSignal_SuppressedWhileDescendantRunning()
    {
        var director = NewSession("Dir");
        var worker = NewSession("W1", spawnedBy: director.Agent.Id);
        Assert.True(worker.TryBeginTurn());

        _router.Route(director, "промежуточный", isUserTurn: false);

        Assert.Empty(_attention.Items);
    }
}
