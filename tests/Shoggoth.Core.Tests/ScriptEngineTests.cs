using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Events;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Scripts;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// In-process Roslyn-движок скриптов (SCRIPT_BUNDLES волна 1, порт CSharpEngine
/// из QP sandbox3d): compile-диагностики как первый контур фидбека, runtime-
/// ошибки как «Error: …» текст, async-скрипты, инжекции, запрос картинок.
/// </summary>
public class ScriptEngineTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_engine_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly AgentSupervisor _supervisor;
    private readonly ScriptEngine _engine = new();

    public ScriptEngineTests()
    {
        Directory.CreateDirectory(_root);
        var store = new JsonFileStore(_root);
        var events = new FileEventLog(store);
        var kanban = new KanbanService(new JsonTaskBoard(store), events);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => new ScriptedLlmClient());
        _supervisor = new AgentSupervisor(new InMemoryToolRegistry(), events, kanban, slots);
    }

    /// <summary>Фасад с фиктивным вызывающим (сессии нет — гейты не блокируют).</summary>
    private AgentsFacade DetachedFacade() => new(_supervisor, todos: null, AgentId.New());

    [Fact]
    public async Task Success_ReturnsText()
    {
        var result = await _engine.RunAsync("return \"hello\";", []);
        Assert.True(result.Ok);
        Assert.Equal("hello", result.Text);
    }

    [Fact]
    public async Task EmptyScript_Fails()
    {
        var result = await _engine.RunAsync("   ", []);
        Assert.False(result.Ok);
        Assert.Contains("Error:", result.Text);
    }

    [Fact]
    public async Task CompileError_ReturnsDiagnostics()
    {
        var result = await _engine.RunAsync("int x = ;", []);
        Assert.False(result.Ok);
        Assert.Contains("compile", result.Text);
    }

    [Fact]
    public async Task RuntimeError_ReturnsErrorText()
    {
        var result = await _engine.RunAsync("throw new InvalidOperationException(\"boom\");", []);
        Assert.False(result.Ok);
        Assert.Contains("Error:", result.Text);
        Assert.Contains("boom", result.Text);
    }

    [Fact]
    public async Task AsyncScript_Supported()
    {
        var result = await _engine.RunAsync("await Task.Yield(); return 42;", []);
        Assert.True(result.Ok);
        Assert.Equal("42", result.Text);
    }

    [Fact]
    public async Task Injects_FacadeAvailable()
    {
        var result = await _engine.RunAsync(
            "return agents.List().Count;",
            [new ScriptInject(typeof(AgentsFacade), "agents", DetachedFacade())]);
        Assert.True(result.Ok, result.Text);
        Assert.Equal("0", result.Text);
    }

    [Fact]
    public async Task Image_RequestRecorded()
    {
        var image = Path.Combine(_root, "frame.png");
        await File.WriteAllBytesAsync(image, [0x89, 0x50, 0x4E, 0x47]);

        var result = await _engine.RunAsync(
            $"Out.Image(@\"{image}\"); return \"ok\";",
            []);

        Assert.True(result.Ok, result.Text);
        Assert.Contains(image, result.ImagePaths);
    }

    [Fact]
    public async Task Image_BadExtension_Fails()
    {
        var file = Path.Combine(_root, "notes.txt");
        await File.WriteAllTextAsync(file, "x");

        var result = await _engine.RunAsync(
            $"Out.Image(@\"{file}\"); return \"ok\";",
            []);

        Assert.False(result.Ok, result.Text);
        Assert.Contains("расширение", result.Text);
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