using Shoggoth.Core.Agents;
using Shoggoth.Core.BoardV2;
using Shoggoth.Core.Events;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Management;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>Тулзы канбана V2: английские описания, предупреждения вместо запретов, int-ID.</summary>
public class V2ManagementToolsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "shoggoth_v2tools_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly V2KanbanService _kanban;
    private readonly AgentSupervisor _supervisor;

    public V2ManagementToolsTests()
    {
        var store = new JsonFileStore(Path.Combine(_root, "data"));
        var events = new FileEventLog(store);
        _kanban = new V2KanbanService(new JsonV2CardStore(Path.Combine(_root, "board-v2")));
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => new ScriptedLlmClient());
        _supervisor = new AgentSupervisor(
            new InMemoryToolRegistry(), events,
            slots, new FileAgentStore(store));
        _supervisor.RegisterProfile(new AgentProfile { Id = "worker", Name = "Worker" });
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }

    private static ToolContext Ctx() => new() { AgentId = AgentId.New() };

    /// <summary>#123: контекст директора — set_project_workdir доступен только ему.</summary>
    private static ToolContext CtxDirector() => new()
    {
        AgentId = AgentId.New(),
        Profile = new AgentProfile { Id = "director", Role = AgentRole.Director },
    };

    [Fact]
    public async Task CreateTaskV2_CreatesWithDescriptionOnly()
    {
        var result = await new CreateTaskV2Tool(_kanban).ExecuteAsync(
            "{\"description\":\"Fix login 401\"}", Ctx());

        Assert.Contains("T-1", result);
        var card = _kanban.List().Single();
        Assert.Equal("Fix login 401", _kanban.ReadActiveDescription(card.Id));
    }

    [Fact]
    public async Task CreateTaskV2_EmptyDescription_Error()
    {
        var result = await new CreateTaskV2Tool(_kanban).ExecuteAsync("{}", Ctx());

        Assert.StartsWith("Error", result);
        Assert.Empty(_kanban.List());
    }

    [Fact]
    public async Task ListTasksV2_DetailShowsDescription()
    {
        _kanban.Create("Fix login 401", Actors.Human, "Login");

        var result = await new ListTasksV2Tool(_kanban).ExecuteAsync("{\"task_id\":1}", Ctx());

        Assert.Contains("Fix login 401", result);
        Assert.Contains("backlog", result);
    }

    [Fact]
    public async Task ListTasksV2_DeletedReportsDeletion()
    {
        var card = _kanban.Create("Задача", Actors.Human);
        _kanban.Delete(card.Id, Actors.Human);

        var result = await new ListTasksV2Tool(_kanban).ExecuteAsync("{\"task_id\":1}", Ctx());

        Assert.Contains("deleted", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MoveTaskV2_ToDoneWithoutReview_WarnsButMoves()
    {
        var card = _kanban.Create("Задача", Actors.Human);

        var result = await new MoveTaskV2Tool(_kanban).ExecuteAsync(
            "{\"task_id\":1,\"status\":\"done\",\"reason\":\"done fast\"}", Ctx());

        Assert.Contains("done", result);
        Assert.Contains("⚠", result);
        Assert.Equal(CardStatus.Done, _kanban.Find(card.Id)!.Status);
    }

    [Fact]
    public async Task MoveTaskV2_UnknownStatus_ListsValid()
    {
        _kanban.Create("Задача", Actors.Human);

        var result = await new MoveTaskV2Tool(_kanban).ExecuteAsync(
            "{\"task_id\":1,\"status\":\"waiting\"}", Ctx());

        Assert.StartsWith("Error", result);
        Assert.Contains("cancelled", result);
    }

    [Fact]
    public async Task AssignTaskV2_ByName_ThenUnassign()
    {
        var card = _kanban.Create("Задача", Actors.Human);
        var agentId = _supervisor.Spawn("worker", "Worker-1");

        var assigned = await new AssignTaskV2Tool(_kanban, _supervisor).ExecuteAsync(
            "{\"task_id\":1,\"agent\":\"Worker-1\"}", Ctx());
        Assert.Contains("assigned", assigned);
        Assert.Equal(agentId.Value, _kanban.AssigneeOf(card.Id));

        var unassigned = await new AssignTaskV2Tool(_kanban, _supervisor).ExecuteAsync(
            "{\"task_id\":1}", Ctx());
        Assert.Contains("unassigned", unassigned);
        Assert.Null(_kanban.AssigneeOf(card.Id));
    }

    [Fact]
    public async Task TaskHistoryV2_ShowsMovesWithReasons()
    {
        var card = _kanban.Create("Задача", Actors.Human);
        _kanban.Move(card.Id, CardStatus.InProgress, Actors.Agent("dir1"), "берёмся");

        var result = await new TaskHistoryV2Tool(_kanban).ExecuteAsync("{\"task_id\":1}", Ctx());

        Assert.Contains("InProgress", result);
        Assert.Contains("берёмся", result);
    }

    [Fact]
    public async Task ListTasksV2_IncludeDeleted_ShowsDeletedCardWithoutTitle()
    {
        // Регресс: удалённая карточка без title раньше роняла весь список —
        // ReadActiveDescription требовал живую карточку.
        _kanban.Create("Без названия", Actors.Human);
        _kanban.Delete(1, Actors.Human);

        var result = await new ListTasksV2Tool(_kanban).ExecuteAsync(
            "{\"include_deleted\":true}", Ctx());

        Assert.Contains("T-1", result);
        Assert.Contains("deleted", result);
    }

    [Fact]
    public async Task ListTasksV2_DetailIncludeDeleted_ShowsDeletedCard()
    {
        _kanban.Create("Fix login 401", Actors.Human);
        _kanban.Delete(1, Actors.Human);

        var result = await new ListTasksV2Tool(_kanban).ExecuteAsync(
            "{\"task_id\":1,\"include_deleted\":true}", Ctx());

        Assert.Contains("Fix login 401", result);
        Assert.Contains("Deleted by", result);
    }

    [Fact]
    public async Task TaskHistoryV2_DeletedCard_ShowsJournal()
    {
        // Аудит видит tombstone'ы: журнал удалённой карточки читается.
        _kanban.Create("Задача", Actors.Human);
        _kanban.Delete(1, Actors.Human);

        var result = await new TaskHistoryV2Tool(_kanban).ExecuteAsync("{\"task_id\":1}", Ctx());

        Assert.Contains("Deleted", result);
        Assert.Contains("Created", result);
    }

    [Fact]
    public async Task AssignTaskV2_DoneCard_WarnsButAssigns()
    {
        // Плохие назначения — предупреждение текстом, не блокировка (KANBAN_V2.md §3).
        _kanban.Create("Задача", Actors.Human);
        _kanban.Move(1, CardStatus.Done, Actors.Agent("dir1"));
        var agentId = _supervisor.Spawn("worker", "Worker-1");

        var result = await new AssignTaskV2Tool(_kanban, _supervisor).ExecuteAsync(
            "{\"task_id\":1,\"agent\":\"Worker-1\"}", Ctx());

        Assert.Contains("assigned", result);
        Assert.Contains("⚠", result);
        Assert.Equal(agentId.Value, _kanban.AssigneeOf(1));
    }

    [Fact]
    public async Task AssignTaskV2_LiveCard_NoWarning()
    {
        _kanban.Create("Задача", Actors.Human);
        _supervisor.Spawn("worker", "Worker-1");

        var result = await new AssignTaskV2Tool(_kanban, _supervisor).ExecuteAsync(
            "{\"task_id\":1,\"agent\":\"Worker-1\"}", Ctx());

        Assert.DoesNotContain("⚠", result);
    }

    [Fact]
    public void AllV2Tools_AreRegistered()
    {
        var registry = new InMemoryToolRegistry();
        V2ManagementTools.RegisterAll(registry, _kanban, _supervisor);

        var names = registry.Definitions.Select(d => d.Name).ToList();
        Assert.Contains("create_task", names);
        Assert.Contains("list_tasks", names);
        Assert.Contains("move_task", names);
        Assert.Contains("assign_task", names);
        Assert.Contains("task_history", names);
        Assert.Contains("my_task", names);
        Assert.Contains("task_todo", names);
    }

    private static ToolContext CtxFor(AgentId id) => new() { AgentId = id };

    [Fact]
    public async Task MyTaskV2_ReturnsAssignedCardContract()
    {
        _kanban.Create("Fix login 401", Actors.Human, "Login");
        var agentId = _supervisor.Spawn("worker", "Worker-1");
        _kanban.Assign(1, agentId.Value, Actors.Agent("dir1"));

        var result = await new MyTaskV2Tool(_kanban).ExecuteAsync("{}", CtxFor(agentId));

        Assert.Contains("T-1", result);
        Assert.Contains("Fix login 401", result);
        Assert.Contains("Card id: 1", result);
        Assert.Contains("Card folder:", result);
    }

    [Fact]
    public async Task MyTaskV2_NoCardAssigned()
    {
        var result = await new MyTaskV2Tool(_kanban).ExecuteAsync("{}", Ctx());

        Assert.Contains("No card", result);
    }

    [Fact]
    public async Task MyTaskV2_PartTodo()
    {
        _kanban.Create("Задача", Actors.Human);
        var agentId = _supervisor.Spawn("worker", "Worker-1");
        _kanban.Assign(1, agentId.Value, Actors.Agent("dir1"));
        _kanban.AddTodoItem(1, "Пункт чек-листа", Actors.Human);

        var result = await new MyTaskV2Tool(_kanban).ExecuteAsync("{\"part\":\"todo\"}", CtxFor(agentId));

        Assert.Contains("Пункт чек-листа", result);
        Assert.Contains("t1", result);
    }

    [Fact]
    public async Task MyTaskV2_All_ListsEveryCard()
    {
        _kanban.Create("Первая", Actors.Human);
        _kanban.Create("Вторая", Actors.Human);

        var result = await new MyTaskV2Tool(_kanban).ExecuteAsync("{\"all\":true}", Ctx());

        Assert.Contains("T-1", result);
        Assert.Contains("T-2", result);
    }

    [Fact]
    public async Task TaskTodoV2_AddClose_OnOwnCard()
    {
        _kanban.Create("Задача", Actors.Human);
        var agentId = _supervisor.Spawn("worker", "Worker-1");
        _kanban.Assign(1, agentId.Value, Actors.Agent("dir1"));

        var added = await new TaskTodoV2Tool(_kanban).ExecuteAsync(
            "{\"action\":\"add\",\"text\":\"Пункт\"}", CtxFor(agentId));
        Assert.Contains("t1", added);

        var closed = await new TaskTodoV2Tool(_kanban).ExecuteAsync(
            "{\"action\":\"close\",\"item_id\":\"t1\"}", CtxFor(agentId));
        Assert.Contains("closed", closed);

        Assert.True(_kanban.ListTodo(1)[0].Done);
    }

    [Fact]
    public async Task TaskTodoV2_WithExplicitCardId()
    {
        _kanban.Create("Задача", Actors.Human);

        var result = await new TaskTodoV2Tool(_kanban).ExecuteAsync(
            "{\"action\":\"add\",\"card_id\":1,\"text\":\"Пункт\"}", Ctx());

        Assert.Contains("t1", result);
        Assert.Single(_kanban.ListTodo(1));
    }

    [Fact]
    public async Task AssignTaskV2_SendsContractToAgentInbox()
    {
        // Выдача полного контракта в чат при назначении (решение владельца).
        _kanban.Create("Fix login 401", Actors.Human, "Login");
        var agentId = _supervisor.Spawn("worker", "Worker-1");

        await new AssignTaskV2Tool(_kanban, _supervisor).ExecuteAsync(
            "{\"task_id\":1,\"agent\":\"Worker-1\"}", Ctx());

        var message = _supervisor.GetSession(agentId).Inbox.LastOrDefault();
        Assert.NotNull(message);
        Assert.Contains("T-1", message.Text);
        Assert.Contains("Fix login 401", message.Text);
        Assert.Contains("Card folder:", message.Text);
    }

    // ── set_project_workdir (PROJECTS.md «Рабочая папка») ────────────────────

    [Fact]
    public async Task SetProjectWorkDir_SetsFolder()
    {
        string? capturedPath = null;
        var tool = new SetProjectWorkDirTool((id, path) =>
        {
            capturedPath = path;
            return true;
        });

        var result = await tool.ExecuteAsync("{\"path\":\"V:/Projects/Game\"}", CtxDirector());

        Assert.Contains("Project root folder set to", result);
        Assert.Contains("immediately", result);        // #123: смена действует сразу
        Assert.DoesNotContain("by default", result);   // #123: «дефолтной» папки больше нет — корень единственный
        Assert.Equal("V:/Projects/Game", capturedPath);
    }

    [Fact]
    public async Task SetProjectWorkDir_EmptyClears()
    {
        string? capturedPath = "not-set";
        var tool = new SetProjectWorkDirTool((id, path) =>
        {
            capturedPath = path;
            return true;
        });
        // Папка была задана → очистка реальное изменение (а не no-op «уже
        // очищено»): тулза зовёт реестр и отвечает про следующий относительный вызов.
        var ctx = new ToolContext
        {
            AgentId = AgentId.New(),
            Profile = new AgentProfile { Id = "director", Role = AgentRole.Director },
            WorkDir = "V:/Projects/Game",
        };

        var result = await tool.ExecuteAsync("{\"path\":\"\"}", ctx);

        Assert.Contains("cleared", result);
        Assert.Contains("relative paths will fail", result); // #123: ответ описывает следующий относительный вызов
        Assert.Equal("", capturedPath);
    }

    [Fact]
    public async Task SetProjectWorkDir_ProjectNotFound_Error()
    {
        var tool = new SetProjectWorkDirTool((id, path) => false);

        var result = await tool.ExecuteAsync("{\"path\":\"V:/x\"}", CtxDirector());

        Assert.StartsWith("Error", result);
    }

    [Fact]
    public async Task SetProjectWorkDir_BadPath_Error()
    {
        var tool = new SetProjectWorkDirTool((id, path) =>
            throw new InvalidOperationException("Папка проекта не существует: " + path));

        var result = await tool.ExecuteAsync("{\"path\":\"V:/nope\"}", CtxDirector());

        Assert.StartsWith("Error", result);
        Assert.Contains("не существует", result);
    }

    [Fact]
    public async Task SetProjectWorkDir_NoDelegate_Error()
    {
        var tool = new SetProjectWorkDirTool(null);

        var result = await tool.ExecuteAsync("{\"path\":\"V:/x\"}", CtxDirector());

        Assert.StartsWith("Error", result);
    }

    [Fact]
    public async Task SetProjectWorkDir_AlreadySet_NoOp()
    {
        // No-op: директор поставил ту же папку, что уже стоит — тулза не зовёт
        // реестр и честно говорит модели «мы уже тут» (мало ли залупился).
        var called = false;
        var tool = new SetProjectWorkDirTool((id, path) => { called = true; return true; });
        var ctx = new ToolContext
        {
            AgentId = AgentId.New(),
            Profile = new AgentProfile { Id = "director", Role = AgentRole.Director },
            WorkDir = "V:/Projects/Game",
        };

        var result = await tool.ExecuteAsync("{\"path\":\"V:/Projects/Game\"}", ctx);

        Assert.Contains("already set", result);
        Assert.False(called); // no-op: реестр не дёргали
    }

    [Fact]
    public async Task SetProjectWorkDir_AlreadyCleared_NoOp()
    {
        // No-op: папка уже снята (WorkDir null), директор просит снять снова —
        // тулза не зовёт реестр.
        var called = false;
        var tool = new SetProjectWorkDirTool((id, path) => { called = true; return true; });
        var ctx = new ToolContext
        {
            AgentId = AgentId.New(),
            Profile = new AgentProfile { Id = "director", Role = AgentRole.Director },
        };

        var result = await tool.ExecuteAsync("{\"path\":\"\"}", ctx);

        Assert.Contains("already cleared", result);
        Assert.False(called);
    }
}
