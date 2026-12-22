using Shoggoth.Core.Agents;
using Shoggoth.Core.Bundles;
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
/// Бандлы (SCRIPT_BUNDLES волна 3): source-манифесты компилируются в collectible
/// ALC, hot-load/unload/reload, builtin-бандлы через delegate, persist-раунд
/// генерируемой тулзы (рестарт-симуляция), compile-гейт.
/// </summary>
public class BundleTests : IDisposable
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

    private const string BrowserShelfToolSource = """
        [Tool("shelf_probe", "Probe tool joining the Browser shelf.", Group = ToolGroup.Browser)]
        public sealed class ShelfProbeTool : IScriptTool
        {
            public ToolDefinition Definition { get; } = ToolSchema.From<ShelfProbeTool>();

            public sealed class Args
            {
                [ToolParameter("x.")] public string X { get; set; } = string.Empty;
            }

            public static IScriptTool Create(ScriptServices services) => new ShelfProbeTool();

            public Task<string> ExecuteAsync(string a, ToolContext c, CancellationToken t = default)
                => Task.FromResult("probe");
        }
        """;

    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_bundles_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _bundlesDir;
    private readonly InMemoryToolRegistry _registry = new();
    private readonly AgentSupervisor _supervisor;
    private readonly TodoService _todos;
    private readonly BundleLoader _loader;

    public BundleTests()
    {
        Directory.CreateDirectory(_root);
        _bundlesDir = Path.Combine(_root, "bundles");
        Directory.CreateDirectory(_bundlesDir);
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
        _loader = new BundleLoader(_bundlesDir, _supervisor, _todos, _registry);
    }

    private AgentId Director() => _supervisor.Spawn("director", "dir");

    private static string ManifestJson(string id, string source)
    {
        var manifest = new BundleManifest
        {
            Id = id,
            Name = id,
            Sources = [new BundleSource { Path = id + ".cs", Content = source }],
        };
        return System.Text.Json.JsonSerializer.Serialize(
            manifest, Shoggoth.Core.Serialization.DomainJson.Indented);
    }

    private void WriteManifest(string id, string source) =>
        File.WriteAllText(BundleStore.PathFor(_bundlesDir, id), ManifestJson(id, source));

    [Fact]
    public async Task SourceBundle_Loads_RegistersAndExecutes()
    {
        WriteManifest("echo-kit", EchoToolSource);

        var result = _loader.Load("echo-kit", Director());
        Assert.True(result.Ok, result.Message);

        Assert.Contains(_registry.Definitions, definition => definition.Name == "echo_tool");
        var executed = await _registry.ExecuteAsync(
            "echo_tool", """{"text":"hi"}""", new ToolContext { AgentId = Director() });
        Assert.Equal("echo: hi", executed);
    }

    [Fact]
    public void SourceBundle_CollectibleAlc()
    {
        WriteManifest("echo-kit", EchoToolSource);
        _loader.Load("echo-kit");

        Assert.True(_loader.ContextOf("echo-kit")?.IsCollectible);
    }

    [Fact]
    public void SourceBundle_CompileError_NotRegistered()
    {
        WriteManifest("broken", "public sealed class Broken : IScriptTool {");

        var result = _loader.Load("broken");
        Assert.False(result.Ok);
        Assert.Contains("compile", result.Message);
        Assert.DoesNotContain(_registry.Definitions, definition => definition.Name == "echo_tool");
    }

    [Fact]
    public void Unload_RemovesTools_ReloadRestores()
    {
        WriteManifest("echo-kit", EchoToolSource);
        _loader.Load("echo-kit");

        var unloaded = _loader.Unload("echo-kit");
        Assert.True(unloaded.Ok);
        Assert.DoesNotContain(_registry.Definitions, definition => definition.Name == "echo_tool");

        var reloaded = _loader.Reload("echo-kit");
        Assert.True(reloaded.Ok, reloaded.Message);
        Assert.Contains(_registry.Definitions, definition => definition.Name == "echo_tool");
    }

    [Fact]
    public void BuiltinBundle_RegisterLoadUnload()
    {
        var fake = new FakeTool();
        _loader.RegisterBuiltin("fake", "Fake", () =>
        {
            _registry.Register(fake);
            return [fake];
        });

        Assert.True(_loader.Load("fake").Ok);
        Assert.Contains(_registry.Definitions, definition => definition.Name == "fake_tool");

        Assert.True(_loader.Unload("fake").Ok);
        Assert.DoesNotContain(_registry.Definitions, definition => definition.Name == "fake_tool");
    }

    [Fact]
    public async Task Persist_RoundTrip_SurvivesRestart()
    {
        var create = new CreateToolTool(_supervisor, _todos, _registry, _bundlesDir);
        var created = await create.ExecuteAsync(
            $$"""{"code":{{System.Text.Json.JsonSerializer.Serialize(EchoToolSource)}},"persist":true}""",
            new ToolContext { AgentId = Director() });
        Assert.Contains("echo_tool", created);
        Assert.True(File.Exists(BundleStore.PathFor(_bundlesDir, "echo_tool")));

        // Симуляция рестарта: новый реестр + загрузчик, тот же каталог бандлов.
        var registry2 = new InMemoryToolRegistry();
        var store = new JsonFileStore(_root);
        var events = new FileEventLog(store);
        var kanban = new KanbanService(new JsonTaskBoard(store), events);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => new ScriptedLlmClient());
        var supervisor2 = new AgentSupervisor(registry2, events, kanban, slots);
        var loader2 = new BundleLoader(_bundlesDir, supervisor2, _todos, registry2);

        var failures = loader2.LoadAllFromStore();
        Assert.Empty(failures);
        Assert.Contains(registry2.Definitions, definition => definition.Name == "echo_tool");
    }

    [Fact]
    public void BundleTool_JoinsBrowserShelf()
    {
        WriteManifest("shelf-kit", BrowserShelfToolSource);
        _loader.Load("shelf-kit");

        var definition = Assert.Single(
            _registry.Definitions, definition => definition.Name == "shelf_probe");
        Assert.Equal(ToolGroup.Browser, definition.Group);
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

    private sealed class FakeTool : ITool
    {
        public ToolDefinition Definition { get; } = new()
        {
            Name = "fake_tool",
            Description = "Fake builtin tool.",
            ParametersJsonSchema = """{"type":"object","properties":{}}""",
        };

        public Task<string> ExecuteAsync(
            string argumentsJson, ToolContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult("fake");
    }
}