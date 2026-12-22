using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Events;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Scripts;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Todo;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Генерация тулз на ходу (SCRIPT_BUNDLES волна 2): контракт исходника
/// (IScriptTool + [Tool] + Args + Create), коллизии через TryRegister,
/// type-aware очистка через UnregisterWhere, роль-гейт.
/// </summary>
public class ScriptToolGenerationTests : IDisposable
{
    private const string EchoToolSource = """
        [Tool("echo_tool", "Echo the text back.")]
        public sealed class EchoTool : IScriptTool
        {
            public ToolDefinition Definition { get; } = ToolSchema.From<EchoTool>();

            public sealed class Args
            {
                [ToolParameter("Text to echo.", Required = true)]
                public string Text { get; set; } = string.Empty;
            }

            public static IScriptTool Create(ScriptServices services) => new EchoTool();

            public Task<string> ExecuteAsync(
                string argumentsJson,
                ToolContext context,
                CancellationToken cancellationToken = default)
            {
                using var document = ToolArguments.Parse(argumentsJson);
                var args = ToolBinding.Bind<Args>(document);
                return Task.FromResult("echo: " + args.Text);
            }
        }
        """;

    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_gentool_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly InMemoryToolRegistry _registry = new();
    private readonly AgentSupervisor _supervisor;
    private readonly TodoService _todos;
    private readonly CreateToolTool _create;
    private readonly RemoveToolTool _remove;

    public ScriptToolGenerationTests()
    {
        Directory.CreateDirectory(_root);
        var store = new JsonFileStore(_root);
        var events = new FileEventLog(store);
        var kanban = new KanbanService(new JsonTaskBoard(store), events);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => new ScriptedLlmClient());
        _supervisor = new AgentSupervisor(_registry, events, kanban, slots);
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "director", Name = "Director", SystemPrompt = "d", Role = AgentRole.Director,
        });
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker", Name = "Worker", SystemPrompt = "w", Role = AgentRole.Worker,
        });
        _todos = new TodoService(new FileAgentStore(store), events);
        _create = new CreateToolTool(_supervisor, _todos, _registry);
        _remove = new RemoveToolTool(_supervisor, _registry);
    }

    private ToolContext Context(string profileId = "director") =>
        new() { AgentId = _supervisor.Spawn(profileId, profileId + "-caller") };

    private static string Json(string code) =>
        $$"""{"code":{{System.Text.Json.JsonSerializer.Serialize(code)}}}""";

    [Fact]
    public async Task Create_ValidTool_RegistersAndExecutes()
    {
        var context = Context();
        var created = await _create.ExecuteAsync(Json(EchoToolSource), context);
        Assert.Contains("echo_tool", created);

        Assert.Contains(_registry.Definitions, definition => definition.Name == "echo_tool");

        var executed = await _registry.ExecuteAsync(
            "echo_tool", """{"text":"hi"}""", Context());
        Assert.Equal("echo: hi", executed);
    }

    [Fact]
    public async Task Create_CompileError_NotRegistered()
    {
        var context = Context();
        var result = await _create.ExecuteAsync(Json("public sealed class Broken : IScriptTool {"), context);

        Assert.Contains("Error:", result);
        Assert.DoesNotContain(_registry.Definitions, definition => definition.Name == "echo_tool");
    }

    [Fact]
    public async Task Create_Collision_SecondFails()
    {
        var context = Context();
        await _create.ExecuteAsync(Json(EchoToolSource), context);
        var second = await _create.ExecuteAsync(Json(EchoToolSource), context);

        Assert.Contains("уже зарегистрирована", second);
    }

    [Fact]
    public async Task Remove_Unregisters_TypeAware()
    {
        var context = Context();
        await _create.ExecuteAsync(Json(EchoToolSource), context);

        var removed = await _remove.ExecuteAsync("""{"name":"echo_tool"}""", context);
        Assert.Contains("снята", removed);
        Assert.DoesNotContain(_registry.Definitions, definition => definition.Name == "echo_tool");

        var again = await _remove.ExecuteAsync("""{"name":"echo_tool"}""", context);
        Assert.Contains("не найдена", again);
    }

    [Fact]
    public async Task Create_WorkerDenied()
    {
        var context = Context("worker");
        var result = await _create.ExecuteAsync(Json(EchoToolSource), context);
        Assert.Contains("Error:", result);
    }

    [Fact]
    public async Task Create_MissingFactory_Fails()
    {
        var context = Context();
        var source = """
            [Tool("no_factory", "Tool without a factory.")]
            public sealed class NoFactory : IScriptTool
            {
                public ToolDefinition Definition { get; } = ToolSchema.From<NoFactory>();
                public sealed class Args
                {
                    [ToolParameter("x.")] public string X { get; set; } = string.Empty;
                }
                public Task<string> ExecuteAsync(string a, ToolContext c, CancellationToken t = default)
                    => Task.FromResult("x");
            }
            """;
        var result = await _create.ExecuteAsync(Json(source), context);
        Assert.Contains("Create(ScriptServices", result);
    }

    [Fact]
    public async Task Create_TwoToolTypes_Fails()
    {
        var context = Context();
        var second = """
            [Tool("second_tool", "Second tool in the same source.")]
            public sealed class SecondTool : IScriptTool
            {
                public ToolDefinition Definition { get; } = ToolSchema.From<SecondTool>();
                public sealed class Args
                {
                    [ToolParameter("x.")] public string X { get; set; } = string.Empty;
                }
                public static IScriptTool Create(ScriptServices services) => new SecondTool();
                public Task<string> ExecuteAsync(string a, ToolContext c, CancellationToken t = default)
                    => Task.FromResult("second");
            }
            """;
        var result = await _create.ExecuteAsync(Json(EchoToolSource + "\n" + second), context);
        Assert.Contains("ровно один", result);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // temp-каталог может быть занят антивирусом — не роняем тест-прогон
        }
    }
}