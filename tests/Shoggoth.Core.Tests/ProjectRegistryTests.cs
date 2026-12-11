using Shoggoth.Core.Agents;
using Shoggoth.Core.Background;
using Shoggoth.Core.Board;
using Shoggoth.Core.Git;
using Shoggoth.Core.Projects;
using Shoggoth.Core.Review;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Todo;
using Shoggoth.Infrastructure.Git;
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
    private readonly JsonProjectStore _projectStore;
    private readonly ProjectRegistry _registry;

    public ProjectRegistryTests()
    {
        Directory.CreateDirectory(_root);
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
        var board = new JsonTaskBoard(store);
        var kanban = new KanbanService(board, events);
        var agents = new FileAgentStore(store);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => _llm);
        var supervisor = new AgentSupervisor(new InMemoryToolRegistry(), events, kanban, slots, agents);
        supervisor.RegisterProfile(new AgentProfile { Id = DefaultProfiles.Director, Name = "Директор" });
        supervisor.RegisterProfile(new AgentProfile { Id = DefaultProfiles.Worker, Name = "Работник" });

        var git = new GitWorkspace(new GitService(), [], workspaceDir);
        var review = new ReviewService(kanban, git, new GitService(), supervisor, events);

        var backgroundQueue = new BackgroundJobQueue(new JsonBackgroundJobStore(store));
        var backgroundTypes = new BackgroundJobTypeRegistry();
        backgroundTypes.Register(new KanbanBeautifyJobType(kanban, new TaskDescriptionService(
            new JsonTaskDescriptionStore(store), kanban, events)));

        return new ProjectContainer
        {
            Project = project,
            ProjectDir = projectDir,
            WorkspaceDir = workspaceDir,
            Board = board,
            Events = events,
            Agents = agents,
            Kanban = kanban,
            Supervisor = supervisor,
            Git = git,
            Review = review,
            Pinned = new PinnedFilesService(Path.Combine(projectDir, "pinned-files.json")),
            Todos = new TodoService(agents, events),
            Descriptions = new TaskDescriptionService(new JsonTaskDescriptionStore(store), kanban, events),
            Background = backgroundQueue,
            BackgroundTypes = backgroundTypes,
            BackgroundRunner = new BackgroundJobRunner(backgroundQueue, backgroundTypes, new BackgroundJobOptions(), slots, events),
            ToolRegistry = new InMemoryToolRegistry(),
            Files = new AgentFileService(supervisor, agents),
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
    public void Create_ProvisionalName_AfterDelete_NoDuplicate()
    {
        // Регресс: «Проект 1», «Проект 2» → удалить первый → счётчик по
        // количеству дал бы снова «Проект 2» (дубль в сайдбаре). Берём
        // первый свободный N.
        Seed("aaaa1111", "Проект 1", DateTimeOffset.UtcNow.AddHours(-2));
        Seed("bbbb2222", "Проект 2", DateTimeOffset.UtcNow.AddHours(-1));
        _registry.LoadAll();

        _registry.Delete("aaaa1111");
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
    public void Delete_RemovesData_SwitchesActive()
    {
        Seed("aaaa1111", "А", DateTimeOffset.UtcNow.AddHours(-2));
        Seed("bbbb2222", "Б", DateTimeOffset.UtcNow.AddHours(-1));
        _registry.LoadAll(); // активен Б

        var a = _registry.Containers.Single(c => c.Project.Id == "aaaa1111");

        // Данные проекта на диске (каталоги ленивые — создаём явно).
        Directory.CreateDirectory(a.ProjectDir);
        File.WriteAllText(Path.Combine(a.ProjectDir, "marker.txt"), "x");
        Directory.CreateDirectory(a.WorkspaceDir);

        Assert.True(_registry.Delete("aaaa1111"));

        Assert.False(Directory.Exists(a.ProjectDir));
        Assert.False(Directory.Exists(a.WorkspaceDir));
        Assert.Null(_projectStore.Find("aaaa1111"));
        Assert.Equal("bbbb2222", _registry.Active!.Project.Id);
        Assert.Single(_registry.Containers);

        Assert.False(_registry.Delete("aaaa1111"));
    }

    [Fact]
    public void Delete_LastProject_ActiveNull()
    {
        Seed("aaaa1111", "А", DateTimeOffset.UtcNow);
        _registry.LoadAll();

        Assert.True(_registry.Delete("aaaa1111"));

        Assert.Null(_registry.Active);
        Assert.Empty(_registry.Containers);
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
