using System.Runtime.CompilerServices;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Background;
using Shoggoth.Core.Events;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Notifications;
using Shoggoth.Core.Projects;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Todo;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// ProjectRegistry (PROJECTS.md, волна 2): загрузка/создание/переключение/
/// переименование/удаление проектов, резолв «агент → проект», бустрап
/// директоров, пауза/возобновление wake-циклов.
/// </summary>
public class ProjectRegistryTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_registry_" + Guid.NewGuid().ToString("N")[..8]);

    private readonly ScriptedLlmClient _llm = new();

    /// <summary>LLM контейнеров фикстуры (подменяется тестами гонки).</summary>
    private ILlmClient _containerLlm = null!;

    /// <summary>Килл-хук фоновых процессов контейнеров (тест очистки DeleteAsync).</summary>
    private Func<int>? _killBackground;

    /// <summary>Килл-хук сирот с потерянным реестром (тест очистки DeleteAsync).</summary>
    private Func<IReadOnlyList<string>, Task<int>>? _killOrphans;

    private readonly JsonProjectStore _projectStore;
    private readonly ProjectRegistry _registry;

    public ProjectRegistryTests()
    {
        Directory.CreateDirectory(_root);
        _containerLlm = _llm;
        _projectStore = new JsonProjectStore(new JsonFileStore(_root));
        _registry = new ProjectRegistry(_projectStore, NewContainer);
    }

    public void Dispose()
    {
        foreach (var container in _registry.Containers)
        {
            container.Pause();
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_root, true);
        }
        catch (Exception)
        {
            // Уборка фикстуры — не критична.
        }
    }

    private ProjectContainer NewContainer(Project project)
    {
        var projectDir = Path.Combine(_root, "projects", project.Id);
        var workspaceDir = Path.Combine(_root, "workspaces", project.Id);

        var store = new JsonFileStore(projectDir);
        var events = new FileEventLog(store);
        var agents = new FileAgentStore(store);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => _containerLlm);
        var supervisor = new AgentSupervisor(new InMemoryToolRegistry(), events, slots, agents);
        supervisor.RegisterProfile(new AgentProfile { Id = DefaultProfiles.Director, Name = "Директор" });
        supervisor.RegisterProfile(new AgentProfile { Id = DefaultProfiles.Worker, Name = "Работник" });

        var backgroundQueue = new BackgroundJobQueue();
        var backgroundTypes = new BackgroundJobTypeRegistry();
        var backgroundRunner = new BackgroundJobRunner(backgroundQueue, backgroundTypes, new BackgroundJobOptions(), slots, events);

        return new ProjectContainer
        {
            Project = project,
            ProjectDir = projectDir,
            WorkspaceDir = workspaceDir,
            Events = events,
            Attention = new AttentionService(),
            Agents = agents,
            Supervisor = supervisor,
            Pinned = new PinnedFilesService(Path.Combine(projectDir, "pinned-files.json")),
            Todos = new TodoService(agents, events),
            Background = new BackgroundJobs(backgroundQueue, backgroundRunner, backgroundTypes, events),
            ToolRegistry = new InMemoryToolRegistry(),
            Files = new AgentFileService(supervisor, agents),
            ClosePersistence = () => store.Close(),
            KillBackgroundProcesses = _killBackground,
            KillOrphanedLockHolders = _killOrphans,
        };
    }

    private Project Seed(string id, string name, DateTimeOffset? lastActiveAt)
    {
        var project = new Project
        {
            Id = id,
            Name = name,
            NameSource = ProjectNameSource.User,
            Status = ProjectStatus.Paused,
            CreatedAt = DateTimeOffset.UtcNow,
            LastActiveAt = lastActiveAt,
        };
        _projectStore.Save(project);
        return project;
    }

    [Fact]
    public void LoadAll_EmptyStore_ZeroContainers()
    {
        Assert.Equal(0, _registry.LoadAll());
        Assert.Null(_registry.Active);
    }

    [Fact]
    public void LoadAll_SelectsActiveByLastActiveAt_PersistsStatuses()
    {
        Seed("aaaa1111", "Старый", DateTimeOffset.UtcNow.AddHours(-2));
        Seed("bbbb2222", "Свежий", DateTimeOffset.UtcNow.AddHours(-1));

        Assert.Equal(2, _registry.LoadAll());

        Assert.Equal("bbbb2222", _registry.Active!.Project.Id);
        Assert.Equal(ProjectStatus.Active, _registry.Active.Project.Status);
        var paused = _registry.Containers.Single(c => c.Project.Id == "aaaa1111");
        Assert.Equal(ProjectStatus.Paused, paused.Project.Status);

        // Статусы зафиксированы в индексе (перезагрузка видит то же).
        var reloaded = new ProjectRegistry(_projectStore, NewContainer);
        reloaded.LoadAll();
        Assert.Equal("bbbb2222", reloaded.Active!.Project.Id);
    }

    [Fact]
    public async Task LoadAll_PausesInactiveProject_TurnRejected()
    {
        // #145: при первичной загрузке НЕактивные проекты ставятся на паузу —
        // их supervisor не проводит ходы. Иначе продолжение после ребилда
        // (ContinueAfterRebuildAsync) или прямой ход разбудили бы агентов
        // спящего проекта: SetActive паузит лишь прежний активный, а при
        // загрузке не паузит никто.
        Seed("aaaa1111", "А", DateTimeOffset.UtcNow.AddHours(-2));
        Seed("bbbb2222", "Б", DateTimeOffset.UtcNow.AddHours(-1));

        _registry.LoadAll(); // активен Б, А — на паузе

        var a = _registry.Containers.Single(c => c.Project.Id == "aaaa1111");
        var agentId = a.Supervisor.Spawn(DefaultProfiles.Worker, "Воркер");
        _llm.EnqueueText("не должен выполниться");

        var outcome = await a.Supervisor.RunTurnAsync(agentId);

        Assert.True(outcome.Canceled); // приостановленный проект — ход отклонён
        Assert.Empty(_llm.Requests);   // запроса к модели нет
    }

    [Fact]
    public void Create_SpawnsDirector_BecomesActive()
    {
        Seed("aaaa1111", "Первый", DateTimeOffset.UtcNow.AddHours(-1));
        _registry.LoadAll();
        _registry.StartActiveWakeLoop(); // как на старте хоста: wake-цикл активен

        var created = _registry.Create("Второй");

        Assert.NotNull(created.Supervisor.DirectorId);
        Assert.Equal(created.Project.Id, _registry.Active!.Project.Id);
        Assert.Equal(ProjectNameSource.User, created.Project.NameSource);

        // Предыдущий активный — на паузе.
        var previous = _registry.Containers.Single(c => c.Project.Id == "aaaa1111");
        Assert.Equal(ProjectStatus.Paused, previous.Project.Status);
        Assert.False(previous.WakeLoopRunning);
        Assert.True(created.WakeLoopRunning);
    }

    [Fact]
    public void Create_EmptyName_ProvisionalPending()
    {
        Seed("aaaa1111", "Первый", DateTimeOffset.UtcNow);
        _registry.LoadAll();

        var created = _registry.Create(null);

        Assert.Equal("Проект 2", created.Project.Name);
        Assert.Equal(ProjectNameSource.Pending, created.Project.NameSource);
    }

    [Fact]
    public async Task Create_ProvisionalName_AfterDelete_NoDuplicate()
    {
        // Регресс: «Проект 1», «Проект 2» → удалить первый → счётчик по
        // количеству дал бы снова «Проект 2» (дубль в сайдбаре). Берём
        // первый свободный N.
        Seed("aaaa1111", "Проект 1", DateTimeOffset.UtcNow.AddHours(-2));
        Seed("bbbb2222", "Проект 2", DateTimeOffset.UtcNow.AddHours(-1));
        _registry.LoadAll();

        await _registry.DeleteAsync("aaaa1111");
        var created = _registry.Create(null);

        Assert.Equal("Проект 3", created.Project.Name);
        Assert.DoesNotContain(
            created.Project.Name,
            _registry.Containers.Where(c => c.Project.Id != created.Project.Id)
                .Select(c => c.Project.Name));
    }

    [Fact]
    public void Create_PersistsToStore()
    {
        var created = _registry.Create("Новый");

        var reloaded = new ProjectRegistry(_projectStore, NewContainer);
        reloaded.LoadAll();
        var found = reloaded.Active;
        Assert.NotNull(found);
        Assert.Equal(created.Project.Id, found!.Project.Id);
        Assert.Equal("Новый", found.Project.Name);
    }

    [Fact]
    public void SetActive_PausesPrevious_ResumesNext()
    {
        Seed("aaaa1111", "А", DateTimeOffset.UtcNow.AddHours(-2));
        Seed("bbbb2222", "Б", DateTimeOffset.UtcNow.AddHours(-1));
        _registry.LoadAll(); // активен Б
        _registry.StartActiveWakeLoop();

        Assert.True(_registry.SetActive("aaaa1111"));

        var a = _registry.Containers.Single(c => c.Project.Id == "aaaa1111");
        var b = _registry.Containers.Single(c => c.Project.Id == "bbbb2222");
        Assert.True(a.WakeLoopRunning);
        Assert.False(b.WakeLoopRunning);
        Assert.Equal(ProjectStatus.Active, a.Project.Status);
        Assert.Equal(ProjectStatus.Paused, b.Project.Status);

        Assert.False(_registry.SetActive("нет-такого"));
    }

    [Fact]
    public async Task Delete_RemovesData_SwitchesActive()
    {
        Seed("aaaa1111", "А", DateTimeOffset.UtcNow.AddHours(-2));
        Seed("bbbb2222", "Б", DateTimeOffset.UtcNow.AddHours(-1));
        _registry.LoadAll(); // активен Б

        var a = _registry.Containers.Single(c => c.Project.Id == "aaaa1111");

        // Данные проекта на диске (каталоги ленивые — создаём явно).
        Directory.CreateDirectory(a.ProjectDir);
        File.WriteAllText(Path.Combine(a.ProjectDir, "marker.txt"), "x");
        Directory.CreateDirectory(a.WorkspaceDir);

        Assert.True(await _registry.DeleteAsync("aaaa1111"));

        Assert.False(Directory.Exists(a.ProjectDir));
        Assert.False(Directory.Exists(a.WorkspaceDir));
        Assert.Null(_projectStore.Find("aaaa1111"));
        Assert.Equal("bbbb2222", _registry.Active!.Project.Id);
        Assert.Single(_registry.Containers);

        Assert.False(await _registry.DeleteAsync("aaaa1111"));
    }

    [Fact]
    public async Task Delete_LastProject_ActiveNull()
    {
        Seed("aaaa1111", "А", DateTimeOffset.UtcNow);
        _registry.LoadAll();

        Assert.True(await _registry.DeleteAsync("aaaa1111"));

        Assert.Null(_registry.Active);
        Assert.Empty(_registry.Containers);
    }

    [Fact]
    public async Task Delete_KillsBackgroundProcesses_BeforeCatalogs()
    {
        // Регресс (IOException при удалении проекта): живой detach/PTY-процесс
        // держит хендл на detach/*.log в каталоге проекта — Directory.Delete
        // падал бы «файл используется другим процессом». DeleteAsync обязан
        // дёрнуть килл-хук ДО удаления каталогов.
        var killCalled = false;
        _killBackground = () => { killCalled = true; return 0; };

        Seed("aaaa1111", "А", DateTimeOffset.UtcNow);
        _registry.LoadAll();
        var container = _registry.Active!;
        Directory.CreateDirectory(container.ProjectDir);

        Assert.True(await _registry.DeleteAsync("aaaa1111"));
        Assert.True(killCalled);
    }

    [Fact]
    public async Task Delete_KillsOrphanedLockHolders_ByDetachedLogPaths()
    {
        // Регресс (IOException при удалении «на повтор»): processes.json мог быть
        // уничтожен полудалением каталога, и после рестарта хоста живой detach-
        // обёртка — сирота, менеджер о ней не знает. DeleteAsync обязан сканировать
        // ОС по путям логов detach-каталогов проекта (хук KillOrphanedLockHolders).
        IReadOnlyList<string>? seenPaths = null;
        _killOrphans = paths => { seenPaths = paths; return Task.FromResult(0); };

        Seed("aaaa1111", "А", DateTimeOffset.UtcNow);
        _registry.LoadAll();
        var container = _registry.Active!;
        var detachDir = Path.Combine(container.ProjectDir, "agents", "aaaa1111", "detach");
        Directory.CreateDirectory(detachDir);
        File.WriteAllText(Path.Combine(detachDir, "detach_20261220-135702_46de9932.log"), "x");
        File.WriteAllText(Path.Combine(container.ProjectDir, "agents", "aaaa1111", "state.json"), "{}");

        Assert.True(await _registry.DeleteAsync("aaaa1111"));

        Assert.NotNull(seenPaths);
        Assert.Contains(seenPaths!, p => p.EndsWith("detach_20261220-135702_46de9932.log"));
        Assert.DoesNotContain(seenPaths!, p => p.EndsWith("state.json"));
    }

    [Fact]
    public async Task Delete_WhileTurnRunning_NoZombieDirectory()
    {
        // Регресс гонки: Pause лишь ЗАПРАШИВАЕТ отмену ходов, их finally
        // дописывает персистентность. Удаление каталогов до завершения хода
        // восставило бы их записью (AtomicFile/AppendText создают каталог).
        // DeleteAsync должен: дождаться затихания хода → закрыть
        // персистентность → удалить каталоги.
        _containerLlm = new BlockingLlmClient();

        Seed("aaaa1111", "А", DateTimeOffset.UtcNow);
        _registry.LoadAll();
        var container = _registry.Active!;

        var agentId = container.Supervisor.Spawn(DefaultProfiles.Worker, "Воркер");
        var turnTask = container.Supervisor.RunTurnAsync(agentId);

        // Ждём, пока ход реально стартовал (иначе удалим до гонки).
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!container.Supervisor.GetSession(agentId).Running
               && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.True(container.Supervisor.GetSession(agentId).Running);

        // Удаляем проект, ПОКА ход идёт: DeleteAsync сам дождётся хода
        // (его Pause отменит блокирующий LLM) и удалит каталоги.
        Assert.True(await _registry.DeleteAsync("aaaa1111"));
        await turnTask;

        Assert.False(Directory.Exists(container.ProjectDir),
            "каталог удалённого проекта восстал из-за персиста хода");
        Assert.False(Directory.Exists(container.WorkspaceDir));
    }

    /// <summary>LLM, который висит до отмены — окно гонки для теста удаления.</summary>
    private sealed class BlockingLlmClient : ILlmClient
    {
        public async IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            yield break;
        }
    }

    [Fact]
    public void FindByAgent_ResolvesContainer()
    {
        var created = _registry.Create("Проект");
        var agentId = created.Supervisor.Spawn(DefaultProfiles.Worker, "Воркер");

        Assert.Equal(created.Project.Id, _registry.FindByAgent(agentId)!.Project.Id);
        Assert.Null(_registry.FindByAgent(new AgentId("zzzz9999")));
    }

    [Fact]
    public void Rename_SetsUserSource()
    {
        var created = _registry.Create("");
        Assert.Equal(ProjectNameSource.Pending, created.Project.NameSource);

        Assert.True(_registry.Rename(created.Project.Id, "Мой проект"));

        Assert.Equal("Мой проект", created.Project.Name);
        Assert.Equal(ProjectNameSource.User, created.Project.NameSource);
        Assert.False(_registry.Rename("нет-такого", "x"));
    }

    [Fact]
    public void SetWorkDir_SetsAndPersists()
    {
        var created = _registry.Create("");
        var dir = Path.Combine(_root, "project-folder");
        Directory.CreateDirectory(dir);

        Assert.True(_registry.SetWorkDir(created.Project.Id, dir));
        Assert.Equal(Path.GetFullPath(dir), created.Project.WorkDir);

        // Персист: перечитывание из стора даёт ту же папку (проект — источник
        // истины для промпта и WorkDir агентов по умолчанию).
        var reloaded = _projectStore.Find(created.Project.Id);
        Assert.Equal(Path.GetFullPath(dir), reloaded?.WorkDir);
    }

    [Fact]
    public void SetWorkDir_ThrowsOnNonExistentFolder()
    {
        var created = _registry.Create("");
        var missing = Path.Combine(_root, "no-such-folder");

        // Битый путь — честная ошибка, проект не мутируется (тулза/UI не создают
        // папки: осознанный выбор владельца/директора).
        Assert.Throws<InvalidOperationException>(
            () => _registry.SetWorkDir(created.Project.Id, missing));
        Assert.Null(created.Project.WorkDir);
    }

    [Fact]
    public void SetWorkDir_EmptyClears()
    {
        var created = _registry.Create("");
        var dir = Path.Combine(_root, "project-folder");
        Directory.CreateDirectory(dir);
        _registry.SetWorkDir(created.Project.Id, dir);

        // Пустая строка снимает папку (агент без явного set_workdir вернётся к
        // «нет рабочей директории»).
        _registry.SetWorkDir(created.Project.Id, "");
        Assert.Null(created.Project.WorkDir);
    }

    [Fact]
    public void SetWorkDir_UnknownProject_ReturnsFalse()
    {
        Assert.False(_registry.SetWorkDir("нет-такого", _root));
    }

    [Fact]
    public void SetWorkDir_SaveFails_PostsErrorNotification_MemoryStaysChanged()
    {
        // #122: сбой записи project.json → красное сообщение на доске. Память —
        // основной стейт, диск — лишь сериализация: отката нет (WorkDir уже
        // изменён в живом объекте), и результат тулзы от сбоя диска НЕ зависит —
        // SetWorkDir возвращает true (рантайм — источник истины), юзер честно
        // оповещён о провале персиста, запись повторится при следующей мутации
        // или в FlushAll на выключении.
        var store = new ThrowingProjectStore(_projectStore);
        var registry = new ProjectRegistry(store, NewContainer);
        var created = registry.Create("");
        var dir = Path.Combine(_root, "folder-122");
        Directory.CreateDirectory(dir);

        var notifications = new NotificationService();
        registry.Notifications = notifications;

        store.FailNextSave = true;
        // Сбой диска не влияет на результат: изменение применено в памяти.
        Assert.True(registry.SetWorkDir(created.Project.Id, dir));

        // Отката нет: память (основной стейт) держит новый путь.
        Assert.Equal(Path.GetFullPath(dir), created.Project.WorkDir);
        // Красное сообщение на доске.
        var error = Assert.Single(notifications.Items,
            i => i.Severity == NotificationSeverity.Error);
        Assert.Contains("Не удалось сохранить", error.Text);
    }

    /// <summary>
    /// #122: обёртка стора, бросающая IOException при следующем Save (эмуляция
    /// отказа диска). Остальные методы делегирует внутреннему хранилищу.
    /// </summary>
    private sealed class ThrowingProjectStore : IProjectStore
    {
        private readonly IProjectStore _inner;
        public bool FailNextSave { get; set; }
        public ThrowingProjectStore(IProjectStore inner) => _inner = inner;
        public IReadOnlyList<Project> LoadAll() => _inner.LoadAll();
        public Project? Find(string projectId) => _inner.Find(projectId);
        public bool Delete(string projectId) => _inner.Delete(projectId);
        public void Save(Project project)
        {
            if (FailNextSave)
            {
                FailNextSave = false;
                throw new IOException("диск кончился");
            }

            _inner.Save(project);
        }
    }

    [Fact]
    public void Create_WithWorkDir_SetsFolder()
    {
        // Папка при создании проекта (диалог «Новый проект»): корень задаётся
        // сразу, персистится в project.json.
        var dir = Path.Combine(_root, "create-folder");
        Directory.CreateDirectory(dir);

        var created = _registry.Create("Мой проект", dir);

        Assert.Equal(Path.GetFullPath(dir), created.Project.WorkDir);
        var reloaded = _projectStore.Find(created.Project.Id);
        Assert.Equal(Path.GetFullPath(dir), reloaded?.WorkDir);
    }

    [Fact]
    public void Create_WithBadWorkDir_Throws_NoProjectCreated()
    {
        // Битый путь — проект НЕ создаётся (валидация до фабрики/индекса).
        var missing = Path.Combine(_root, "no-such");
        var countBefore = _registry.Containers.Count;

        Assert.Throws<InvalidOperationException>(() => _registry.Create("x", missing));
        Assert.Equal(countBefore, _registry.Containers.Count);
    }

    [Fact]
    public void EnsureDirectors_SpawnsMissing()
    {
        Seed("aaaa1111", "А", DateTimeOffset.UtcNow);
        _registry.LoadAll();

        _registry.EnsureDirectors();

        foreach (var container in _registry.Containers)
        {
            Assert.NotNull(container.Supervisor.DirectorId);
        }
    }
}
