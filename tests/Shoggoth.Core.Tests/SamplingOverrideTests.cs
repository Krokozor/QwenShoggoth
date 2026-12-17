using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Management;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Горячий оверрайд параметров семплера (set_agent_sampling): сеттер
/// супервайзера, персист в state.json, восстановление после рестарта,
/// валидация диапазонов, reset, тулза.
/// </summary>
public class SamplingOverrideTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), $"shoggoth-sampling-{Guid.NewGuid():N}");
    private readonly JsonFileStore _store;
    private readonly FileAgentStore _agentStore;
    private readonly FileEventLog _events;
    private readonly KanbanService _kanban;
    private readonly InMemoryToolRegistry _tools = new();
    private readonly ScriptedLlmClient _llm = new();
    private readonly AgentSupervisor _supervisor;

    public SamplingOverrideTests()
    {
        Directory.CreateDirectory(_root);
        _store = new JsonFileStore(_root);
        _agentStore = new FileAgentStore(_store);
        _events = new FileEventLog(_store);
        _kanban = new KanbanService(new JsonTaskBoard(_store), _events);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => _llm);
        _supervisor = new AgentSupervisor(_tools, _events, _kanban, slots, _agentStore);
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
    }

    [Fact]
    public void SetSamplingOverride_UpdatesAndPersists()
    {
        var id = _supervisor.Spawn("worker", "S-1");

        Assert.True(_supervisor.SetSamplingOverride(id, new AgentSamplingOverride
        {
            Temperature = 1.5,
            MaxTokens = 8192,
        }));

        var session = _supervisor.GetSession(id);
        Assert.Equal(1.5, session.SamplingOverride!.Temperature);
        Assert.Null(session.SamplingOverride.TopP); // не задан → профиль

        var record = _agentStore.LoadState(id.Value);
        Assert.NotNull(record);
        Assert.Equal(1.5, record!.SamplingOverride!.Temperature);
        Assert.Equal(8192, record.SamplingOverride.MaxTokens);
    }

    [Fact]
    public void SetSamplingOverride_Null_ResetsAll()
    {
        var id = _supervisor.Spawn("worker", "S-1");
        _supervisor.SetSamplingOverride(id, new AgentSamplingOverride { Temperature = 1.5 });

        Assert.True(_supervisor.SetSamplingOverride(id, null));

        Assert.Null(_supervisor.GetSession(id).SamplingOverride);
        Assert.Null(_agentStore.LoadState(id.Value)!.SamplingOverride);
    }

    [Fact]
    public void SetSamplingOverride_EmptyOverride_ResetsAll()
    {
        var id = _supervisor.Spawn("worker", "S-1");
        _supervisor.SetSamplingOverride(id, new AgentSamplingOverride { Temperature = 1.5 });

        // Пустой оверрайд (все поля null) эквивалентен сбросу.
        Assert.True(_supervisor.SetSamplingOverride(id, new AgentSamplingOverride()));

        Assert.Null(_supervisor.GetSession(id).SamplingOverride);
    }

    [Fact]
    public void SetSamplingOverride_UnknownAgent_ReturnsFalse()
    {
        Assert.False(_supervisor.SetSamplingOverride(AgentId.New(), new AgentSamplingOverride { Temperature = 1 }));
    }

    [Fact]
    public void RestoreSessions_RestoresSamplingOverride()
    {
        var id = _supervisor.Spawn("worker", "S-1");
        _supervisor.SetSamplingOverride(id, new AgentSamplingOverride { Temperature = 0.9, Seed = 42 });

        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => _llm);
        var supervisor2 = new AgentSupervisor(_tools, _events, _kanban, slots, _agentStore);
        supervisor2.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
        supervisor2.RestoreSessions();

        var restored = supervisor2.GetSession(id).SamplingOverride;
        Assert.NotNull(restored);
        Assert.Equal(0.9, restored!.Temperature);
        Assert.Equal(42, restored.Seed);
    }

    [Fact]
    public async Task SetSamplingTool_AppliesOverride()
    {
        var id = _supervisor.Spawn("worker", "S-1");
        var tool = new SetSamplingTool(_supervisor);
        var context = new ToolContext { AgentId = AgentId.New() };

        var result = await tool.ExecuteAsync(
            $$"""{"agent":"{{id.Value}}","temperature":1.3,"top_p":0.9}""",
            context);

        Assert.Contains($"temperature={1.3}", result);
        Assert.Contains($"top_p={0.9}", result);
        var sampling = _supervisor.GetSession(id).SamplingOverride;
        Assert.NotNull(sampling);
        Assert.Equal(1.3, sampling!.Temperature);
        Assert.Equal(0.9, sampling.TopP);
    }

    [Fact]
    public async Task SetSamplingTool_InvalidTemperature_ReturnsError()
    {
        var id = _supervisor.Spawn("worker", "S-1");
        var tool = new SetSamplingTool(_supervisor);
        var context = new ToolContext { AgentId = AgentId.New() };

        var result = await tool.ExecuteAsync(
            $$"""{"agent":"{{id.Value}}","temperature":5}""",
            context);

        Assert.StartsWith("Error:", result);
        Assert.Null(_supervisor.GetSession(id).SamplingOverride);
    }

    [Fact]
    public async Task SetSamplingTool_UnknownAgent_ReturnsError()
    {
        var tool = new SetSamplingTool(_supervisor);
        var context = new ToolContext { AgentId = AgentId.New() };

        var result = await tool.ExecuteAsync("""{"agent":"nope","temperature":1}""", context);

        Assert.Contains("не найден", result);
    }

    [Fact]
    public async Task SetSamplingTool_Reset_ClearsAllOverrides()
    {
        var id = _supervisor.Spawn("worker", "S-1");
        var tool = new SetSamplingTool(_supervisor);
        var context = new ToolContext { AgentId = AgentId.New() };

        await tool.ExecuteAsync(
            $$"""{"agent":"{{id.Value}}","temperature":1.3}""",
            context);
        var result = await tool.ExecuteAsync(
            $$"""{"agent":"{{id.Value}}","reset":true}""",
            context);

        Assert.Contains("сброшены", result);
        Assert.Null(_supervisor.GetSession(id).SamplingOverride);
        Assert.Null(_agentStore.LoadState(id.Value)!.SamplingOverride);
    }

    [Fact]
    public async Task SetSamplingTool_NoParameters_ReturnsError()
    {
        var id = _supervisor.Spawn("worker", "S-1");
        var tool = new SetSamplingTool(_supervisor);
        var context = new ToolContext { AgentId = AgentId.New() };

        var result = await tool.ExecuteAsync(
            $$"""{"agent":"{{id.Value}}"}""",
            context);

        Assert.StartsWith("Error:", result);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* best effort */ }
    }
}