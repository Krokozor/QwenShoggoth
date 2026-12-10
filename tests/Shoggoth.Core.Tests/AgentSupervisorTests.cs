using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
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
    public async Task RunTurn_ReportDone_MovesTaskToReview()
    {
        var card = _kanban.Create("Тестовая задача");
        var id = _supervisor.Spawn("worker", "Worker-1", taskId: card.Id);
        _llm.EnqueueToolCall(TerminalTools.ReportDone, "{\"result\":\"готово\"}");

        var outcome = await _supervisor.RunTurnAsync(id);

        Assert.Equal(TerminalTools.ReportDone, outcome.TerminalTool);
        Assert.Equal(TaskStatus.Review, _kanban.Find(card.Id)!.Status);
        Assert.Equal("готово", _supervisor.GetSession(id).LastReport);
    }

    [Fact]
    public async Task RunTurn_ReportDone_UnassignedCard_AssignsReportingAgent()
    {
        // D-19 (волна 4): report_done по карточке без исполнителя — отчитавшийся
        // агент становится фактическим исполнителем, иначе последующий approve
        // упал бы с «нет исполнителя — мерджить нечего».
        var card = _kanban.Create("Задача");
        var id = _supervisor.Spawn("worker", "Worker-1", taskId: card.Id);
        Assert.Null(_kanban.Find(card.Id)!.Assignee); // Spawn не назначает — карточка без исполнителя
        _llm.EnqueueToolCall(TerminalTools.ReportDone, "{\"result\":\"готово\"}");

        var outcome = await _supervisor.RunTurnAsync(id);

        Assert.Equal(TerminalTools.ReportDone, outcome.TerminalTool);
        Assert.Equal(id, _kanban.Find(card.Id)!.Assignee);
        Assert.Equal(TaskStatus.Review, _kanban.Find(card.Id)!.Status);
    }

    [Fact]
    public async Task RunTurn_AskDirector_RoutesToDirectorInbox()
    {
        var directorId = _supervisor.Spawn("director", "Dir");
        var workerId = _supervisor.Spawn("worker", "Worker-1");
        _llm.EnqueueToolCall(TerminalTools.AskDirector, "{\"question\":\"Что делать с X?\"}");

        var outcome = await _supervisor.RunTurnAsync(workerId);

        Assert.Equal(TerminalTools.AskDirector, outcome.TerminalTool);
        var director = _supervisor.GetSession(directorId);
        Assert.Single(director.Inbox);
        Assert.Contains("Что делать с X?", director.Inbox.Peek().Text);
    }

    [Fact]
    public async Task RunTurn_AskDirector_NoDirector_HumanAttention()
    {
        string? attention = null;
        _supervisor.OnHumanAttention += question => attention = question;
        var workerId = _supervisor.Spawn("worker", "Worker-1");
        _llm.EnqueueToolCall(TerminalTools.AskDirector, "{\"question\":\"Помогите\"}");

        await _supervisor.RunTurnAsync(workerId);

        Assert.Equal("Помогите", attention);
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

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }
}