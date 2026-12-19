using Shoggoth.Core.Agents;
using Shoggoth.Core.Storage;
using Shoggoth.Core.Todo;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Todo;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Тулза todo_write (AGENT_TODO.md, механика opencode): весь список каждый
/// вызов (полное замещение), валидация статусов, результат — нумерованный
/// список QP-формата (маркеры [x]/[>]/[ ]) + all-done nag; пустой массив
/// очищает план («нет файла — нет списка»).
/// </summary>
public class TodoWriteToolTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_todo_tool_" + Guid.NewGuid().ToString("N")[..8]);

    private readonly AgentId _agent = new("agent1");
    private readonly TodoService _service;
    private readonly TodoWriteTool _tool;

    public TodoWriteToolTests()
    {
        var store = new JsonFileStore(_root);
        _service = new TodoService(new FileAgentStore(store), new FileEventLog(store));
        _tool = new TodoWriteTool(_service);
    }

    private Task<string> Run(string argumentsJson) =>
        _tool.ExecuteAsync(argumentsJson, new ToolContext { AgentId = _agent });

    [Fact]
    public async Task Write_FullList_SavesWithAgentSource()
    {
        var result = await Run(
            """{"todos":[{"content":"цель один"},{"content":"цель два","status":"in_progress"},{"content":"цель три","status":"completed"}]}""");

        var list = _service.Get(_agent);
        Assert.NotNull(list);
        Assert.Equal(3, list!.Items.Count);
        Assert.Equal(TodoList.SourceAgent, list.LastModifiedBy);

        // Результат — нумерованный список с маркерами и счётчиком.
        Assert.Contains("TODO (1/3 done):", result);
        Assert.Contains("1. [ ] цель один", result);
        Assert.Contains("2. [>] цель два", result);
        Assert.Contains("3. [x] цель три", result);
    }

    [Fact]
    public async Task Write_ReplacesPreviousList()
    {
        await Run("""{"todos":[{"content":"старая"},{"content":"ещё"}]}""");
        await Run("""{"todos":[{"content":"новая"}]}""");

        var list = _service.Get(_agent);
        Assert.Single(list!.Items);
        Assert.Equal("новая", list.Items[0].Content);
    }

    [Fact]
    public async Task Write_EmptyArray_ClearsPlan()
    {
        await Run("""{"todos":[{"content":"цель"}]}""");

        var result = await Run("""{"todos":[]}""");

        Assert.Null(_service.Get(_agent)); // файл удалён
        Assert.Contains("список очищен", result);
    }

    [Fact]
    public async Task Write_MissingTodos_ParamError()
    {
        var result = await Run("{}");
        Assert.Contains("todos", result);
        Assert.Null(_service.Get(_agent));
    }

    [Fact]
    public async Task Write_UnknownStatus_ErrorWithValidValues()
    {
        var result = await Run("""{"todos":[{"content":"цель","status":"finished"}]}""");

        Assert.Contains("finished", result);
        Assert.Contains("pending", result);
        Assert.Null(_service.Get(_agent)); // ничего не записано
    }

    [Fact]
    public async Task Write_EmptyContent_Skipped()
    {
        var result = await Run(
            """{"todos":[{"content":"  "},{"content":"живой"}]}""");

        var list = _service.Get(_agent);
        Assert.Single(list!.Items);
        Assert.Equal("живой", list.Items[0].Content);
        Assert.Contains("1. [ ] живой", result);
    }

    [Fact]
    public async Task Write_StatusCaseInsensitive()
    {
        await Run("""{"todos":[{"content":"цель","status":"IN_PROGRESS"}]}""");

        Assert.Equal(TodoStatus.InProgress, _service.Get(_agent)!.Items[0].Status);
    }

    [Fact]
    public async Task Write_AllCompleted_Nag()
    {
        var result = await Run(
            """{"todos":[{"content":"раз","status":"completed"},{"content":"два","status":"completed"}]}""");

        Assert.Contains("TODO (2/2 done):", result);
        Assert.Contains("✅ Все цели выполнены", result);
    }

    [Fact]
    public void Definition_SnakeCaseContract()
    {
        Assert.Equal("todo_write", _tool.Definition.Name);
        Assert.Contains("in_progress", _tool.Definition.ParametersJsonSchema);
        Assert.Contains("todos", _tool.Definition.ParametersJsonSchema);

        // Регрессия: "required" корня — родственный "properties", а не его
        // свойство (иначе LLM-сервер: #/properties/required must be an object).
        using var document = System.Text.Json.JsonDocument.Parse(_tool.Definition.ParametersJsonSchema);
        Assert.Equal("todos", document.RootElement.GetProperty("required")[0].GetString());
        var item = document.RootElement
            .GetProperty("properties").GetProperty("todos").GetProperty("items");
        Assert.Equal("content", item.GetProperty("required")[0].GetString());
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }
}