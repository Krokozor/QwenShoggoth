using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Management;
using Shoggoth.Core.Workflows;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// TEAM_SETUP волна 1 (домен): ручное редактирование графа — переименование,
/// оверрайд промпта, локи, репарентинг (с защитой от циклов), тулза kill_agent
/// против залоченных, хранилище/валидация/применение воркфлоу.
/// </summary>
public class TeamSetupTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_team_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FileAgentStore _agentStore;
    private readonly AgentSupervisor _supervisor;

    public TeamSetupTests()
    {
        var store = new JsonFileStore(_root);
        _agentStore = new FileAgentStore(store);
        var events = new FileEventLog(store);
        var kanban = new KanbanService(new JsonTaskBoard(store), events);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => new ScriptedLlmClient());
        _supervisor = new AgentSupervisor(
            new InMemoryToolRegistry(), events, kanban, slots, _agentStore);

        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "director", Name = "Director", SystemPrompt = "Директор.",
            Role = AgentRole.Director,
        });
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "manager", Name = "Manager", SystemPrompt = "Менеджер.",
            Role = AgentRole.Manager,
        });
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker", Name = "Worker", SystemPrompt = "Исполнитель.",
            Role = AgentRole.Worker,
        });
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }

    private static ToolContext NewContext() => new() { AgentId = AgentId.New() };

    // — Rename ————————————————————————————————————————————————————————————

    [Fact]
    public void Rename_ChangesName_AndPersists()
    {
        var id = _supervisor.Spawn("worker", "Старое");

        Assert.True(_supervisor.Rename(id, "Новое имя"));
        Assert.Equal("Новое имя", _supervisor.GetSession(id).Agent.Name);

        var record = _agentStore.LoadState(id.Value);
        Assert.NotNull(record);
        Assert.Equal("Новое имя", record!.Name);
    }

    [Fact]
    public void Rename_EmptyName_ReturnsFalse()
    {
        var id = _supervisor.Spawn("worker", "Имя");
        Assert.False(_supervisor.Rename(id, "   "));
        Assert.Equal("Имя", _supervisor.GetSession(id).Agent.Name);
    }

    [Fact]
    public void Rename_UnknownAgent_ReturnsFalse()
    {
        Assert.False(_supervisor.Rename(AgentId.New(), "X"));
    }

    // — SetLocked —————————————————————————————————————————————————————————

    [Fact]
    public void SetLocked_Toggles_AndPersists()
    {
        var id = _supervisor.Spawn("worker", "Wrk");
        Assert.False(_supervisor.GetSession(id).Agent.Locked);

        Assert.True(_supervisor.SetLocked(id, true));
        Assert.True(_supervisor.GetSession(id).Agent.Locked);
        Assert.True(_agentStore.LoadState(id.Value)!.Locked);

        Assert.True(_supervisor.SetLocked(id, false));
        Assert.False(_supervisor.GetSession(id).Agent.Locked);
    }

    // — kill_agent против залоченных ——————————————————————————————————————

    [Fact]
    public async Task KillAgentTool_LockedAgent_Rejected()
    {
        var id = _supervisor.Spawn("worker", "Важный", locked: true);
        var tool = new KillAgentTool(_supervisor);

        var result = await tool.ExecuteAsync("{\"agent\":\"Важный\"}", NewContext());

        Assert.StartsWith("Error", result);
        Assert.Contains("залочен", result);
        Assert.True(_supervisor.IsAgentAlive(id)); // не убит
    }

    [Fact]
    public async Task KillAgentTool_UnlockedAgent_Killed()
    {
        var id = _supervisor.Spawn("worker", "Обычный");
        var tool = new KillAgentTool(_supervisor);

        var result = await tool.ExecuteAsync("{\"agent\":\"Обычный\"}", NewContext());

        Assert.Contains("убит", result);
        Assert.False(_supervisor.IsAgentAlive(id));
    }

    // — SystemPromptOverride при спавне ———————————————————————————————————

    [Fact]
    public void Spawn_WithPromptOverride_UsesOverrideAsSystemMessage()
    {
        var id = _supervisor.Spawn(
            "worker", "Кастом", systemPromptOverride: "Ты — специфичный агент.");

        var session = _supervisor.GetSession(id);
        var system = Assert.Single(session.Conversation);
        Assert.Equal(ChatRole.System, system.Role);
        Assert.Equal("Ты — специфичный агент.", system.Content);
        Assert.Equal("Ты — специфичный агент.", session.Agent.SystemPromptOverride);
    }

    [Fact]
    public void Spawn_WithoutOverride_UsesProfilePrompt()
    {
        var id = _supervisor.Spawn("worker", "Обычный");
        var system = Assert.Single(_supervisor.GetSession(id).Conversation);
        Assert.Contains("Исполнитель", system.Content);
        Assert.Null(_supervisor.GetSession(id).Agent.SystemPromptOverride);
    }

    // — SetSystemPromptOverride на живом агенте ———————————————————————————

    [Fact]
    public void SetSystemPromptOverride_RewritesSystemMessage_AndPersists()
    {
        var id = _supervisor.Spawn("worker", "Wrk");

        Assert.True(_supervisor.SetSystemPromptOverride(id, "Новый промпт."));

        var session = _supervisor.GetSession(id);
        var system = session.Conversation.First(m => m.Role == ChatRole.System);
        Assert.Equal("Новый промпт.", system.Content);
        Assert.Equal("Новый промпт.", session.Agent.SystemPromptOverride);
        Assert.Equal("Новый промпт.", _agentStore.LoadState(id.Value)!.SystemPromptOverride);
    }

    [Fact]
    public void SetSystemPromptOverride_Null_RevertsToProfilePrompt()
    {
        var id = _supervisor.Spawn("worker", "Wrk", systemPromptOverride: "Кастом.");
        Assert.Equal("Кастом.", _supervisor.GetSession(id)
            .Conversation.First(m => m.Role == ChatRole.System).Content);

        Assert.True(_supervisor.SetSystemPromptOverride(id, null));

        var system = _supervisor.GetSession(id)
            .Conversation.First(m => m.Role == ChatRole.System);
        Assert.Contains("Исполнитель", system.Content); // промпт профиля
        Assert.Null(_supervisor.GetSession(id).Agent.SystemPromptOverride);
    }

    [Fact]
    public void SetSystemPromptOverride_InsertsWhenNoSystemMessage()
    {
        // Агент с пустым промптом профиля: system-сообщения нет.
        _supervisor.RegisterProfile(new AgentProfile { Id = "blank", Name = "Blank" });
        var id = _supervisor.Spawn("blank", "Пустой");
        Assert.DoesNotContain(
            _supervisor.GetSession(id).Conversation, m => m.Role == ChatRole.System);

        Assert.True(_supervisor.SetSystemPromptOverride(id, "Вставленный промпт."));

        var session = _supervisor.GetSession(id);
        var system = Assert.Single(session.Conversation, m => m.Role == ChatRole.System);
        Assert.Equal("Вставленный промпт.", system.Content);
        Assert.Equal(0, session.Conversation.IndexOf(system)); // в начало
    }

    // — Reparent ——————————————————————————————————————————————————————————

    [Fact]
    public void Reparent_ChangesParent_AndPersists()
    {
        var a = _supervisor.Spawn("worker", "A");
        var b = _supervisor.Spawn("worker", "B");

        Assert.True(_supervisor.Reparent(a, b));
        Assert.Equal(b, _supervisor.GetSession(a).Agent.SpawnedBy);
        Assert.Equal(b.Value, _agentStore.LoadState(a.Value)!.SpawnedBy);
    }

    [Fact]
    public void Reparent_ToNull_MakesRoot()
    {
        var parent = _supervisor.Spawn("worker", "P");
        var child = _supervisor.Spawn("worker", "C", spawnedBy: parent, humanInitiated: true);
        Assert.Equal(parent, _supervisor.GetSession(child).Agent.SpawnedBy);

        Assert.True(_supervisor.Reparent(child, null));
        Assert.Null(_supervisor.GetSession(child).Agent.SpawnedBy);
    }

    [Fact]
    public void Reparent_SelfParent_Throws()
    {
        var a = _supervisor.Spawn("worker", "A");
        Assert.Throws<InvalidOperationException>(() => _supervisor.Reparent(a, a));
    }

    [Fact]
    public void Reparent_UnknownParent_Throws()
    {
        var a = _supervisor.Spawn("worker", "A");
        Assert.Throws<InvalidOperationException>(() => _supervisor.Reparent(a, AgentId.New()));
    }

    [Fact]
    public void Reparent_DescendantParent_ThrowsCycle()
    {
        // A → B → C. Сделать родителя A = C нельзя: C потомок A → цикл.
        var a = _supervisor.Spawn("worker", "A");
        var b = _supervisor.Spawn("worker", "B", spawnedBy: a, humanInitiated: true);
        var c = _supervisor.Spawn("worker", "C", spawnedBy: b, humanInitiated: true);

        Assert.Throws<InvalidOperationException>(() => _supervisor.Reparent(a, c));

        // Валидный вариант: перенести C под новый независимый корень (цикла нет).
        var indep = _supervisor.Spawn("worker", "Indep");
        Assert.True(_supervisor.Reparent(c, indep));
        Assert.Equal(indep, _supervisor.GetSession(c).Agent.SpawnedBy);
    }

    [Fact]
    public void Reparent_UnknownAgent_ReturnsFalse()
    {
        Assert.False(_supervisor.Reparent(AgentId.New(), null));
    }

    // — humanInitiated обходит иерархию ролей —————————————————————————————

    [Fact]
    public void Spawn_HumanInitiated_WorkerUnderWorker_Allowed()
    {
        var w1 = _supervisor.Spawn("worker", "W1");

        // Агент-агент под агентом без флага — запрещено иерархией.
        Assert.Throws<InvalidOperationException>(
            () => _supervisor.Spawn("worker", "W3", spawnedBy: w1));

        // Человек (humanInitiated) — разрешено.
        var w3 = _supervisor.Spawn("worker", "W3", spawnedBy: w1, humanInitiated: true);
        Assert.True(_supervisor.IsAgentAlive(w3));
        Assert.Equal(w1, _supervisor.GetSession(w3).Agent.SpawnedBy);
    }

    // — WorkflowTemplate.Validate —————————————————————————————————————————

    private static WorkflowTemplate ValidTemplate() => new()
    {
        Id = "team",
        Name = "Команда",
        Profiles =
        [
            new AgentProfile { Id = "director", Name = "D", Role = AgentRole.Director },
            new AgentProfile { Id = "worker", Name = "W", Role = AgentRole.Worker },
        ],
        Agents =
        [
            new WorkflowAgentSpec { Key = "d", ProfileId = "director", Name = "Дир" },
            new WorkflowAgentSpec { Key = "w", ProfileId = "worker", Name = "Вор", ParentKey = "d" },
        ],
    };

    [Fact]
    public void Validate_ValidTemplate_NoErrors()
    {
        Assert.Empty(ValidTemplate().Validate());
    }

    [Fact]
    public void Validate_EmptyName_Error()
    {
        var t = ValidTemplate();
        t.Name = "";
        Assert.Contains(t.Validate(), e => e.Contains("имя"));
    }

    [Fact]
    public void Validate_NoAgents_Error()
    {
        var t = ValidTemplate();
        t.Agents.Clear();
        Assert.Contains(t.Validate(), e => e.Contains("нет ни одного"));
    }

    [Fact]
    public void Validate_DuplicateKey_Error()
    {
        var t = ValidTemplate();
        t.Agents.Add(new WorkflowAgentSpec { Key = "d", ProfileId = "worker" });
        Assert.Contains(t.Validate(), e => e.Contains("Дублирующийся"));
    }

    [Fact]
    public void Validate_MissingParent_Error()
    {
        var t = ValidTemplate();
        t.Agents[1].ParentKey = "ghost";
        Assert.Contains(t.Validate(), e => e.Contains("не найден"));
    }

    [Fact]
    public void Validate_Cycle_Error()
    {
        var t = new WorkflowTemplate
        {
            Id = "c",
            Name = "C",
            Profiles = [new AgentProfile { Id = "worker", Name = "W" }],
            Agents =
            [
                new WorkflowAgentSpec { Key = "a", ProfileId = "worker", ParentKey = "b" },
                new WorkflowAgentSpec { Key = "b", ProfileId = "worker", ParentKey = "a" },
            ],
        };
        Assert.Contains(t.Validate(), e => e.Contains("Цикл"));
    }

    [Fact]
    public void Validate_MissingProfile_Error()
    {
        var t = ValidTemplate();
        t.Agents[0].ProfileId = "nonexistent";
        Assert.Contains(t.Validate(), e => e.Contains("отсутствует в шаблоне"));
    }

    // — WorkflowStore round-trip ——————————————————————————————————————————

    [Fact]
    public void WorkflowStore_SaveLoadRoundTrip()
    {
        var dir = Path.Combine(_root, "workflows");
        var template = ValidTemplate();
        template.Id = "my-team";

        WorkflowStore.Save(dir, template);
        var loaded = WorkflowStore.Load(dir);

        var single = Assert.Single(loaded);
        Assert.Equal("my-team", single.Id);
        Assert.Equal("Команда", single.Name);
        Assert.Equal(2, single.Agents.Count);
        Assert.Equal(2, single.Profiles.Count);
        Assert.Equal("worker", single.Agents[1].ProfileId);
        Assert.Equal("d", single.Agents[1].ParentKey);

        // Читаемый вид версионируемых файлов (отступы — как у экспорта из UI).
        Assert.Contains(
            "\n", File.ReadAllText(Path.Combine(dir, "my-team.json")));
    }

    [Fact]
    public void WorkflowStore_InvalidId_Throws()
    {
        Assert.Throws<ArgumentException>(
            () => WorkflowStore.PathFor(_root, "../evil"));
    }

    [Fact]
    public void WorkflowStore_Delete_Removes()
    {
        var dir = Path.Combine(_root, "workflows2");
        var template = ValidTemplate();
        template.Id = "to-delete";
        WorkflowStore.Save(dir, template);

        Assert.True(WorkflowStore.Delete(dir, "to-delete"));
        Assert.Empty(WorkflowStore.Load(dir));
        Assert.False(WorkflowStore.Delete(dir, "to-delete"));
    }

    // — WorkflowService.Apply —————————————————————————————————————————————

    [Fact]
    public async Task Apply_ReplacesTeam_PreservesLocked_AsRoots()
    {
        // Текущая команда: директор D, воркеры W1/W2 (дети D), залоченный L (ребёнок D).
        var d = _supervisor.Spawn("director", "D");
        var w1 = _supervisor.Spawn("worker", "W1", spawnedBy: d, humanInitiated: true);
        var w2 = _supervisor.Spawn("worker", "W2", spawnedBy: d, humanInitiated: true);
        var l = _supervisor.Spawn("worker", "L", spawnedBy: d, humanInitiated: true, locked: true);

        var template = new WorkflowTemplate
        {
            Id = "new-team",
            Name = "Новая команда",
            Profiles =
            [
                new AgentProfile { Id = "director", Name = "D", Role = AgentRole.Director },
                new AgentProfile { Id = "worker", Name = "W", Role = AgentRole.Worker },
            ],
            Agents =
            [
                new WorkflowAgentSpec { Key = "nd", ProfileId = "director", Name = "ND" },
                new WorkflowAgentSpec { Key = "nw1", ProfileId = "worker", Name = "NW1", ParentKey = "nd" },
                new WorkflowAgentSpec { Key = "nw2", ProfileId = "worker", Name = "NW2", ParentKey = "nd" },
            ],
        };

        var service = new WorkflowService(_supervisor);
        var result = await service.ApplyAsync(template);

        Assert.Equal(3, result.Killed);      // D, W1, W2
        Assert.Equal(3, result.Spawned);     // ND, NW1, NW2
        Assert.Equal(1, result.PreservedLocked); // L

        // Старые нелокнуты мертва, залоченный жив.
        Assert.False(_supervisor.IsAgentAlive(d));
        Assert.False(_supervisor.IsAgentAlive(w1));
        Assert.False(_supervisor.IsAgentAlive(w2));
        Assert.True(_supervisor.IsAgentAlive(l));

        // Залоченный стал корнем.
        Assert.Null(_supervisor.GetSession(l).Agent.SpawnedBy);

        // Новая команда на месте, иерархия ND → NW1/NW2.
        var sessions = _supervisor.Sessions.ToList();
        Assert.Equal(4, sessions.Count); // ND, NW1, NW2, L
        var nd = sessions.Single(s => s.Agent.Name == "ND");
        var nw1 = sessions.Single(s => s.Agent.Name == "NW1");
        Assert.Equal(nd.Agent.Id, nw1.Agent.SpawnedBy);
    }

    [Fact]
    public async Task Apply_DirectorInTemplate_BecomesDirector()
    {
        var oldDir = _supervisor.Spawn("director", "OldDir");

        var template = new WorkflowTemplate
        {
            Id = "t",
            Name = "T",
            Profiles = [new AgentProfile { Id = "director", Name = "D", Role = AgentRole.Director }],
            Agents = [new WorkflowAgentSpec { Key = "d", ProfileId = "director", Name = "NewDir" }],
        };

        var service = new WorkflowService(_supervisor);
        await service.ApplyAsync(template);

        Assert.False(_supervisor.IsAgentAlive(oldDir));
        Assert.NotNull(_supervisor.DirectorId);
        Assert.Equal("NewDir", _supervisor.GetSession(_supervisor.DirectorId!.Value).Agent.Name);
    }

    [Fact]
    public async Task Apply_NoDirectorInTemplate_DirectorIdNull()
    {
        var oldDir = _supervisor.Spawn("director", "OldDir");

        var template = new WorkflowTemplate
        {
            Id = "t",
            Name = "T",
            Profiles = [new AgentProfile { Id = "worker", Name = "W", Role = AgentRole.Worker }],
            Agents = [new WorkflowAgentSpec { Key = "w", ProfileId = "worker", Name = "OnlyWorker" }],
        };

        var service = new WorkflowService(_supervisor);
        await service.ApplyAsync(template);

        Assert.False(_supervisor.IsAgentAlive(oldDir));
        Assert.Null(_supervisor.DirectorId); // «чатбот-команда»: отчёты юзеру
    }

    [Fact]
    public async Task Apply_InvalidTemplate_Throws()
    {
        var template = ValidTemplate();
        template.Name = ""; // невалидно
        var service = new WorkflowService(_supervisor);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApplyAsync(template));
    }

    [Fact]
    public async Task Apply_AppliesPromptOverrideAndLock()
    {
        var template = new WorkflowTemplate
        {
            Id = "t",
            Name = "T",
            Profiles = [new AgentProfile { Id = "worker", Name = "W", Role = AgentRole.Worker }],
            Agents =
            [
                new WorkflowAgentSpec
                {
                    Key = "w", ProfileId = "worker", Name = "Custom",
                    SystemPrompt = "Уникальный промпт.", Locked = true,
                },
            ],
        };

        var service = new WorkflowService(_supervisor);
        await service.ApplyAsync(template);

        var session = _supervisor.Sessions.Single(s => s.Agent.Name == "Custom");
        Assert.True(session.Agent.Locked);
        var system = session.Conversation.First(m => m.Role == ChatRole.System);
        Assert.Equal("Уникальный промпт.", system.Content);
    }

    // — WorkflowSerializer (граф → шаблон → применение) ————————————————————

    [Fact]
    public void WorkflowSerializer_CapturesGraph()
    {
        var dir = _supervisor.Spawn("director", "Dir");
        _supervisor.Spawn("worker", "W1", spawnedBy: dir, humanInitiated: true);
        _supervisor.Spawn("worker", "W2", spawnedBy: dir, humanInitiated: true, locked: true);

        var template = WorkflowSerializer.FromGraph(_supervisor, "TestTeam", "test-team");

        Assert.Equal("TestTeam", template.Name);
        Assert.Equal("test-team", template.Id);
        Assert.Equal(3, template.Agents.Count);
        Assert.Empty(template.Validate()); // шаблон валиден

        var dirSpec = template.Agents.Single(a => a.Name == "Dir");
        Assert.Null(dirSpec.ParentKey);
        Assert.Equal("director", dirSpec.ProfileId);

        var w1Spec = template.Agents.Single(a => a.Name == "W1");
        Assert.Equal(dir.Value, w1Spec.ParentKey);

        var w2Spec = template.Agents.Single(a => a.Name == "W2");
        Assert.True(w2Spec.Locked);

        // Снапшоты используемых профилей (шаблон самодостаточен).
        Assert.Contains(template.Profiles, p => p.Id == "director");
        Assert.Contains(template.Profiles, p => p.Id == "worker");
    }

    [Fact]
    public async Task WorkflowSerializer_RoundTrip_ReproducesTeam()
    {
        var dir = _supervisor.Spawn("director", "Dir");
        _supervisor.Spawn("worker", "W1", spawnedBy: dir, humanInitiated: true);

        var template = WorkflowSerializer.FromGraph(_supervisor, "RT", "rt");

        var service = new WorkflowService(_supervisor);
        var result = await service.ApplyAsync(template);

        Assert.Equal(2, result.Spawned);
        Assert.Equal(2, result.Killed); // старый Dir + W1

        var names = _supervisor.Sessions.Select(s => s.Agent.Name)
            .OrderBy(n => n, StringComparer.Ordinal).ToList();
        Assert.Equal(new[] { "Dir", "W1" }, names);

        // Иерархия сохранена: W1 — ребёнок Dir.
        var newDir = _supervisor.Sessions.Single(s => s.Agent.Name == "Dir");
        var newW1 = _supervisor.Sessions.Single(s => s.Agent.Name == "W1");
        Assert.Equal(newDir.Agent.Id, newW1.Agent.SpawnedBy);
    }

    [Fact]
    public async Task WorkflowSerializer_OrphanedSpawner_BecomesRoot()
    {
        // Агент со SpawnedBy на мёртвый id — в шаблоне становится корнем
        // (ParentKey=null), чтобы не ломать валидацию.
        var dir = _supervisor.Spawn("director", "Dir");
        _supervisor.Spawn("worker", "Orphan", spawnedBy: dir, humanInitiated: true);
        await _supervisor.Kill(dir); // директор мёртв, сирота остаётся с мёртвым спавнером

        var template = WorkflowSerializer.FromGraph(_supervisor, "T", "t");
        Assert.Empty(template.Validate());

        var orphanSpec = template.Agents.Single(a => a.Name == "Orphan");
        Assert.Null(orphanSpec.ParentKey); // спавнера нет в графе → корень
        Assert.Single(template.Agents);    // только сирота (директор мёртв)
    }

    // — SERVER_PREFERENCE в воркфлоу: валидация до мутаций —

    [Fact]
    public async Task Apply_LegacyProfileServerId_ValidatedBeforeMigration()
    {
        // Легаси-пин профиля мигрирует в список при RegisterProfile — валидация
        // должна поймать битый Id ДО миграции (иначе он попал бы в приоритеты).
        var template = new WorkflowTemplate
        {
            Id = "legacy-pin",
            Name = "Легаси-пин",
            Profiles = [new AgentProfile { Id = "worker", ServerId = "nope" }],
            Agents = [new WorkflowAgentSpec { Key = "w", ProfileId = "worker" }],
        };

        var service = new WorkflowService(_supervisor);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ApplyAsync(template));
        Assert.Contains("nope", error.Message);
    }
}