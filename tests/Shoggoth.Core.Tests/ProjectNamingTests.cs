using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Background;
using Shoggoth.Core.Board;
using Shoggoth.Core.Events;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Git;
using Shoggoth.Core.Projects;
using Shoggoth.Core.Review;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Todo;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Git;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Авто-именование проектов (PROJECTS.md «Именование», волна 4): триггер по
/// пороговому числу сообщений в чате директора, джоба project-name (хвостовая
/// очередь), ApplyAutoName (pending → auto; user выигрывает), санитизация.
/// </summary>
public class ProjectNamingTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_naming_" + Guid.NewGuid().ToString("N")[..8]);

    private readonly ScriptedLlmClient _llm = new();
    private readonly JsonProjectStore _projectStore;
    private readonly ProjectRegistry _registry;
    private readonly BackgroundJobOptions _options = new() { AutoNameThreshold = 2 };

    public ProjectNamingTests()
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
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
            // best-effort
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
        backgroundTypes.Register(new ProjectNameJobType(() => _registry, agents));
        var backgroundRunner = new BackgroundJobRunner(backgroundQueue, backgroundTypes, _options, slots, events);

        var container = new ProjectContainer
        {
            Project = project,
            ProjectDir = projectDir,
            WorkspaceDir = workspaceDir,
            Board = board,
            Events = events,
            Attention = new AttentionService(),
            Agents = agents,
            Kanban = kanban,
            Supervisor = supervisor,
            Git = git,
            Review = review,
            Pinned = new PinnedFilesService(Path.Combine(projectDir, "pinned-files.json")),
            Todos = new TodoService(agents, events),
            Descriptions = new TaskDescriptionService(new JsonTaskDescriptionStore(store), kanban, events),
            History = new TaskHistoryService(events),
            Background = backgroundQueue,
            BackgroundTypes = backgroundTypes,
            BackgroundRunner = backgroundRunner,
            ToolRegistry = new InMemoryToolRegistry(),
            Files = new AgentFileService(supervisor, agents),
            ClosePersistence = () => store.Close(),
        };

        _ = new ProjectNameTrigger(container, backgroundRunner, _options);
        return container;
    }

    [Fact]
    public async Task Trigger_EnqueuesNameJob_AfterDirectorTurns()
    {
        var container = _registry.Create(null); // pending, «Проект 1»
        var director = container.Supervisor.DirectorId!.Value;

        container.Supervisor.Send(director, "привет", wake: false);
        _llm.EnqueueText("Здравствуй!");
        await container.Supervisor.RunTurnAsync(director);

        var job = Assert.Single(container.Background.List());
        Assert.Equal(ProjectNameJobType.TypeId, job.Type);
        Assert.Contains(container.Project.Id, job.PayloadJson);
    }

    [Fact]
    public async Task Trigger_NoJob_WhenUserNamed()
    {
        var container = _registry.Create("Мой проект");
        var director = container.Supervisor.DirectorId!.Value;

        container.Supervisor.Send(director, "привет", wake: false);
        _llm.EnqueueText("Здравствуй!");
        await container.Supervisor.RunTurnAsync(director);

        Assert.Empty(container.Background.List());
    }

    [Fact]
    public async Task Trigger_EnqueuesOnce_PerProject()
    {
        var container = _registry.Create(null);
        var director = container.Supervisor.DirectorId!.Value;

        for (var i = 0; i < 3; i++)
        {
            container.Supervisor.Send(director, $"вопрос {i}", wake: false);
            _llm.EnqueueText("ответ");
            await container.Supervisor.RunTurnAsync(director);
        }

        Assert.Single(container.Background.List());
    }

    [Fact]
    public void ApplyAutoName_OnlyWhilePending()
    {
        var pending = _registry.Create(null);
        Assert.True(_registry.ApplyAutoName(pending.Project.Id, "Красивое имя"));
        Assert.Equal("Красивое имя", pending.Project.Name);
        Assert.Equal(ProjectNameSource.Auto, pending.Project.NameSource);

        // Повторное авто-именование отклоняется (уже auto).
        Assert.False(_registry.ApplyAutoName(pending.Project.Id, "Ещё раз"));
        Assert.Equal("Красивое имя", pending.Project.Name);

        // Пользовательское имя выигрывает.
        var user = _registry.Create("Моё имя");
        Assert.False(_registry.ApplyAutoName(user.Project.Id, "Перебито"));
        Assert.Equal("Моё имя", user.Project.Name);
        Assert.Equal(ProjectNameSource.User, user.Project.NameSource);
    }

    [Fact]
    public async Task JobType_ApplyAsync_WritesName()
    {
        var container = _registry.Create(null);
        var jobType = new ProjectNameJobType(() => _registry, container.Agents);
        var job = new BackgroundJob
        {
            Id = "bg-1",
            Type = ProjectNameJobType.TypeId,
            PayloadJson = JsonSerializer.Serialize(
                new { projectId = container.Project.Id, directorId = "dir12345" }),
        };

        await jobType.ApplyAsync(job, "«Мой проект».");

        Assert.Equal("Мой проект", container.Project.Name);
        Assert.Equal(ProjectNameSource.Auto, container.Project.NameSource);
    }

    [Fact]
    public void BuildPrompt_IncludesDialog_WithoutSystem()
    {
        var container = _registry.Create(null);
        const string agentId = "dir12345";
        container.Agents.SaveHistory(agentId,
        [
            new ChatMessage { Id = 1, Role = ChatRole.System, Content = "секретный системный промпт" },
            new ChatMessage { Id = 2, Role = ChatRole.User, Content = "сделай сайт-визитку" },
            new ChatMessage { Id = 3, Role = ChatRole.Assistant, Content = "хорошо, начну с макета" },
        ]);

        var jobType = new ProjectNameJobType(() => _registry, container.Agents);
        var prompt = jobType.BuildPrompt(
            new BackgroundJob
            {
                Id = "bg-2",
                Type = ProjectNameJobType.TypeId,
                PayloadJson = JsonSerializer.Serialize(
                    new { projectId = container.Project.Id, directorId = agentId }),
            },
            0,
            new BackgroundJobStep(),
            "",
            new BackgroundJobTypeOptions());

        Assert.Contains("сделай сайт-визитку", prompt);
        Assert.Contains("хорошо, начну с макета", prompt);
        Assert.DoesNotContain("секретный системный промпт", prompt);
    }

    [Theory]
    [InlineData("«Красивое имя».", "Красивое имя")]
    [InlineData("  Имя  ", "Имя")]
    [InlineData("Имя\nпояснение модели", "Имя")]
    [InlineData("\"Имя\"", "Имя")]
    public void Sanitize_CleansModelOutput(string input, string expected)
    {
        Assert.Equal(expected, ProjectNameJobType.Sanitize(input));
    }
}
