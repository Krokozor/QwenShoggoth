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
/// Протокольные тулзы директора↔подчинённые (паттерн QwenPlayground):
/// agent_status (диагностика), read_agent (чтение истории),
/// delegate_task (синхронное делегирование с отчётом).
/// </summary>
public class ProtocolToolsTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), $"shoggoth-proto-{Guid.NewGuid():N}");
    private readonly JsonFileStore _store;
    private readonly FileAgentStore _agentStore;
    private readonly FileEventLog _events;
    private readonly KanbanService _kanban;
    private readonly InMemoryToolRegistry _tools = new();
    private readonly ScriptedLlmClient _llm = new();
    private readonly AgentSupervisor _supervisor;

    public ProtocolToolsTests()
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
    public async Task DelegateTask_SpawnRunAndReturnReport()
    {
        _llm.EnqueueText("Готово: всё сделано");
        var tool = new DelegateTaskTool(_supervisor);
        var context = new ToolContext { AgentId = AgentId.New() };

        var result = await tool.ExecuteAsync(
            """{"task":"сделай X","profile":"worker","name":"Del-1"}""", context);

        Assert.Contains("Del-1", result);
        Assert.Contains("Готово: всё сделано", result);
        Assert.Contains("Отчёт", result);

        // One-shot агент умирает после отчёта (волна 2, P3-15): сессии не
        // копятся с каждой делегацией. История остаётся на диске (её пишет
        // ход), состояние — Dead.
        Assert.Empty(_supervisor.Sessions);
    }

    [Fact]
    public async Task DelegateTask_SuppressesInboxPushToCaller()
    {
        // Синхронное делегирование: чистовой текст делегированного воркера НЕ
        // пушится в inbox вызывающего (приоритет — результат тула).
        // DIRECTOR_PROTOCOL, волна 1. Вызывающий — директор: воркер не может
        // спавнить (иерархия ролей, DESIGN §4.6).
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "director",
            Name = "Director",
            SystemPrompt = "Ты — директор.",
        });
        var callerId = _supervisor.Spawn("director", "Dir");
        _llm.EnqueueText("отчёт от делегата");
        var tool = new DelegateTaskTool(_supervisor);
        var context = new ToolContext { AgentId = callerId };

        var result = await tool.ExecuteAsync(
            """{"task":"сделай X","profile":"worker","name":"Del-1"}""", context);

        Assert.Contains("отчёт от делегата", result);
        Assert.Empty(_supervisor.GetSession(callerId).Inbox);
    }

    [Fact]
    public async Task DelegateTask_MissingTask_IsError()
    {
        var tool = new DelegateTaskTool(_supervisor);
        var context = new ToolContext { AgentId = AgentId.New() };

        var result = await tool.ExecuteAsync("""{}""", context);

        Assert.StartsWith("Error:", result);
        Assert.Empty(_supervisor.Sessions);
    }

    [Fact]
    public async Task DelegateTask_UnknownProfile_IsError()
    {
        var tool = new DelegateTaskTool(_supervisor);
        var context = new ToolContext { AgentId = AgentId.New() };

        var result = await tool.ExecuteAsync(
            """{"task":"что-нибудь","profile":"nope"}""", context);

        Assert.Contains("Error:", result);
    }

    [Fact]
    public async Task DelegateTask_LlmFailure_ReportsError()
    {
        // Пустая очередь скриптов → StreamAsync кидает → ход завершается ошибкой.
        var tool = new DelegateTaskTool(_supervisor);
        var context = new ToolContext { AgentId = AgentId.New() };

        var result = await tool.ExecuteAsync("""{"task":"упди","profile":"worker"}""", context);

        Assert.Contains("ошибкой", result);
    }

    [Fact]
    public async Task ReadAgentTool_ReturnsConversationTail()
    {
        _llm.EnqueueText("отчёт");
        var id = _supervisor.Spawn("worker", "W-read");
        _supervisor.Send(id, "задача-маркер", "test");
        await _supervisor.RunTurnAsync(id);

        var tool = new ReadAgentTool(_supervisor);
        var context = new ToolContext { AgentId = AgentId.New() };
        var result = await tool.ExecuteAsync(
            $$"""{"agent":"{{id.Value}}","last":10}""", context);

        Assert.Contains("задача-маркер", result); // user-сообщение в истории
        Assert.Contains("Assistant", result);     // ответ модели
    }

    [Fact]
    public async Task ReadAgentTool_UnknownAgent_IsError()
    {
        var tool = new ReadAgentTool(_supervisor);
        var context = new ToolContext { AgentId = AgentId.New() };

        var result = await tool.ExecuteAsync("""{"agent":"нет-такого"}""", context);

        Assert.StartsWith("Error:", result);
    }

    [Fact]
    public async Task AgentStatusTool_ShowsStateTokensAndReport()
    {
        _llm.EnqueueText("итог-работы");
        var id = _supervisor.Spawn("worker", "W-status", slotPriority: 3);
        _supervisor.Send(id, "задача", "test");
        await _supervisor.RunTurnAsync(id);

        var tool = new AgentStatusTool(_supervisor);
        var context = new ToolContext { AgentId = AgentId.New() };
        var result = await tool.ExecuteAsync($$"""{"agent":"{{id.Value}}"}""", context);

        Assert.Contains("W-status", result);
        Assert.Contains("итог-работы", result);       // хвост отчёта
        Assert.Contains("Приоритет слотов: 3", result);
        Assert.Contains("Ошибок нет", result);
    }

    [Fact]
    public async Task AgentStatusTool_ShowsLastError()
    {
        // Пустая очередь скриптов → ошибка хода оседает на сессии.
        var id = _supervisor.Spawn("worker", "W-err");
        _supervisor.Send(id, "задача", "test");
        await _supervisor.RunTurnAsync(id);

        var tool = new AgentStatusTool(_supervisor);
        var context = new ToolContext { AgentId = AgentId.New() };
        var result = await tool.ExecuteAsync($$"""{"agent":"{{id.Value}}"}""", context);

        Assert.Contains("ОШИБКА", result);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* best effort */ }
    }
}