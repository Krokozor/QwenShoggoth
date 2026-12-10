using Shoggoth.Core.Agents;
using Shoggoth.Core.Storage;
using Shoggoth.Core.Todo;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// TODO-план агента (AGENT_TODO.md): хранилище todo.json (пер-агент, «пустой
/// список удаляет файл», битый файл → absence), штамп источника agent/user,
/// операции UI (Add/Remove/SetStatus/EditText/Clear), событие Changed и
/// домен-событие todo.updated в журнале.
/// </summary>
public class TodoServiceTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_todo_" + Guid.NewGuid().ToString("N")[..8]);

    private readonly AgentId _agent = new("agent1");

    private TodoService CreateService(out IEventLog events)
    {
        var store = new JsonFileStore(_root);
        events = new FileEventLog(store);
        return new TodoService(new FileAgentStore(store), events);
    }

    [Fact]
    public void Write_RoundTrip_StampsSource()
    {
        var service = CreateService(out _);

        var saved = service.Write(_agent,
        [
            new TodoItem { Content = "цель один" },
            new TodoItem { Content = "цель два", Status = TodoStatus.InProgress },
            new TodoItem { Content = "цель три", Status = TodoStatus.Completed },
        ], TodoList.SourceAgent);

        Assert.Equal(3, saved.Items.Count);
        Assert.Equal(TodoList.SourceAgent, saved.LastModifiedBy);

        var loaded = service.Get(_agent);
        Assert.NotNull(loaded);
        Assert.Equal(3, loaded!.Items.Count);
        Assert.Equal("цель один", loaded.Items[0].Content);
        Assert.Equal(TodoStatus.Pending, loaded.Items[0].Status);
        Assert.Equal(TodoStatus.InProgress, loaded.Items[1].Status);
        Assert.Equal(TodoStatus.Completed, loaded.Items[2].Status);
        Assert.Equal(1, loaded.DoneCount);
        Assert.Equal(TodoStatus.InProgress, loaded.Current?.Status);
    }

    [Fact]
    public void Get_NoFile_Null()
    {
        var service = CreateService(out _);
        Assert.Null(service.Get(_agent));
    }

    [Fact]
    public void Write_Empty_DeletesFile()
    {
        var service = CreateService(out _);
        service.Write(_agent, [new TodoItem { Content = "цель" }], TodoList.SourceAgent);
        Assert.NotNull(service.Get(_agent));

        service.Write(_agent, [], TodoList.SourceAgent);

        Assert.Null(service.Get(_agent)); // «нет файла — нет списка»
    }

    [Fact]
    public void Write_FiltersEmptyText()
    {
        var service = CreateService(out _);

        var saved = service.Write(_agent,
        [
            new TodoItem { Content = "живой" },
            new TodoItem { Content = "   " },
            new TodoItem { Content = "" },
        ], TodoList.SourceAgent);

        Assert.Single(saved.Items);
        Assert.Equal("живой", saved.Items[0].Content);
    }

    [Fact]
    public void CorruptFile_TreatedAsAbsent()
    {
        var service = CreateService(out _);
        service.Write(_agent, [new TodoItem { Content = "цель" }], TodoList.SourceAgent);

        // Битый JSON → карантин JsonFileStore + «плана нет» (не падение).
        var path = Path.Combine(_root, "agents", _agent.Value, "todo.json");
        File.WriteAllText(path, "{ не json");

        Assert.Null(service.Get(_agent));

        // Следующая запись восстанавливает план.
        service.Write(_agent, [new TodoItem { Content = "заново" }], TodoList.SourceAgent);
        Assert.Single(service.Get(_agent)!.Items);
    }

    [Fact]
    public void Add_AppendsWithUserSource()
    {
        var service = CreateService(out _);
        service.Write(_agent, [new TodoItem { Content = "первая" }], TodoList.SourceAgent);

        Assert.True(service.Add(_agent, "вторая"));

        var list = service.Get(_agent);
        Assert.NotNull(list);
        Assert.Equal(2, list!.Items.Count);
        Assert.Equal("вторая", list.Items[1].Content);
        Assert.Equal(TodoList.SourceUser, list.LastModifiedBy);
    }

    [Fact]
    public void Add_EmptyText_Ignored()
    {
        var service = CreateService(out _);

        Assert.False(service.Add(_agent, "   "));
        Assert.Null(service.Get(_agent)); // файл не создан
    }

    [Fact]
    public void Remove_ValidAndInvalidIndex()
    {
        var service = CreateService(out _);
        service.Write(_agent,
            [new TodoItem { Content = "один" }, new TodoItem { Content = "два" }],
            TodoList.SourceAgent);

        Assert.False(service.Remove(_agent, 5)); // вне списка
        Assert.False(service.Remove(_agent, -1));

        Assert.True(service.Remove(_agent, 0));
        var list = service.Get(_agent);
        Assert.Single(list!.Items);
        Assert.Equal("два", list.Items[0].Content);
    }

    [Fact]
    public void SetStatus_ChangesAndStampsUser()
    {
        var service = CreateService(out _);
        service.Write(_agent, [new TodoItem { Content = "цель" }], TodoList.SourceAgent);

        Assert.True(service.SetStatus(_agent, 0, TodoStatus.InProgress));
        Assert.Equal(TodoStatus.InProgress, service.Get(_agent)!.Items[0].Status);
        Assert.Equal(TodoList.SourceUser, service.Get(_agent)!.LastModifiedBy);

        // Тот же статус — тихий успех без записи.
        var before = service.Get(_agent)!.UpdatedAt;
        Assert.True(service.SetStatus(_agent, 0, TodoStatus.InProgress));
        Assert.Equal(before, service.Get(_agent)!.UpdatedAt);
    }

    [Fact]
    public void EditText_EmptyText_RemovesItem()
    {
        var service = CreateService(out _);
        service.Write(_agent,
            [new TodoItem { Content = "один" }, new TodoItem { Content = "два" }],
            TodoList.SourceAgent);

        Assert.True(service.EditText(_agent, 0, "   ")); // пусто → удаление (правило QP)

        var list = service.Get(_agent);
        Assert.Single(list!.Items);
        Assert.Equal("два", list.Items[0].Content);
    }

    [Fact]
    public void Clear_DeletesFile()
    {
        var service = CreateService(out _);
        service.Write(_agent, [new TodoItem { Content = "цель" }], TodoList.SourceAgent);

        Assert.True(service.Clear(_agent));
        Assert.Null(service.Get(_agent));

        Assert.False(service.Clear(_agent)); // уже пусто
    }

    [Fact]
    public void Changed_FiresWithAgentId()
    {
        var service = CreateService(out _);
        var seen = new List<AgentId>();
        service.Changed += id => seen.Add(id);

        service.Add(_agent, "цель");
        service.SetStatus(_agent, 0, TodoStatus.Completed);

        Assert.Equal(2, seen.Count);
        Assert.All(seen, id => Assert.Equal(_agent, id));
    }

    [Fact]
    public void DomainEvent_TodoUpdated_Logged()
    {
        var service = CreateService(out var events);

        service.Write(_agent, [new TodoItem { Content = "цель" }], TodoList.SourceAgent);
        service.Add(_agent, "вторая");

        var todoEvents = events.Read().Where(e => e.Type == "todo.updated").ToList();
        Assert.Equal(2, todoEvents.Count);
        Assert.Contains(todoEvents, e => e.Actor == $"agent:{_agent.Value}"); // тулза/агент
        Assert.Contains(todoEvents, e => e.Actor == "human"); // правка человека
        Assert.Contains(todoEvents, e => e.PayloadJson.Contains("\"source\":\"agent\""));
        Assert.Contains(todoEvents, e => e.PayloadJson.Contains("\"source\":\"user\""));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }
}