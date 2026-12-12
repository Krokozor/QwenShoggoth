using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Management;
using Shoggoth.Infrastructure.Storage;
using Xunit;
using TaskStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Core.Tests;

public class ManagementToolsTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_mgmt_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FileAgentStore _agentStore;
    private readonly FileEventLog _events;
    private readonly KanbanService _kanban;
    private readonly InMemoryToolRegistry _registry = new();
    private readonly ScriptedLlmClient _llm = new();
    private readonly AgentSupervisor _supervisor;

    public ManagementToolsTests()
    {
        var store = new JsonFileStore(_root);
        _agentStore = new FileAgentStore(store);
        _events = new FileEventLog(store);
        _kanban = new KanbanService(new JsonTaskBoard(store), _events);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => _llm);
        _supervisor = new AgentSupervisor(_registry, _events, _kanban, slots, _agentStore);
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
        ManagementTools.RegisterAll(
            _registry, _kanban, _supervisor, new PinnedFilesService(), new TaskHistoryService(_events));
    }

    private static ToolContext NewContext() => new() { AgentId = AgentId.New() };

    [Fact]
    public async Task CreateTask_Tool_CreatesCard()
    {
        var tool = new CreateTaskTool(_kanban);
        var result = await tool.ExecuteAsync(
            "{\"title\":\"Починить логин\",\"description\":\"401 на входе\"}", NewContext());

        Assert.Contains("T-1", result);
        var card = Assert.Single(_kanban.List());
        Assert.Equal("Починить логин", card.Title);
        Assert.Equal(TaskStatus.Backlog, card.Status);
    }

    [Fact]
    public async Task CreateTask_Tool_MissingTitle_Error()
    {
        var tool = new CreateTaskTool(_kanban);
        var result = await tool.ExecuteAsync("{}", NewContext());
        Assert.StartsWith("Error", result);
    }

    [Fact]
    public async Task ListTasks_Tool_ShowsCards()
    {
        _kanban.Create("Задача А");
        var tool = new ListTasksTool(_kanban);
        var result = await tool.ExecuteAsync("{}", NewContext());
        Assert.Contains("T-1", result);
        Assert.Contains("Задача А", result);
    }

    [Fact]
    public async Task MoveTask_Tool_MovesCard()
    {
        var card = _kanban.Create("Задача");
        var tool = new MoveTaskTool(_kanban);
        var result = await tool.ExecuteAsync(
            $"{{\"task_id\":\"{card.Id}\",\"status\":\"in_progress\"}}", NewContext());

        Assert.Contains(card.Id, result);
        Assert.Equal(TaskStatus.InProgress, _kanban.Find(card.Id)!.Status);
    }

    [Fact]
    public async Task MoveTask_Tool_WithReason_LandsInCardJournal()
    {
        // CARD_JOURNAL: причина из тулзы доходит до журнала карточки.
        var card = _kanban.Create("Задача");
        var tool = new MoveTaskTool(_kanban);
        await tool.ExecuteAsync(
            $"{{\"task_id\":\"{card.Id}\",\"status\":\"in_progress\",\"reason\":\"взял в работу\"}}",
            NewContext());

        var history = new TaskHistoryService(_events).ForTask(card.Id);
        Assert.Equal("взял в работу", history[0].Reason);
    }

    [Fact]
    public async Task TaskHistory_Tool_ReturnsTimeline()
    {
        var card = _kanban.Create("Задача");
        await new MoveTaskTool(_kanban).ExecuteAsync(
            $"{{\"task_id\":\"{card.Id}\",\"status\":\"review\",\"reason\":\"отчёт готов\"}}",
            NewContext());

        var tool = new TaskHistoryTool(new TaskHistoryService(_events));
        var result = await tool.ExecuteAsync($"{{\"task_id\":\"{card.Id}\"}}", NewContext());

        Assert.Contains("Карточка создана", result);
        Assert.Contains("Бэклог → Ревью", result);
        Assert.Contains("отчёт готов", result);
    }

    [Fact]
    public async Task TaskHistory_Tool_MissingTaskId_Error()
    {
        var tool = new TaskHistoryTool(new TaskHistoryService(_events));
        var result = await tool.ExecuteAsync("{}", NewContext());
        Assert.StartsWith("Error", result);
    }

    [Fact]
    public async Task SpawnAgent_Tool_SpawnsSession()
    {
        var tool = new SpawnAgentTool(_supervisor);
        var result = await tool.ExecuteAsync(
            "{\"profile_id\":\"worker\",\"name\":\"Исполнитель-1\"}", NewContext());

        Assert.Contains("Исполнитель-1", result);
        Assert.Single(_supervisor.Sessions);
    }

    [Fact]
    public async Task SpawnAgent_Tool_UnknownTask_Error()
    {
        // D-19 (волна 4): task_id валидируется по доске — агент с фейковой
        // задачей не спавнится, директор получает честный Error.
        var tool = new SpawnAgentTool(_supervisor);
        var result = await tool.ExecuteAsync(
            "{\"profile_id\":\"worker\",\"task_id\":\"T-999\"}", NewContext());

        Assert.StartsWith("Error", result);
        Assert.Contains("T-999", result);
        Assert.Empty(_supervisor.Sessions);
    }

    [Fact]
    public async Task SpawnAgent_Tool_WithTask_AssignsItFully()
    {
        // D-19: task_id — это полное назначение (assignee на карточке +
        // уведомление в inbox), а не просто CurrentTaskId.
        var card = _kanban.Create("Задача");
        var tool = new SpawnAgentTool(_supervisor);
        var result = await tool.ExecuteAsync(
            $"{{\"profile_id\":\"worker\",\"name\":\"Исполнитель-1\",\"task_id\":\"{card.Id}\"}}",
            NewContext());

        Assert.Contains("назначена", result);
        var spawned = Assert.Single(_supervisor.Sessions);
        Assert.Equal(card.Id, spawned.Agent.CurrentTaskId);
        Assert.Equal(spawned.Agent.Id, _kanban.Find(card.Id)!.Assignee);
        Assert.Contains(spawned.Inbox, m => m.Text.Contains(card.Id));
    }

    [Fact]
    public void Spawn_UnknownTask_Throws()
    {
        // D-19: валидация — единая точка для всех путей спавна (тулза, API, бутстрап).
        Assert.Throws<InvalidOperationException>(() =>
            _supervisor.Spawn("worker", "W", taskId: "T-999"));
    }

    [Fact]
    public async Task SendToAgent_Tool_EnqueuesInbox()
    {
        var id = _supervisor.Spawn("worker", "Worker-1");
        var tool = new SendToAgentTool(_supervisor);
        var result = await tool.ExecuteAsync(
            "{\"agent\":\"Worker-1\",\"text\":\"Привет\"}", NewContext());

        Assert.Contains("отправлено", result);
        Assert.Single(_supervisor.GetSession(id).Inbox);
    }

    [Fact]
    public async Task SendToAgent_WithAttachment_ValidPath_EnqueuesAttachments()
    {
        // MULTIMODAL (волна 3): агент→агент с вложением — путь внутри каталога
        // отправителя, картинка → inbox получателя несёт attachments.
        var senderId = AgentId.New();
        var recipientId = _supervisor.Spawn("worker", "Worker-1");
        var tool = new SendToAgentTool(_supervisor);
        var path = $"agents/{senderId.Value}/uploads/shot.png";

        var result = await tool.ExecuteAsync(
            $"{{\"agent\":\"Worker-1\",\"text\":\"смотри\",\"attachments\":[\"{path}\"]}}",
            new ToolContext { AgentId = senderId });

        Assert.Contains("отправлено", result);
        var msg = Assert.Single(_supervisor.GetSession(recipientId).Inbox);
        Assert.NotNull(msg.Attachments);
        Assert.Single(msg.Attachments!);
        Assert.Equal(path, msg.Attachments![0].Path);
        Assert.Equal("image/png", msg.Attachments![0].Mime);
    }

    [Fact]
    public async Task SendToAgent_WithAttachment_OutsideSenderDir_Error()
    {
        // Песочница: путь чужого агента отвергается, сообщение не уходит.
        var senderId = AgentId.New();
        _supervisor.Spawn("worker", "Worker-1");
        var tool = new SendToAgentTool(_supervisor);

        var result = await tool.ExecuteAsync(
            "{\"agent\":\"Worker-1\",\"text\":\"x\",\"attachments\":[\"agents/other123/uploads/shot.png\"]}",
            new ToolContext { AgentId = senderId });

        Assert.StartsWith("Error", result);
    }

    [Fact]
    public async Task SendToAgent_WithAttachment_NonImage_Error()
    {
        // Whitelist картинок: .txt отвергается.
        var senderId = AgentId.New();
        _supervisor.Spawn("worker", "Worker-1");
        var tool = new SendToAgentTool(_supervisor);

        var result = await tool.ExecuteAsync(
            $"{{\"agent\":\"Worker-1\",\"text\":\"x\",\"attachments\":[\"agents/{senderId.Value}/docs/notes.txt\"]}}",
            new ToolContext { AgentId = senderId });

        Assert.StartsWith("Error", result);
    }

    [Fact]
    public async Task AssignTask_Tool_SetsTaskAndNotifies()
    {
        var card = _kanban.Create("Задача");
        var id = _supervisor.Spawn("worker", "Worker-1");
        var tool = new AssignTaskTool(_kanban, _supervisor);
        var result = await tool.ExecuteAsync(
            $"{{\"task_id\":\"{card.Id}\",\"agent\":\"Worker-1\"}}", NewContext());

        Assert.Contains("назначена", result);
        Assert.Equal(card.Id, _supervisor.GetSession(id).Agent.CurrentTaskId);
        // уведомление агенту — через inbox (и wake)
        Assert.Contains(_supervisor.GetSession(id).Inbox,
            m => m.Text.Contains(card.Id));
    }

    [Fact]
    public async Task AssignTask_Notification_CarriesFullDescriptionAndCriteria()
    {
        // Задание уходит агенту ЦЕЛИКОМ: описание и критерии приёмки — без
        // обрезки (иначе исполнитель стартует без контекста и импровизирует).
        const string description =
            "Реализовать игру по дизайн-доку.\nМногострочное описание с деталями, " +
            "которые нельзя терять при передаче.";
        const string criteria =
            "Игра запускается одной командой; есть README с инструкцией.";
        var card = _kanban.Create(
            "Реализация игры", description: description, acceptanceCriteria: criteria);
        var id = _supervisor.Spawn("worker", "Worker-1");

        await _supervisor.AssignTask(id, card.Id);

        var message = Assert.Single(_supervisor.GetSession(id).Inbox).Text;
        Assert.Contains(card.Id, message);
        Assert.Contains(description, message);
        Assert.Contains(criteria, message);
    }

    [Fact]
    public async Task SpawnAgent_Tool_FirstMessage_DeliveredAsAssignment()
    {
        // первое сообщение = задание: агент получает его в inbox и стартует с ним
        var tool = new SpawnAgentTool(_supervisor);
        var result = await tool.ExecuteAsync(
            """{"profile_id":"worker","name":"Worker-1","first_message":"Реализуй игру Neon Courier в V:\\QwenGames"}""",
            NewContext());

        Assert.Contains("заспавнен", result);
        var session = Assert.Single(
            _supervisor.Sessions, s => s.Agent.Name == "Worker-1");
        var message = Assert.Single(session.Inbox).Text;
        Assert.Contains("Neon Courier", message);
    }

    [Fact]
    public async Task SpawnAgent_Tool_FirstMessage_SuppressesDuplicateAssignmentNotice()
    {
        // если задан first_message, уведомление «Назначена задача…» дублировать нельзя
        var card = _kanban.Create("Реализация игры");
        var tool = new SpawnAgentTool(_supervisor);
        await tool.ExecuteAsync(
            $$"""{"profile_id":"worker","name":"Worker-1","task_id":"{{card.Id}}","first_message":"Делай по first_message"}""",
            NewContext());

        var session = Assert.Single(
            _supervisor.Sessions, s => s.Agent.Name == "Worker-1");
        var message = Assert.Single(session.Inbox).Text; // ровно одно сообщение
        Assert.Equal("Делай по first_message", message);
        Assert.Equal(card.Id, session.Agent.CurrentTaskId); // карточка всё же связана
    }

    [Fact]
    public async Task SpawnAgent_TaskNote_DeliversOneCompleteAssignment()
    {
        var card = _kanban.Create("Экспорт", description: "Данные за май", acceptanceCriteria: "Только ID");
        var tool = new SpawnAgentTool(_supervisor);
        var context = NewContext();

        await tool.ExecuteAsync(
            $$"""{"profile_id":"worker","task_id":"{{card.Id}}","task_note":"Проверь сортировку"}""",
            context);

        var session = Assert.Single(_supervisor.Sessions);
        var message = Assert.Single(session.Inbox);
        Assert.Equal(card.Id, session.Agent.CurrentTaskId);
        Assert.Equal(context.Actor, message.From);
        Assert.Contains("Данные за май", message.Text);
        Assert.Contains("Только ID", message.Text);
        Assert.EndsWith("Проверь сортировку", message.Text);
    }

    [Theory]
    [InlineData("""{"profile_id":"worker","task_note":"Уточнение"}""")]
    [InlineData("""{"profile_id":"worker","task_id":"T-1","first_message":"Замена","task_note":"Уточнение"}""")]
    public async Task SpawnAgent_InvalidNote_DoesNotCreateAgent(string arguments)
    {
        var card = _kanban.Create("Экспорт");
        var result = await new SpawnAgentTool(_supervisor).ExecuteAsync(arguments, NewContext());

        Assert.StartsWith("Error:", result);
        Assert.Empty(_supervisor.Sessions);
        Assert.Null(_kanban.Find(card.Id)!.Assignee);
    }

    [Fact]
    public async Task ListTasks_ById_ReadsCurrentCriteriaWithoutExpandingTheBoard()
    {
        var card = _kanban.Create("Экспорт", description: "Сводка", acceptanceCriteria: "До правки");
        _kanban.Update(card.Id, null, "Новая сводка", null, "Только ID", "human");
        _kanban.Create("Другая задача", description: "Посторонние данные");
        var tool = new ListTasksTool(_kanban);

        var brief = await tool.ExecuteAsync("{}", NewContext());
        var details = await tool.ExecuteAsync($$"""{"task_id":"{{card.Id}}"}""", NewContext());
        var missing = await tool.ExecuteAsync("""{"task_id":"T-999"}""", NewContext());

        Assert.DoesNotContain("Только ID", brief);
        Assert.Contains("Новая сводка", details);
        Assert.Contains("Только ID", details);
        Assert.DoesNotContain("До правки", details);
        Assert.DoesNotContain("Другая задача", details);
        Assert.StartsWith("Error:", missing);
    }

    [Fact]
    public async Task ListAgents_Tool_ShowsSessions()
    {
        _supervisor.Spawn("worker", "Worker-1");
        var tool = new ListAgentsTool(_supervisor);
        var result = await tool.ExecuteAsync("{}", NewContext());
        Assert.Contains("Worker-1", result);
    }

    [Fact]
    public async Task KillAgent_Tool_RemovesSession()
    {
        var id = _supervisor.Spawn("worker", "Worker-1");
        var tool = new KillAgentTool(_supervisor);
        var result = await tool.ExecuteAsync("{\"agent\":\"Worker-1\"}", NewContext());
        Assert.Contains("убит", result);
        Assert.Empty(_supervisor.Sessions);
        Assert.NotNull(_agentStore.LoadState(id.Value)); // история на диске осталась
    }

    [Fact]
    public async Task Registry_BrokenJson_ReturnsError()
    {
        var result = await _registry.ExecuteAsync("create_task", "{broken", NewContext());
        Assert.StartsWith("Error", result);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }
}