using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Events;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// SERVER_TOGGLE: ручное вкл/выкл сервера (кнопки on/off в дропдауне workspace
/// и в настройках). Выключенный сервер не выбирается ни в авто-режиме, ни для
/// пиннинга; пины на него мягко фолбэкаются; повторное включение возвращает
/// всё на место. Сценарий владельца: коммунальный сервер внезапно стал чужим —
/// быстро гасим, не удаляя конфиг.
/// </summary>
public class ServerToggleTests : IDisposable
{
    // — SlotManager: маршрутизация —

    private static SlotManager CreateRoutingManager() =>
        new(
            [
                new ServerEndpoint { Id = "low", BaseUrl = "http://low/v1", Priority = 1 },
                new ServerEndpoint { Id = "high", BaseUrl = "http://high/v1", Priority = 10 },
            ],
            _ => new ScriptedLlmClient());

    [Fact]
    public void SetEnabled_Disabled_SkippedInAutoResolve()
    {
        var manager = CreateRoutingManager();
        Assert.True(manager.SetEnabled("high", false));

        Assert.Equal("low", manager.ResolveEndpoint(null).Id);
    }

    [Fact]
    public void SetEnabled_PinnedDisabled_FallbackToAvailable()
    {
        var manager = CreateRoutingManager();
        manager.SetEnabled("low", false);

        // Пин на выключенный сервер — мягкий фолбэк на доступный (как при Down).
        Assert.Equal("high", manager.ResolveEndpoint("low").Id);
    }

    [Fact]
    public void SetEnabled_ReEnabled_UsedAgain()
    {
        var manager = CreateRoutingManager();
        List<bool> observed = [];
        manager.EnabledChanged += () => throw new InvalidOperationException();
        manager.EnabledChanged += () => observed.Add(manager.Endpoints.Single(e => e.Id == "high").Enabled);
        manager.SetEnabled("high", false);
        Assert.Equal([false], observed);
        Assert.True(manager.SetEnabled("high", false));
        Assert.False(manager.SetEnabled("nope", true));
        manager.SetEnabled("high", true);
        Assert.True(manager.SetEnabled("high", true));

        Assert.Equal([false, true], observed);
        Assert.Equal("high", manager.ResolveEndpoint(null).Id);
    }

    [Fact]
    public void SetEnabled_UnknownId_ReturnsFalse()
    {
        var manager = CreateRoutingManager();
        Assert.False(manager.SetEnabled("nope", false));
        Assert.False(manager.SetEnabled("nope", true));
    }

    [Fact]
    public void SetEnabled_AllDisabled_ResolveThrows()
    {
        var manager = CreateRoutingManager();
        manager.SetEnabled("high", false);
        manager.SetEnabled("low", false);

        Assert.Throws<InvalidOperationException>(() => manager.ResolveEndpoint(null));
    }

    [Fact]
    public void TryResolveFromAllowed_SkipsDisabled()
    {
        var manager = CreateRoutingManager();
        manager.SetEnabled("high", false);

        // Единственный разрешённый выключен — джоба ждёт (null), а не падает.
        Assert.Null(manager.TryResolveFromAllowed(["high"], 0));
        Assert.NotNull(manager.TryResolveFromAllowed(["high", "low"], 0));
    }

    [Fact]
    public void UpdateEndpoint_DoesNotReEnable()
    {
        var manager = CreateRoutingManager();
        manager.SetEnabled("high", false);

        // Правка сервера из формы настроек не должна молча включать выключенный.
        Assert.True(manager.UpdateEndpoint("high", "http://high/v1", "m", 4, 10));
        Assert.False(manager.Endpoints.First(e => e.Id == "high").Enabled);
        Assert.Equal("low", manager.ResolveEndpoint(null).Id);
    }

