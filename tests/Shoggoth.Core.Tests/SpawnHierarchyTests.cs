using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Иерархия спавна по ролям (DESIGN.md §4.6): директор спавнит кого угодно,
/// менеджер — только воркеров, воркер — никого. Гвард живёт в
/// <see cref="AgentSupervisor.Spawn"/> (единая точка для тулз/API/бутстрапа);
/// spawnedBy=null (человек/бутстрап) не ограничен.
/// </summary>
public class SpawnHierarchyTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_spawn_hier_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly JsonFileStore _store;
    private readonly FileEventLog _events;
    private readonly KanbanService _kanban;
    private readonly InMemoryToolRegistry _tools = new();
    private readonly AgentSupervisor _supervisor;

    public SpawnHierarchyTests()
    {
        _store = new JsonFileStore(_root);
        _events = new FileEventLog(_store);
        _kanban = new KanbanService(new JsonTaskBoard(_store), _events);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => new ScriptedLlmClient());
        _supervisor = new AgentSupervisor(_tools, _events, _kanban, slots);

        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "director",
            Name = "Director",
            SystemPrompt = "Директор.",
            Role = AgentRole.Director,
        });
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "manager",
            Name = "Manager",
            SystemPrompt = "Менеджер.",
            Role = AgentRole.Manager,
        });
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Исполнитель.",
            Role = AgentRole.Worker,
        });
    }

    // — Матрица ролей (чистая логика CanSpawn) ————————————————————————

    [Theory]
    [InlineData(AgentRole.Director, AgentRole.Director, true)]
    [InlineData(AgentRole.Director, AgentRole.Manager, true)]
    [InlineData(AgentRole.Director, AgentRole.Worker, true)]
    [InlineData(AgentRole.Manager, AgentRole.Director, false)]
    [InlineData(AgentRole.Manager, AgentRole.Manager, false)]
    [InlineData(AgentRole.Manager, AgentRole.Worker, true)]
    [InlineData(AgentRole.Worker, AgentRole.Director, false)]
    [InlineData(AgentRole.Worker, AgentRole.Manager, false)]
    [InlineData(AgentRole.Worker, AgentRole.Worker, false)]
    public void CanSpawn_Matrix(AgentRole spawner, AgentRole target, bool expected)
    {
        Assert.Equal(expected, AgentSupervisor.CanSpawn(spawner, target));
    }

    // — Enforcement в Spawn ———————————————————————————————————————————

    [Fact]
    public void Director_CanSpawnAnyRole()
    {
        var dir = _supervisor.Spawn("director", "Dir-1");

        // Директор спавнит любого: и директора, и менеджера, и воркера.
        var dir2 = _supervisor.Spawn("director", "Dir-2", spawnedBy: dir);
        var mgr = _supervisor.Spawn("manager", "Mgr", spawnedBy: dir);
        var wrk = _supervisor.Spawn("worker", "Wrk", spawnedBy: dir);

        Assert.NotEqual(dir, dir2);
        Assert.NotEqual(dir, mgr);
        Assert.NotEqual(dir, wrk);
    }

    [Fact]
    public void Manager_CanSpawnWorkersOnly()
    {
        var dir = _supervisor.Spawn("director", "Dir");
        var mgr = _supervisor.Spawn("manager", "Mgr", spawnedBy: dir);

        // Воркер — можно.
        var wrk = _supervisor.Spawn("worker", "Wrk", spawnedBy: mgr);
        Assert.True(_supervisor.IsAgentAlive(wrk));

        // Менеджер и директор — нельзя.
        Assert.Throws<InvalidOperationException>(
            () => _supervisor.Spawn("manager", "Mgr2", spawnedBy: mgr));
        Assert.Throws<InvalidOperationException>(
            () => _supervisor.Spawn("director", "Dir2", spawnedBy: mgr));
    }

    [Fact]
    public void Worker_CannotSpawnAnyone()
    {
        var dir = _supervisor.Spawn("director", "Dir");
        var wrk = _supervisor.Spawn("worker", "Wrk", spawnedBy: dir);

        Assert.Throws<InvalidOperationException>(
            () => _supervisor.Spawn("worker", "Wrk2", spawnedBy: wrk));
        Assert.Throws<InvalidOperationException>(
            () => _supervisor.Spawn("manager", "Mgr", spawnedBy: wrk));
        Assert.Throws<InvalidOperationException>(
            () => _supervisor.Spawn("director", "Dir2", spawnedBy: wrk));
    }

    [Fact]
    public void HumanSpawn_Unrestricted_AnyProfile()
    {
        // spawnedBy=null — человек/бутстрап/API: иерархия не применяется.
        var dir = _supervisor.Spawn("director", "Dir");
        var mgr = _supervisor.Spawn("manager", "Mgr");
        var wrk = _supervisor.Spawn("worker", "Wrk");

        Assert.True(_supervisor.IsAgentAlive(dir));
        Assert.True(_supervisor.IsAgentAlive(mgr));
        Assert.True(_supervisor.IsAgentAlive(wrk));
    }

    [Fact]
    public void Spawn_UnknownSpawner_DoesNotBlock()
    {
        // Сессия спавнера не найдена — гонка «убили во время хода» или тестовый
        // вызов с фиктивным id. Гвард иерархии действует только для живых сессий;
        // здесь спавн не блокируется (сам спавненый агент ограничен своей ролью).
        var ghost = AgentId.New();
        var id = _supervisor.Spawn("worker", "Wrk", spawnedBy: ghost);
        Assert.True(_supervisor.IsAgentAlive(id));
    }

    // — Legacy-профили без явной роли (вывод из id) ———————————————————

    [Fact]
    public void LegacyProfile_NonDirectorId_InfersWorkerRole()
    {
        // Профиль без Role и id != "director" → Worker (наименьшие привилегии).
        var profile = new AgentProfile { Id = "legacy-worker", Name = "LW" };
        Assert.Equal(AgentRole.Worker, profile.EffectiveRole);
    }

    [Fact]
    public void LegacyProfile_DirectorIdExactly_InfersDirectorRole()
    {
        // Ровно id == "director" без Role → Director (обратная совместимость:
        // старый director.json без поля role продолжает спавнить).
        var profile = new AgentProfile { Id = "director", Name = "D" };
        Assert.Equal(AgentRole.Director, profile.EffectiveRole);
    }

    [Fact]
    public void ExplicitRole_OverridesIdInference()
    {
        // Явная роль важнее вывода из id: профиль с id "director", но Role=Manager.
        var profile = new AgentProfile { Id = "director", Name = "D", Role = AgentRole.Manager };
        Assert.Equal(AgentRole.Manager, profile.EffectiveRole);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* best effort */ }
    }
}