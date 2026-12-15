using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Browser;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Events;
using Shoggoth.Core.Git;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Review;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Git;
using Shoggoth.Infrastructure.Storage;
using Xunit;
using TaskStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Core.Tests;

public class AgentSupervisorTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_sup_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly JsonFileStore _store;
    private readonly FileEventLog _events;
    private readonly KanbanService _kanban;
    private readonly InMemoryToolRegistry _tools = new();
    private readonly ScriptedLlmClient _llm = new();
    private readonly AgentSupervisor _supervisor;

    public AgentSupervisorTests()
    {
        _store = new JsonFileStore(_root);
        _events = new FileEventLog(_store);
        _kanban = new KanbanService(new JsonTaskBoard(_store), _events);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => _llm);
        _supervisor = new AgentSupervisor(_tools, _events, _kanban, slots);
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

    [Fact]
    public void Spawn_CreatesSessionWithSystemMessage()
    {
        var id = _supervisor.Spawn("worker", "Worker-1");

        var session = _supervisor.GetSession(id);
        Assert.Equal(AgentState.Idle, session.Agent.State);
        var system = Assert.Single(session.Conversation);
        Assert.Equal(ChatRole.System, system.Role);
        Assert.Contains("исполнитель", system.Content);
    }

    [Fact]
    public void Spawn_DirectorProfile_SetsDirectorId()
    {
        var id = _supervisor.Spawn("director", "Dir");
        Assert.Equal(id, _supervisor.DirectorId);
    }

    [Fact]
    public async Task Kill_RemovesSession()
    {
        var id = _supervisor.Spawn("worker", "Worker-1");

        Assert.True(await _supervisor.Kill(id));
        Assert.False(await _supervisor.Kill(id));
        Assert.DoesNotContain(_supervisor.Sessions, s => s.Agent.Id == id);
    }

    [Fact]
    public async Task RunTurn_TextAnswer_CompletesIdle()
    {
        var id = _supervisor.Spawn("worker", "Worker-1");
        _llm.EnqueueText("Всё сделано");

        var outcome = await _supervisor.RunTurnAsync(id);

        Assert.False(outcome.Busy);
        Assert.Null(outcome.Error);
        Assert.Equal("Всё сделано", outcome.FinalText);
        Assert.Equal(AgentState.Idle, _supervisor.GetSession(id).Agent.State);
    }

    [Fact]
    public async Task ContinueTurn_RunsOnCurrentConversation_WithoutUserMessage()
    {
        // Волна 2 (QP-паттерн ▶ Continue): ход по текущему разговору без
        // новых user-сообщений — модель продолжает с места остановки.
        var id = _supervisor.Spawn("worker", "Worker-1");
        _llm.EnqueueText("Первый ход");
        await _supervisor.RunTurnAsync(id);

        var before = _supervisor.GetSession(id).ConversationSnapshot();
        Assert.Equal(ChatRole.Assistant, before[^1].Role);

        _llm.EnqueueText("Продолжение");
        var outcome = await _supervisor.ContinueTurnAsync(id);

        Assert.False(outcome.Busy);
        Assert.Null(outcome.Error);
        Assert.Equal("Продолжение", outcome.FinalText);

        var after = _supervisor.GetSession(id).ConversationSnapshot();
        Assert.Equal(before.Count + 1, after.Count); // только assistant, user-сообщения нет
        Assert.Equal(ChatRole.Assistant, after[^1].Role);
        Assert.Equal("Продолжение", after[^1].Content);
    }

    [Fact]
    public async Task ContinueTurn_EmptyInbox_DoesNotStallWakeCycle()
    {
        // Continue при пустом inbox не должен зависать: RunTurnAsync
        // отрабатывает ход и возвращает управление (гвард «один ход»).
        var id = _supervisor.Spawn("worker", "Worker-1");
        _llm.EnqueueText("ok");

        var outcome = await _supervisor.ContinueTurnAsync(id);

        Assert.False(outcome.Busy);
        Assert.Null(outcome.Error);
        Assert.Equal(AgentState.Idle, _supervisor.GetSession(id).Agent.State);
    }

    [Fact]
    public async Task MidTurn_Send_WaitsForNextTurn()
    {
        // DIRECTOR_PROTOCOL волна 1: сообщение, пришедшее во время хода, НЕ
        // вливается в текущий ход — ждёт в inbox следующего хода (DrainInbox на
        // входе хода). Mid-turn инъекция убрана.
        var id = _supervisor.Spawn("worker", "Worker-1");
        var probe = new MidTurnProbeTool(
            () => _supervisor.Send(id, "mid-turn сообщение", "human", wake: false));
        _tools.Register(probe);
        _llm.EnqueueToolCall("probe", "{}");
        _llm.EnqueueText("Финал первого хода.");

        var outcome1 = await _supervisor.RunTurnAsync(id);
        Assert.Null(outcome1.Error);

        // Первый ход НЕ увидел mid-turn сообщение: system, assistant(tool),
        // tool(ok), assistant(финал) — user-сообщения между ними нет.
        var conv1 = _supervisor.GetSession(id).ConversationSnapshot();
        Assert.Equal(4, conv1.Count);
        Assert.DoesNotContain(conv1, m => m.Content.Contains("mid-turn"));

        // Второй ход: DrainInbox слил сообщение, дождавшееся в inbox.
        _llm.EnqueueText("Второй ход.");
        var outcome2 = await _supervisor.RunTurnAsync(id);
        Assert.Null(outcome2.Error);

        var conv2 = _supervisor.GetSession(id).ConversationSnapshot();
        Assert.Contains(conv2,
            m => m.Role == ChatRole.User && m.Content.Contains("mid-turn сообщение"));
    }

    // ── USER_ATTENTION: финальный отчёт только без АКТИВНЫХ потомков ────────
    // Сигнал «посмотри на меня» пишется, лишь когда ни один потомок не в ходу
    // (не держит серверный слот и не ждёт его в очереди) — иначе он сможет
    // отчитаться позже, и «финал» ложен. Простой потомок сам не напишет.

    [Fact]
    public async Task Attention_FinalReport_Recorded_WhenNoWorkers()
    {
        _supervisor.Attention = new AttentionService();
        var dir = _supervisor.Spawn("director", "Dir");
        _llm.EnqueueText("Всё готово");

        await _supervisor.RunTurnAsync(dir);

        var item = Assert.Single(_supervisor.Attention!.Items);
        Assert.Equal(dir.Value, item.AgentId);
        Assert.Equal(AttentionSignalKind.FinalReport, item.Kind);
    }

    [Fact]
    public async Task Attention_FinalReport_Recorded_WhenWorkerIdle()
    {
        // Воркер жив, но простоя (ход не идёт, слот не держит) — сам он не
        // отчитается, поэтому финальный отчёт директора настоящий.
        _supervisor.Attention = new AttentionService();
        var dir = _supervisor.Spawn("director", "Dir");
        _supervisor.Spawn("worker", "Worker-1", spawnedBy: dir);
        _llm.EnqueueText("Всё готово");

        await _supervisor.RunTurnAsync(dir);

        Assert.Single(_supervisor.Attention!.Items);
    }

    [Fact]
    public async Task Attention_FinalReport_Skipped_WhileWorkerRunning()
    {
        // Воркер в ходу (занял слот / стоит в очереди на него) — он ещё может
        // отчитаться, поэтому «финал» директора ложен и сигнал не пишется.
        _supervisor.Attention = new AttentionService();
        var dir = _supervisor.Spawn("director", "Dir");
        var worker = _supervisor.Spawn("worker", "Worker-1", spawnedBy: dir);
        var workerSession = _supervisor.GetSession(worker);
        Assert.True(workerSession.TryBeginTurn()); // имитация: воркер в ходу

        try
        {
            _llm.EnqueueText("Промежуточный ответ");
            await _supervisor.RunTurnAsync(dir);
            Assert.Empty(_supervisor.Attention!.Items);
        }
        finally
        {
            workerSession.EndTurn();
        }
    }

    [Fact]
    public async Task Attention_SuppressedDecision_PersistsInEvent_AndRestoreMatchesLive()
    {
        // Issue #51: решение «показывать карточку» хранится в самом событии
        // agent.final_report, поэтому Restore из журнала воспроизводит живой
        // буфер, а не пересчитывает его по текущему состоянию потомков.
        _supervisor.Attention = new AttentionService();
        var dir = _supervisor.Spawn("director", "Dir");
        var worker = _supervisor.Spawn("worker", "Worker-1", spawnedBy: dir);
        var workerSession = _supervisor.GetSession(worker);
        Assert.True(workerSession.TryBeginTurn());

        try
        {
            _llm.EnqueueText("Промежуточный ответ");
            await _supervisor.RunTurnAsync(dir);
            Assert.Empty(_supervisor.Attention!.Items);
        }
        finally
        {
            workerSession.EndTurn();
        }

        // Воркер теперь простоя: наивный Restore показал бы карточку,
        // сохранённое решение — нет.
        var restored = new AttentionService();
        restored.Restore(_events);
        Assert.Empty(restored.Items);

        // Настоящий финальный отчёт восстанавливается как обычно.
        _llm.EnqueueText("Всё готово");
        await _supervisor.RunTurnAsync(dir);
        restored = new AttentionService();
        restored.Restore(_events);
        Assert.Single(restored.Items);
        Assert.Equal(dir.Value, restored.Items[0].AgentId);
    }

    /// <summary>Тулз-зонд: выполняет действие во время исполнения тулза (ход идёт).</summary>
    private sealed class MidTurnProbeTool : ITool
    {
        private readonly Action _onExecute;

        public MidTurnProbeTool(Action onExecute) => _onExecute = onExecute;

        public ToolDefinition Definition { get; } = new()
        {
            Name = "probe",
            Description = "Зонд mid-turn сценария",
        };

        public Task<string> ExecuteAsync(
            string argumentsJson,
            ToolContext context,
            CancellationToken cancellationToken = default)
        {
            _onExecute();
            return Task.FromResult("ok");
        }
    }

    [Fact]
    public async Task RunTurn_EndpointModel_ReachesLlmRequest()
    {
        // D-10 (волна 4): имя модели выбранного endpoint'а должно доходить
        // до LlmRequest (и далее — в тело запроса к серверу).
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "ep", BaseUrl = "http://test/v1", Model = "qwen-35b" }],
            _ => _llm);
        var supervisor = new AgentSupervisor(_tools, _events, _kanban, slots);
        supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
        var id = supervisor.Spawn("worker", "Worker-1");
        _llm.EnqueueText("ok");

        await supervisor.RunTurnAsync(id);

        Assert.Equal("qwen-35b", _llm.Requests[^1].Model);
    }

    [Fact]
    public async Task RunTurn_EmptyEndpointModel_NotSent()
    {
        // Пустая модель (одномодельный сервер) — в запросе модели нет.
        var id = _supervisor.Spawn("worker", "Worker-1"); // фикстурный endpoint без Model
        _llm.EnqueueText("ok");

        await _supervisor.RunTurnAsync(id);

        Assert.Null(_llm.Requests[^1].Model);
    }

    [Fact]
    public async Task CleanText_Worker_RoutesToSpawnerInbox()
    {
        // DIRECTOR_PROTOCOL волна 1: чистовой текст = отчёт спавнеру (директору).
        var directorId = _supervisor.Spawn("director", "Dir");
        var workerId = _supervisor.Spawn("worker", "Worker-1", spawnedBy: directorId);
        _llm.EnqueueText("Задача выполнена.");

        var outcome = await _supervisor.RunTurnAsync(workerId);

        Assert.Null(outcome.Error);
        Assert.Equal("Задача выполнена.", _supervisor.GetSession(workerId).LastReport);
        var director = _supervisor.GetSession(directorId);
        Assert.Single(director.Inbox);
        Assert.Contains("Задача выполнена.", director.Inbox.Peek().Text);
    }

    [Fact]
    public async Task TurnFailure_NotifiesSpawner_Inbox()
    {
        // FAILURE_NOTIFICATION: ход упал — ошибка не глотается молча, спавнер
        // получает структурированную сводку в inbox (иначе мёртвый воркер
        // вешает канбан: отчёта нет, wake нет).
        var directorId = _supervisor.Spawn("director", "Dir");
        var workerId = _supervisor.Spawn("worker", "Worker-1", spawnedBy: directorId);

        // Пустая очередь скриптов → StreamAsync бросает → ход падает с ошибкой.
        var outcome = await _supervisor.RunTurnAsync(workerId);

        Assert.NotNull(outcome.Error);
        Assert.NotNull(_supervisor.GetSession(workerId).LastError);

        var message = Assert.Single(_supervisor.GetSession(directorId).Inbox);
        Assert.Equal("runtime", message.From);
        Assert.Contains("Worker-1", message.Text);
        Assert.Contains("ошибкой", message.Text);
    }

    [Fact]
    public async Task TurnFailure_DelegateSuppressed_NoSpawnerPush()
    {
        // delegate_task (suppressFinalTextRouting): ошибка уже вернулась
        // директору результатом тула — двойной пуш в inbox не нужен.
        var directorId = _supervisor.Spawn("director", "Dir");
        var workerId = _supervisor.Spawn("worker", "Worker-1", spawnedBy: directorId);

        var outcome = await _supervisor.RunTurnAsync(
            workerId, suppressFinalTextRouting: true);

        Assert.NotNull(outcome.Error);
        Assert.Empty(_supervisor.GetSession(directorId).Inbox);
    }

    [Fact]
    public async Task TurnFailure_NoSpawner_StaysSilent()
    {
        // Спавнера нет (директор на бутстрапе) — уведомление некуда, бейдж
        // виден человеку; ход при этом падает штатно.
        var directorId = _supervisor.Spawn("director", "Dir");

        var outcome = await _supervisor.RunTurnAsync(directorId);

        Assert.NotNull(outcome.Error);
        Assert.Empty(_supervisor.GetSession(directorId).Inbox);
    }

    [Fact]
    public async Task CleanText_WorkerReport_AppendsSubordinateStatus()
    {
        // Статус подчинённых прилипает к концу отчёта, уходящего директору:
        // он видит состояние всей команды, не вызывая list_agents.
        var directorId = _supervisor.Spawn("director", "Dir");
        var workerId = _supervisor.Spawn("worker", "Worker-1", spawnedBy: directorId);
        _supervisor.Spawn("worker", "Worker-2", spawnedBy: directorId);
        _llm.EnqueueText("Задача выполнена.");

        await _supervisor.RunTurnAsync(workerId);

        var report = Assert.Single(_supervisor.GetSession(directorId).Inbox).Text;
        Assert.Contains("Задача выполнена.", report);          // сам отчёт
        Assert.Contains("[Статус подчинённых", report);        // блок статуса в конце
        Assert.Contains("Worker-1", report);                   // репортёр
        Assert.Contains("Worker-2", report);                   // второй подчинённый
        Assert.DoesNotContain("[Канбан]", report);
    }

    [Fact]
    public async Task WorkerReport_AfterReviewRejection_SnapshotsTaskAtSendTime()
    {
        var director = _supervisor.Spawn("director", "Dir");
        var worker = _supervisor.Spawn("worker", "Worker", spawnedBy: director);
        var task = _kanban.Create("Форма профиля");
        await _supervisor.AssignTask(worker, task.Id, notify: false);
        var reviewCard = _kanban.Move(task.Id, TaskStatus.Review, "director")!;
        var git = new GitService();
        var review = new ReviewService(_kanban, new GitWorkspace(git, [], _root), git, _supervisor, _events);
        var returned = await review.ReviewAsync(task.Id, ReviewVerdict.Reject, "Исправить копирование", "human");
        Assert.True(returned.Success, returned.Message);

        _llm.EnqueueText("Исправил копирование.");
        var outcome = await _supervisor.RunTurnAsync(worker);

        Assert.Null(outcome.Error);
        var current = _kanban.Find(task.Id)!;
        Assert.Equal(TaskStatus.InProgress, current.Status);
        Assert.Equal(reviewCard.Revision + 1, current.Revision);
        Assert.Equal("Исправил копирование.", _supervisor.GetSession(worker).LastReport);
        var inbox = _supervisor.GetSession(director).Inbox;
        Assert.EndsWith($"[Канбан] {task.Id} · InProgress · версия {current.Revision}.", Assert.Single(inbox).Text);

        // Пока первый отчёт ждёт в очереди, следующий должен отразить уже новую редакцию.
        var next = _kanban.Move(task.Id, TaskStatus.Review, "director")!;
        _llm.EnqueueText("Дополнение.");
        await _supervisor.RunTurnAsync(worker);
        Assert.Collection(inbox,
            first => Assert.EndsWith($"[Канбан] {task.Id} · InProgress · версия {current.Revision}.", first.Text),
            second => Assert.EndsWith($"[Канбан] {task.Id} · Review · версия {next.Revision}.", second.Text));
    }

    [Fact]
    public async Task WorkerReport_DeletedTask_DeliversTextWithUnknownStatus()
    {
        var director = _supervisor.Spawn("director", "Dir");
        var worker = _supervisor.Spawn("worker", "Worker", spawnedBy: director);
        var task = _kanban.Create("Удаляемая карточка");
        await _supervisor.AssignTask(worker, task.Id, notify: false);
        _kanban.Delete(task.Id, "human");
        _llm.EnqueueText("Закончил.");

        await _supervisor.RunTurnAsync(worker);

        var report = Assert.Single(_supervisor.GetSession(director).Inbox).Text;
        Assert.StartsWith("Закончил.", report);
        Assert.EndsWith($"[Канбан] {task.Id} · карточка не найдена, статус неизвестен.", report);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WorkerReport_AssignmentChanged_ReportsCurrentAssignee(bool reassign)
    {
        var director = _supervisor.Spawn("director", "Dir");
        var original = _supervisor.Spawn("worker", "First", spawnedBy: director);
        var replacement = _supervisor.Spawn("worker", "Second", spawnedBy: director);
        var task = _kanban.Create("Перенос работы");
        await _supervisor.AssignTask(original, task.Id, notify: false);
        var card = _kanban.Assign(task.Id, reassign ? replacement : null, "human")!;
        _llm.EnqueueText("Моя часть готова.");

        await _supervisor.RunTurnAsync(original);

        var report = Assert.Single(_supervisor.GetSession(director).Inbox).Text;
        var assignee = reassign ? replacement.Value : "не назначен";
        Assert.EndsWith($"[Канбан] {task.Id} · Backlog · версия {card.Revision} · исполнитель {assignee}.", report);
    }

    [Fact]
    public async Task CleanText_ManagerReport_StatusCoversWholeSubtree()
    {
        // Статус собирается по всему поддереву SpawnedBy: менеджер доносит
        // директору, а директор видит и менеджера, и воркеров менеджера.
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "manager",
            Name = "Manager",
            SystemPrompt = "Ты — менеджер.",
            Role = AgentRole.Manager,
        });
        var directorId = _supervisor.Spawn("director", "Dir");
        var managerId = _supervisor.Spawn("manager", "Mgr", spawnedBy: directorId);
        _supervisor.Spawn("worker", "Worker-1", spawnedBy: managerId);

        // Автономный ход менеджера (триггер — сообщение от директора): отчёт
        // маршрутизируется спавнеру (директору) со статусом его подчинённых.
        _supervisor.Send(managerId, "Доклад о команде", $"agent:{directorId.Value}");
        _llm.EnqueueText("Команда работает.");

        await _supervisor.RunTurnAsync(managerId);

        var report = Assert.Single(_supervisor.GetSession(directorId).Inbox).Text;
        Assert.Contains("Mgr", report);      // непосредственный подчинённый
        Assert.Contains("Worker-1", report); // подчинённый подчинённого (воркер менеджера)
    }

    [Fact]
    public async Task CleanText_NoSpawner_StaysInChat()
    {
        // Спавнера нет (директор на бутстрапе) — текст остаётся в чате, пуша нет.
        var directorId = _supervisor.Spawn("director", "Dir");
        _llm.EnqueueText("Отчёт человеку.");

        var outcome = await _supervisor.RunTurnAsync(directorId);

        Assert.Null(outcome.Error);
        Assert.Equal("Отчёт человеку.", _supervisor.GetSession(directorId).LastReport);
        Assert.Empty(_supervisor.GetSession(directorId).Inbox);
    }

    [Fact]
    public async Task FinalAnswerToUser_UserTurn_StaysInChat_NoPush()
    {
        // DIRECTOR_PROTOCOL волна 2: тогл «Юзер» + юзер-ход (батч весь human) —
        // финальный текст остаётся в чате, пуша спавнеру нет.
        var directorId = _supervisor.Spawn("director", "Dir");
        var workerId = _supervisor.Spawn("worker", "Worker-1", spawnedBy: directorId);
        Assert.True(_supervisor.SetFinalAnswerToUser(workerId, true));

        _supervisor.Send(workerId, "Привет, ответь мне"); // источник human
        _llm.EnqueueText("Ответ юзеру в чат.");

        await _supervisor.RunTurnAsync(workerId);

        Assert.Equal("Ответ юзеру в чат.", _supervisor.GetSession(workerId).LastReport);
        Assert.Empty(_supervisor.GetSession(directorId).Inbox); // тогл: пуша нет
    }

    [Fact]
    public async Task FinalAnswerToUser_AutonomousTurn_StillPushesToSpawner()
    {
        // DIRECTOR_PROTOCOL волна 2: тогл «Юзер» НЕ влияет на автономный ход
        // (в батче есть не-human источник) — отчёт всё равно уходит спавнеру
        // (тогл не протекает в работу).
        var directorId = _supervisor.Spawn("director", "Dir");
        var workerId = _supervisor.Spawn("worker", "Worker-1", spawnedBy: directorId);
        Assert.True(_supervisor.SetFinalAnswerToUser(workerId, true));

        // Автономный ход: триггер — сообщение от директора (источник agent).
        _supervisor.Send(workerId, "Работай над задачей", $"agent:{directorId.Value}");
        _llm.EnqueueText("Отчёт по задаче.");

        await _supervisor.RunTurnAsync(workerId);

        Assert.Equal("Отчёт по задаче.", _supervisor.GetSession(workerId).LastReport);
        // Тогл проигнорирован: текст запушен спавнеру (директору).
        var director = _supervisor.GetSession(directorId);
        Assert.Contains(director.Inbox, m => m.Text.Contains("Отчёт по задаче."));
    }

    [Fact]
    public async Task Kill_Spawner_ReattachesOrphanToAvailableDirector()
    {
        // Реатач сироты (DIRECTOR_PROTOCOL §3): после убийства спавнера
        // SpawnedBy сироты → доступный директор (ReelectDirector).
        var director1 = _supervisor.Spawn("director", "Dir-1");
        var director2 = _supervisor.Spawn("director", "Dir-2");
        var workerId = _supervisor.Spawn("worker", "Worker-1", spawnedBy: director1);

        await _supervisor.Kill(director1);

        Assert.Equal(director2, _supervisor.GetSession(workerId).Agent.SpawnedBy);
    }

    [Fact]
    public async Task SendMessage_RoutesToTargetInbox()
    {
        var alice = _supervisor.Spawn("worker", "Alice");
        var bob = _supervisor.Spawn("worker", "Bob");
        _llm.EnqueueToolCall(TerminalTools.SendMessage, "{\"to\":\"Bob\",\"text\":\"Привет\"}");

        await _supervisor.RunTurnAsync(alice);

        var bobSession = _supervisor.GetSession(bob);
        Assert.Single(bobSession.Inbox);
        Assert.Equal("Привет", bobSession.Inbox.Peek().Text);
    }

    [Fact]
    public async Task SendMessage_ResolvesAgentActorPrefix()
    {
        // SEND_ADDRESSING: «agent:{id}» — канонный формат актора («[сообщение
        // от agent:{id}]», события, промпты источников): модель естественно
        // передаёт его в to. Инцидент: без снятия префикса адрес не резолвился,
        // сообщение терялось молча (ответ директору не доходил).
        var alice = _supervisor.Spawn("worker", "Alice");
        var bob = _supervisor.Spawn("worker", "Bob");
        _llm.EnqueueToolCall(TerminalTools.SendMessage,
            JsonSerializer.Serialize(new { to = $"agent:{bob.Value}", text = "Привет" }));

        await _supervisor.RunTurnAsync(alice);

        var bobSession = _supervisor.GetSession(bob);
        Assert.Single(bobSession.Inbox);
        Assert.Equal("Привет", bobSession.Inbox.Peek().Text);
        Assert.Contains(_events.Read(), e => e.Type == DomainEventTypes.AgentSentMessage);
    }

    [Fact]
    public async Task SendMessage_UnknownRecipient_JournalsDropAndNotifiesSender()
    {
        // SEND_ADDRESSING: неизвестный получатель — НЕ молчаливый пропуск.
        // Журнал (audit-след дропа) + уведомление отправителю в inbox: тот
        // узнаёт о недоставке и может поправить адрес или ответить чистовым
        // текстом (он маршрутизируется начальству).
        var alice = _supervisor.Spawn("worker", "Alice");
        _llm.EnqueueToolCall(TerminalTools.SendMessage,
            JsonSerializer.Serialize(new { to = "ghost", text = "Привет" }));

        await _supervisor.RunTurnAsync(alice);

        Assert.Contains(_events.Read(),
            e => e.Type == DomainEventTypes.AgentMessageDropped && e.PayloadJson.Contains("ghost"));
        var aliceSession = _supervisor.GetSession(alice);
        Assert.Contains(aliceSession.Inbox, m => m.Text.Contains("send_message не доставлен"));
    }

    [Fact]
    public async Task SendMessage_MissingTextParameter_NotifiesSender()
    {
        // Вызов без text — тоже дроп с журналом и уведомлением (раньше — тишина).
        var alice = _supervisor.Spawn("worker", "Alice");
        var bob = _supervisor.Spawn("worker", "Bob");
        _llm.EnqueueToolCall(TerminalTools.SendMessage, "{\"to\":\"Bob\"}");

        await _supervisor.RunTurnAsync(alice);

        Assert.Empty(_supervisor.GetSession(bob).Inbox);
        Assert.Contains(_events.Read(), e => e.Type == DomainEventTypes.AgentMessageDropped);
        Assert.Contains(_supervisor.GetSession(alice).Inbox,
            m => m.Text.Contains("send_message не доставлен"));
    }

    [Fact]
    public async Task Inbox_DrainedIntoConversationAsUserMessages()
    {
        var id = _supervisor.Spawn("worker", "Worker-1");
        _supervisor.Send(id, "Сделай задачу");
        _llm.EnqueueText("Готово");

        await _supervisor.RunTurnAsync(id);

        var conversation = _supervisor.GetSession(id).Conversation;
        Assert.Contains(conversation,
            m => m.Role == ChatRole.User && m.Content.Contains("Сделай задачу"));
    }

    [Fact]
    public async Task RunTurn_InboxMessageWithAttachments_PropagatesToConversation()
    {
        // MULTIMODAL (волна 2): Send с вложениями → InboxMessage → user-сообщение
        // разговора сохраняет attachments (ссылки path/mime/size, не base64).
        var id = _supervisor.Spawn("worker", "Worker-1");
        _supervisor.Send(id, "смотри", "human", attachments:
        [
            new ChatAttachment { Path = "agents/x/uploads/a.png", Mime = "image/png", SizeBytes = 10 },
        ]);
        _llm.EnqueueText("ок");

        await _supervisor.RunTurnAsync(id);

        var conversation = _supervisor.GetSession(id).Conversation;
        var userMsg = Assert.Single(
            conversation, m => m.Role == ChatRole.User && m.Content.Contains("смотри"));
        Assert.NotNull(userMsg.Attachments);
        Assert.Single(userMsg.Attachments!);
        Assert.Equal("agents/x/uploads/a.png", userMsg.Attachments![0].Path);
        Assert.Equal("image/png", userMsg.Attachments![0].Mime);
    }

    [Fact]
    public async Task Send_MarksWaiting_UntilTurnRuns()
    {
        // Waiting (DESIGN §4.4): сообщение в inbox, ход ещё не стартовал.
        var id = _supervisor.Spawn("worker", "Worker-1");

        _supervisor.Send(id, "Привет");
        Assert.Equal(AgentState.Waiting, _supervisor.GetSession(id).Agent.State);

        _llm.EnqueueText("Готово");
        await _supervisor.RunTurnAsync(id);

        Assert.Equal(AgentState.Idle, _supervisor.GetSession(id).Agent.State);
    }

    [Fact]
    public async Task RunUntilIdle_ProcessesInboxUntilEmpty()
    {
        var id = _supervisor.Spawn("worker", "Worker-1");
        _supervisor.Send(id, "Первое");
        _supervisor.Send(id, "Второе");
        _llm.EnqueueText("Ответ");

        await _supervisor.RunUntilIdleAsync(id);

        Assert.Empty(_supervisor.GetSession(id).Inbox);
        var conversation = _supervisor.GetSession(id).Conversation;
        Assert.Equal(2, conversation.Count(m => m.Role == ChatRole.User));
    }

    // — CHAT_STYLE_EDGES (волна 2/4): видимость отправителя и рёбра-потоки —

    [Fact]
    public async Task RunTurn_InboxMessage_KeepsStructuredFrom()
    {
        // From конвертируется структурно (подпись UI «от {имя}»), текстовый
        // префикс «[сообщение от ...]» остаётся — его видит модель.
        var id = _supervisor.Spawn("worker", "Worker-1");
        _supervisor.Send(id, "hello", "agent:abcdef12", wake: false);
        _llm.EnqueueText("ok");

        await _supervisor.RunTurnAsync(id);

        var conversation = _supervisor.GetSession(id).ConversationSnapshot();
        var user = conversation.First(m => m.Role == ChatRole.User);
        Assert.Equal("agent:abcdef12", user.From);
        Assert.Contains("[сообщение от agent:abcdef12]", user.Content);
    }

    [Fact]
    public async Task RunTurn_AssistantMessage_StampsServerId()
    {
        // Проводка волны 2: ResolveLlm → AgentLoopRequest.ServerId → сообщение.
        var id = _supervisor.Spawn("worker", "Worker-1");
        _llm.EnqueueText("ok");

        await _supervisor.RunTurnAsync(id);

        var conversation = _supervisor.GetSession(id).ConversationSnapshot();
        var assistant = conversation.Single(m => m.Role == ChatRole.Assistant);
        Assert.Equal("test", assistant.ServerId); // id endpoint'а фикстуры
    }

    [Fact]
    public void Send_AgentFrom_RecordsFlowLink()
    {
        // Волна 4: ребро-поток графа — отправитель агент («agent:{id}»).
        var from = _supervisor.Spawn("worker", "From");
        var to = _supervisor.Spawn("worker", "To");

        _supervisor.Send(to, "text", $"agent:{from.Value}");

        var link = Assert.Single(_supervisor.Links.List());
        Assert.Equal(from.Value, link.FromAgentId);
        Assert.Equal(to.Value, link.ToAgentId);
    }

    [Fact]
    public void Send_HumanFrom_NoFlowLink()
    {
        // Человек — не нода графа: ребро не рисуется (бэклог human→агент).
        var id = _supervisor.Spawn("worker", "Worker-1");

        _supervisor.Send(id, "text", "human");

        Assert.Empty(_supervisor.Links.List());
    }

    // ── Глобальный потолок tool-вызовов (tools.json → Настройки → Инструменты) ──

    [Theory]
    [InlineData(50, 50)]   // потолок задан → значение из tools.json
    [InlineData(-1, -1)]   // глобальный -1 → лимит выключен полностью
    public void ResolveMaxToolCalls_GlobalOnly(int globalCap, int expected)
    {
        var limits = new ToolLimitsOptions { MaxToolCallsPerTurn = globalCap };

        Assert.Equal(expected, AgentSupervisor.ResolveMaxToolCalls(limits));
    }

    [Fact]
    public void ResolveMaxToolCalls_NoLimitsOptions_NoCap()
    {
        // Синглтон лимитов не передан (тестовая сборка) — потолка нет
        // (пер-профильных капов больше нет, решение владельца 2026-12-14).
        Assert.Equal(-1, AgentSupervisor.ResolveMaxToolCalls(null));
    }

    // ── Глобальный потолок ходов (settings.json → Настройки → Интерфейс → Рантайм) ──

    [Theory]
    [InlineData(300, 300)]  // потолок задан → значение из settings.json
    [InlineData(-1, -1)]    // глобальный -1 → лимит выключен полностью
    public void ResolveMaxTurns_GlobalOnly(int globalCap, int expected)
    {
        var options = new HostRuntimeOptions { MaxTurns = globalCap };

        Assert.Equal(expected, AgentSupervisor.ResolveMaxTurns(options));
    }

    [Fact]
    public void ResolveMaxTurns_NoHostOptions_Default()
    {
        // Синглтон настроек не передан (тестовая сборка) — дефолтный потолок
        // (пер-профильных капов больше нет, решение владельца 2026-12-14).
        Assert.Equal(300, AgentSupervisor.ResolveMaxTurns(null));
    }

    [Fact]
    public async Task RunTurn_BrowserToolCall_RecordsAgentBrowserFlows()
    {
        // Щупальце «агент↔браузер»: вызов браузерного тулза пишет поток
        // агент→browser (старт, нисходящий импульс) и browser→агент (финиш,
        // восходящий) — по ним workspace.js дёргает комету в обе стороны.
        _tools.Register(new GroupedTestTool()); // полка ToolGroup.Browser
        var id = _supervisor.Spawn("worker", "Worker-1");
        _supervisor.ActivateShelf(id, ToolGroup.Browser);
        _llm.EnqueueToolCall("grouped_tool", "{}");
        _llm.EnqueueText("готово");

        await _supervisor.RunTurnAsync(id);

        var browserId = BrowserNodeIds.For(id.Value);
        var links = _supervisor.Links.List();
        Assert.Contains(links, l => l.FromAgentId == id.Value && l.ToAgentId == browserId);
        Assert.Contains(links, l => l.FromAgentId == browserId && l.ToAgentId == id.Value);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }
}