    [Fact]
    public void IsEndpointDisabled_ReflectsFlagAndMissing()
    {
        var manager = CreateRoutingManager();
        Assert.False(manager.IsEndpointDisabled("high"));

        manager.SetEnabled("high", false);
        Assert.True(manager.IsEndpointDisabled("high"));

        // Отсутствующий endpoint — не «выключен» (для миграции хода это разные случаи).
        Assert.False(manager.IsEndpointDisabled("nope"));
    }

    // — Supervisor: пиннинг и спавн —

    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_servertoggle_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly JsonFileStore _fileStore;
    private readonly FileAgentStore _agentStore;
    private readonly FileEventLog _events;
    private readonly KanbanService _kanban;
    private readonly InMemoryToolRegistry _tools = new();
    private readonly ScriptedLlmClient _llm = new();
    private readonly SlotManager _slots;

    public ServerToggleTests()
    {
        _fileStore = new JsonFileStore(_root);
        _agentStore = new FileAgentStore(_fileStore);
        _events = new FileEventLog(_fileStore);
        _kanban = new KanbanService(new JsonTaskBoard(_fileStore), _events);
        _slots = new SlotManager(
            [
                new ServerEndpoint { Id = "a", BaseUrl = "http://a/v1", Priority = 10 },
                new ServerEndpoint { Id = "b", BaseUrl = "http://b/v1", Priority = 5 },
            ],
            _ => _llm);
    }

    private AgentSupervisor CreateSupervisor()
    {
        var supervisor = new AgentSupervisor(_tools, _events, _kanban, _slots, _agentStore);
        supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
        return supervisor;
    }

    private List<DomainEvent> EventsOfType(string type) =>
        _events.Read().Where(e => e.Type == type).ToList();

    [Fact]
    public void SetServerPreference_DisabledEndpoint_ThrowsWithoutMutation()
    {
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "W-1");
        _slots.SetEnabled("b", false);

        Assert.Throws<InvalidOperationException>(() => supervisor.SetServerPreference(id, ["b"]));
        Assert.Null(supervisor.GetSession(id).Agent.ServerPreference);
        Assert.Empty(EventsOfType("agent.server_pinned"));
    }

    [Fact]
    public void Spawn_DisabledServer_Throws()
    {
        var supervisor = CreateSupervisor();
        _slots.SetEnabled("b", false);

        Assert.Throws<InvalidOperationException>(
            () => supervisor.Spawn("worker", "W-1", serverPreference: ["b"]));
    }

    [Fact]
    public async Task MidTurn_ServerDisabled_StaysOnCurrent_NoAutoFallback()
    {
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "W-1", serverPreference: ["a"]);
        _tools.Register(new DisableServerTool(_slots, "a"));

        // Шаг 1 на «a»: тулза выключает сервер посреди хода. Явный список —
        // ограничение: ход НЕ падает на авто-выбор («b»), остаётся на «a».
        _llm.EnqueueToolCall("disable_server", "{}");
        _llm.EnqueueText("Ответ с A");

        await supervisor.RunTurnAsync(id);

        Assert.Equal("a", supervisor.GetSession(id).LastServerId);
        // Список СОХРАНЁН: при повторном включении «a» чат вернётся на него.
        Assert.Equal("a", supervisor.GetSession(id).Agent.ServerPreference!.Single());
    }

    /// <summary>Тестовая тулза: выключает сервер посреди хода (SERVER_TOGGLE).</summary>
    private sealed class DisableServerTool : ITool
    {
        private readonly SlotManager _slots;
        private readonly string _id;

        public DisableServerTool(SlotManager slots, string id)
        {
            _slots = slots;
            _id = id;
        }

        public ToolDefinition Definition { get; } = new()
        {
            Name = "disable_server",
            Description = "Тест: выключить сервер из маршрутизации.",
        };

        public Task<string> ExecuteAsync(
            string argumentsJson,
            ToolContext context,
            CancellationToken cancellationToken = default)
        {
            _slots.SetEnabled(_id, false);
            return Task.FromResult($"Сервер {_id} выключен");
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }
}