using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Events;
using Shoggoth.Core.Mcp;
using Shoggoth.Core.Workflows;
using Shoggoth.Infrastructure.Llm;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Background;
using Shoggoth.Core.Board;
using Shoggoth.Core.Git;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Projects;
using Shoggoth.Core.Review;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Todo;
using Shoggoth.Infrastructure.Git;
using Shoggoth.Infrastructure.Storage;
using TaskStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Core.Tests;

// Регрессионные контракты для ревью. Тесты намеренно красные до исправления.
// Каждая проверка создаёт свои файлы и, если нужен Git, новый пустой репозиторий.
public sealed partial class CoreReviewTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("qs-audit-").FullName;
    private readonly ScriptedLlmClient _first = new();
    private readonly ScriptedLlmClient _second = new();
    private readonly SlotManager _slots;
    private readonly GitService _git = new();
    private readonly List<RepoConfig> _repos = [];
    private readonly ProjectRegistry _registry;

    public CoreReviewTests()
    {
        _slots = new SlotManager(
            [
                new ServerEndpoint { Id = "a", BaseUrl = "http://a.invalid/v1", Priority = 5, MaxParallel = 1 },
                new ServerEndpoint { Id = "b", BaseUrl = "http://b.invalid/v1", MaxParallel = 1 },
            ], e => e.Id == "a" ? _first : _second, slotWaitTimeout: TimeSpan.FromSeconds(2));
        _registry = new ProjectRegistry(new JsonProjectStore(new JsonFileStore(_root)), CreateProject);
    }

    private ProjectContainer CreateProject(Project project)
    {
        var projectDir = Path.Combine(_root, "projects", project.Id);
        var workspaceDir = Path.Combine(_root, "workspaces", project.Id);
        var store = new JsonFileStore(projectDir);
        var events = new FileEventLog(store);
        var board = new JsonTaskBoard(store);
        var kanban = new KanbanService(board, events);
        var agents = new FileAgentStore(store);
        var slots = _slots;
        var git = new GitWorkspace(_git, _repos, workspaceDir, project.Id);
        var tools = new InMemoryToolRegistry();
        var supervisor = new AgentSupervisor(tools, events, kanban, slots, agents,
            gitWorkspace: git, defaultWorkDir: _root);
        supervisor.RegisterProfile(new AgentProfile { Id = DefaultProfiles.Director, Name = "Director" });
        supervisor.RegisterProfile(new AgentProfile { Id = DefaultProfiles.Worker, Name = "Worker" });
        var review = new ReviewService(kanban, git, _git, supervisor, events);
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
            BackgroundRunner = new BackgroundJobRunner(backgroundQueue, backgroundTypes, new BackgroundJobOptions(), slots, events),
            ToolRegistry = tools,
            Files = new AgentFileService(supervisor, agents),
            ClosePersistence = () => store.Close(),
        };
    }

    private ProjectContainer Standalone(string id = "alpha") => CreateProject(new Project { Id = id });

    private async Task<string> InitRepo(string baseBranch = "main")
    {
        var repo = Directory.CreateDirectory(Path.Combine(_root, "repo")).FullName;
        async Task Run(params string[] args)
        {
            var result = await _git.RunAsync(repo, args);
            Assert.True(result.Success, result.Combined);
        }

        await Run("init", "-b", "main");
        await Run("config", "user.email", "test@example.invalid");
        await Run("config", "user.name", "Test");
        await Run("config", "commit.gpgSign", "false");
        File.WriteAllText(Path.Combine(repo, "readme.txt"), "base");
        await Run("add", ".");
        await Run("commit", "-m", "initial");
        _repos.Add(new RepoConfig { Name = "repo", Path = repo, BaseBranch = baseBranch });
        return repo;
    }

    private static AgentId Worker(ProjectContainer project) =>
        project.Supervisor.Spawn(DefaultProfiles.Worker, "W", persistent: true);

    [Fact]
    public async Task R01_OtherProjectMustNotInheritUnapprovedTaskBranch()
    {
        var repo = await InitRepo();
        var a = Standalone();
        var b = Standalone("beta");
        var first = a.Kanban.Create("Private draft", repo: "repo", mergePolicy: MergePolicy.Human);
        var second = b.Kanban.Create("Unrelated job", repo: "repo");
        Assert.Equal(first.Id, second.Id);
        var worker = Worker(a);
        await a.Supervisor.AssignTask(worker, first.Id, notify: false);
        var path = a.Supervisor.GetSession(worker).WorkDir!;
        File.WriteAllText(Path.Combine(path, "alpha-only.txt"), "unapproved");
        var commit = await _git.CommitAsync(path, "alpha only");
        Assert.True(commit.Success, commit.Combined);
        a.Kanban.Move(first.Id, TaskStatus.Review, "human");
        var result = await a.Review.ReviewAsync(first.Id, ReviewVerdict.Approve, null, "human");
        Assert.True(result.Success, result.Message);
        Assert.Equal(TaskStatus.Review, a.Kanban.Find(first.Id)!.Status);
        Assert.False(File.Exists(Path.Combine(repo, "alpha-only.txt")));

        var other = Worker(b);
        await b.Supervisor.AssignTask(other, second.Id, notify: false);
        var otherPath = b.Supervisor.GetSession(other).WorkDir!;
        Assert.False(File.Exists(Path.Combine(otherPath, "alpha-only.txt")),
            "The other project inherited the first project's unmerged file");
        File.WriteAllText(Path.Combine(otherPath, "beta.txt"), "beta");
        Assert.True((await _git.CommitAsync(otherPath, "beta")).Success);
        b.Kanban.Move(second.Id, TaskStatus.Review, "human");
        Assert.True((await b.Review.ReviewAsync(second.Id, ReviewVerdict.Approve, null, "human")).Success);
        Assert.True(File.Exists(Path.Combine(repo, "beta.txt")));
        Assert.False(File.Exists(Path.Combine(repo, "alpha-only.txt")));
        Assert.True((await a.Review.MergeManuallyAsync(first.Id, "human")).Success);
        Assert.True(File.Exists(Path.Combine(repo, "alpha-only.txt")));
    }

    [Fact]
    public async Task R02_RestartAfterReassignmentMustUseSecondWorkingDirectory()
    {
        await InitRepo();
        var p = Standalone();
        var worker = Worker(p);
        var first = p.Kanban.Create("First");
        var second = p.Kanban.Create("Second");
        await p.Supervisor.AssignTask(worker, first.Id, notify: false);
        await p.Supervisor.AssignTask(worker, second.Id, notify: true);
        var expected = p.Supervisor.GetSession(worker).WorkDir;
        Assert.True(Directory.Exists(expected));

        var after = Standalone();
        after.Supervisor.RestoreSessions();
        var session = after.Supervisor.GetSession(worker);
        Assert.Equal(second.Id, session.Agent.CurrentTaskId);
        Assert.Contains(second.Id, Assert.Single(session.Inbox).Text);
        Assert.Equal(expected, session.WorkDir);
    }

    [Fact]
    public async Task R02_RestoredWorktreeOnAnotherBranchMustBlockDispatch()
    {
        await InitRepo();
        var p = Standalone();
        var id = Worker(p);
        var task = p.Kanban.Create("Existing checkout");
        await p.Supervisor.AssignTask(id, task.Id);
        var path = p.Supervisor.GetSession(id).WorkDir!;
        Assert.True((await _git.RunAsync(path, ["checkout", "-b", "other"])).Success);
        var after = Standalone();
        after.Supervisor.RestoreSessions();
        _first.EnqueueText("must not run");
        var turn = await after.Supervisor.RunTurnAsync(id);
        Assert.NotNull(turn.Error);
        Assert.Single(after.Supervisor.GetSession(id).Inbox);
    }

    [Fact]
    public async Task R03_RejectedReassignmentMustKeepPreviousBinding()
    {
        await InitRepo();
        var p = Standalone();
        var id = Worker(p);
        var first = p.Kanban.Create("First");
        var missing = p.Kanban.Create("Missing", repo: "not-configured");
        await p.Supervisor.AssignTask(id, first.Id, notify: false);
        var path = p.Supervisor.GetSession(id).WorkDir;
        await Assert.ThrowsAsync<InvalidOperationException>(() => p.Supervisor.AssignTask(id, missing.Id));
        Assert.Equal(path, p.Supervisor.GetSession(id).WorkDir);
        Assert.Equal(first.Id, p.Supervisor.GetSession(id).Agent.CurrentTaskId);
        Assert.Empty(p.Supervisor.GetSession(id).Inbox);
    }

    private sealed class DirectoryProbe : ITool
    {
        public ToolDefinition Definition { get; } = new() { Name = "check_directory", Description = "Check cwd" };
        public string? ObservedPath { get; private set; }

        public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken token = default)
        {
            ObservedPath = context.WorkDir;
            return Task.FromResult("observed");
        }
    }

    [Fact]
    public async Task R03_FailedCheckoutMustNotDispatchWorkInHostDirectory()
    {
        await InitRepo(baseBranch: "missing");
        var p = Standalone();
        var id = Worker(p);
        var probe = new DirectoryProbe();
        p.ToolRegistry.Register(probe);
        var card = p.Kanban.Create("Needs checkout", repo: "repo");
        _first.EnqueueToolCall("check_directory", "{}").EnqueueText("done");
        await Assert.ThrowsAsync<InvalidOperationException>(() => p.Supervisor.AssignTask(id, card.Id));
        Assert.Null(p.Supervisor.GetSession(id).Agent.CurrentTaskId);
        Assert.Null(p.Kanban.Find(card.Id)!.Assignee);
        Assert.Empty(p.Supervisor.GetSession(id).Inbox);
        await p.Supervisor.RunUntilIdleAsync(id);
        Assert.NotEqual(_root, probe.ObservedPath);
    }

    [Fact]
    public async Task R04_KillMustPreserveUncommittedWork()
    {
        await InitRepo();
        var p = Standalone();
        var worker = Worker(p);
        var card = p.Kanban.Create("In progress");
        await p.Supervisor.AssignTask(worker, card.Id, notify: false);
        var path = p.Supervisor.GetSession(worker).WorkDir!;
        File.WriteAllText(Path.Combine(path, "readme.txt"), "edited");
        var newFile = Path.Combine(path, "draft.txt");
        File.WriteAllText(newFile, "only copy");
        Assert.True(await p.Supervisor.Kill(worker));
        Assert.True(File.Exists(newFile), "The only copy of the new file disappeared on Kill");
        Assert.Equal("edited", File.ReadAllText(Path.Combine(path, "readme.txt")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R04_KillPreservesIgnoredAndStagedFiles(bool ignored)
    {
        await InitRepo();
        var p = Standalone();
        var id = Worker(p);
        var task = p.Kanban.Create("Local work");
        await p.Supervisor.AssignTask(id, task.Id, notify: false);
        var path = p.Supervisor.GetSession(id).WorkDir!;
        if (ignored)
        {
            File.WriteAllText(Path.Combine(path, ".gitignore"), "private.txt\n");
            Assert.True((await _git.CommitAsync(path, "ignore local notes")).Success);
        }
        var file = Path.Combine(path, "private.txt");
        File.WriteAllText(file, "only copy");
        if (!ignored) Assert.True((await _git.RunAsync(path, ["add", "private.txt"])).Success);
        Assert.True(await p.Supervisor.Kill(id));
        Assert.Equal("only copy", File.ReadAllText(file));
    }

    private async Task<AgentId> HoldOneSlot(ProjectContainer p)
    {
        var host = p.Supervisor;
        var parent = host.DirectorId ?? host.Spawn(DefaultProfiles.Director, "Dir");
        var worker = host.Spawn(DefaultProfiles.Worker, "W", spawnedBy: parent);
        host.SetFinalAnswerToUser(worker, true);
        host.Send(worker, "human request", wake: false);
        _first.EnqueueText("first answer");
        Assert.Equal("first answer", (await host.RunTurnAsync(worker)).FinalText);
        Assert.Equal(1, _slots.GetGate("a")!.Active);
        return worker;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R05_InactiveProjectMustReturnWarmSlots(bool delete)
    {
        var p = _registry.Create("First");
        await HoldOneSlot(p);
        if (delete)
            Assert.True(await _registry.DeleteAsync(p.Project.Id));
        else
            _registry.Create("Second");
        Assert.NotSame(p, _registry.Active);
        Assert.Equal(0, _slots.GetGate("a")!.Active);
    }

    [Fact]
    public async Task R06_NewAutoTurnMustRespectDisabledServer()
    {
        var p = Standalone();
        var id = await HoldOneSlot(p);
        Assert.True(_slots.SetEnabled("a", false));
        Assert.Equal("b", _slots.ResolveEndpoint(null).Id);
        _first.EnqueueText("disabled server");
        _second.EnqueueText("current server");
        p.Supervisor.Send(id, "new request", wake: false);
        var next = await p.Supervisor.RunTurnAsync(id);
        Assert.Equal("current server", next.FinalText);
    }

    [Fact]
    public async Task R06_DisablingAllServersReleasesTheLeaseAndReportsAnError()
    {
        var p = Standalone();
        var id = await HoldOneSlot(p);
        _slots.SetEnabled("a", false);
        _slots.SetEnabled("b", false);
        _first.EnqueueText("disabled");
        p.Supervisor.Send(id, "again", wake: false);
        Assert.NotNull((await p.Supervisor.RunTurnAsync(id)).Error);
        Assert.Equal(0, _slots.GetGate("a")!.Active);
    }

    [Fact]
    public async Task R07_RestartDuringTurnMustRetainUserMessage()
    {
        var p = Standalone();
        var id = Worker(p);
        const string text = "durable-message-4719";
        p.Supervisor.Send(id, text, wake: false);
        Assert.Contains(text, Assert.Single(p.Agents.LoadInbox(id.Value)).Text);
        bool? foundOnDisk = null;
        p.Supervisor.TurnEnded += _ =>
        {
            // Снимок файлов до финальной записи. Второй хост не выполняет ход.
            var after = Standalone();
            after.Supervisor.RestoreSessions();
            var restored = after.Supervisor.GetSession(id);
            foundOnDisk = restored.Inbox.Any(m => m.Text.Contains(text))
                || restored.ConversationSnapshot().Any(m => m.Content.Contains(text));
        };
        _first.EnqueueText("ok");
        var outcome = await p.Supervisor.RunTurnAsync(id);
        Assert.Equal("ok", outcome.FinalText);
        Assert.True(foundOnDisk);
    }

    [Fact]
    public async Task R07_RestartAfterHistoryAppendMustNotReplayTheSameDelivery()
    {
        var p = Standalone();
        var id = Worker(p);
        p.Supervisor.Send(id, "repeat", wake: false);
        var before = p.Agents.LoadInbox(id.Value);
        _first.EnqueueText("ok");
        await p.Supervisor.RunTurnAsync(id);

        // Первая запись уже есть в истории. Вторая с тем же текстом ещё не обработана.
        p.Supervisor.Send(id, "repeat", wake: false);
        p.Agents.SaveInbox(id.Value, [.. before, .. p.Agents.LoadInbox(id.Value)]);
        var restored = Standalone();
        restored.Supervisor.RestoreSessions();
        var session = restored.Supervisor.GetSession(id);
        var delivered = Assert.Single(session.ConversationSnapshot(), m => m.Role == ChatRole.User);
        var pending = Assert.Single(session.Inbox);
        Assert.NotNull(delivered.DeliveryId);
        Assert.NotEqual(delivered.DeliveryId, pending.DeliveryId);
        Assert.Single(restored.Agents.LoadInbox(id.Value));
    }

    [Fact]
    public async Task R08_InvalidServerInWorkflowMustNotDestroyCurrentTeam()
    {
        var p = Standalone();
        var original = Worker(p);
        var template = new WorkflowTemplate
        {
            Name = "Moved between machines",
            Profiles = [new AgentProfile { Id = "alt", ServerId = "b" }],
            Agents =
            [
                new WorkflowAgentSpec { Key = "one", ProfileId = "alt", ServerId = "unavailable" },
                new WorkflowAgentSpec { Key = "two", ProfileId = "alt" },
            ],
        };
        _slots.SetEnabled("b", false);
        var service = new WorkflowService(p.Supervisor);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApplyAsync(template));
        Assert.Contains("unavailable", error.Message);
        Assert.Contains("выключен", error.Message);
        Assert.True(p.Supervisor.IsAgentAlive(original), "The old team was removed before validating the server");
    }

    private sealed class BrokenStream(string firstFrame, bool tool) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var error = tool
                ? """{"choices":[{"index":0,"delta":{},"finish_reason":"error"}]}"""
                : """{"error":{"code":429,"message":"busy"}}""";
            var body = $"data: {firstFrame}\n\ndata: {error}\n\ndata: [DONE]\n\n";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/event-stream"),
            });
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R10_StreamErrorMustNeverBecomeFinalTextOrDispatchTool(bool tool)
    {
        const string textFrame = """{"choices":[{"index":0,"delta":{"content":"partial"}}]}""";
        const string toolFrame = """
            {"choices":[{"index":0,"delta":{"tool_calls":[{"id":"a","index":0,"type":"function","function":{"name":"send_message","arguments":"{}"}}]}}]}
            """;
        using var handler = new BrokenStream(tool ? toolFrame : textFrame, tool);
        using var client = new OpenAiLlmClient("http://mock.invalid/v1", handler);
        var request = new AgentLoopRequest
        {
            Conversation = [new ChatMessage { Role = ChatRole.User, Content = "request" }],
            Llm = client,
            Context = new ToolContext { AgentId = new AgentId("example") },
        };
        var events = new List<AgentEvent>();
        var exception = await Record.ExceptionAsync(async () =>
        {
            await foreach (var ev in new AgentLoop().RunAsync(request)) events.Add(ev);
        });
        Assert.DoesNotContain(events, e => e is TerminalToolCalledEvent or AgentDoneEvent);
        Assert.True(exception is HttpRequestException or LlmStreamTruncatedException
            || events.OfType<AgentErrorEvent>().Any());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R11_McpToolListMustBeCompleteOrFailExplicitly(bool failList)
    {
        using var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)port.LocalEndpoint).Port}/";
        port.Stop();
        using var server = new HttpListener();
        server.Prefixes.Add(url);
        server.Start();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var loop = ServeMcpAsync(server, failList, stop.Token);
        await using var client = new McpClient(new McpServerConfig
        {
            Name = "catalog", Transport = "http", Url = url,
        }, new McpOptions { HandshakeTimeoutSeconds = 4 });
        try
        {
            if (failList)
            {
                var error = await Assert.ThrowsAsync<McpException>(() => client.InitializeAsync());
                Assert.Contains("catalog unavailable", error.Message);
                Assert.False(client.IsConnected);
            }
            else
            {
                await client.InitializeAsync();
                Assert.Equal(new[] { "one", "two" }, client.Tools.Select(t => t.Name));
                var snapshot = client.Tools;
                await Assert.ThrowsAsync<McpException>(() => client.RefreshToolsAsync());
                Assert.Same(snapshot, client.Tools);
            }
        }
        finally
        {
            stop.Cancel();
            await loop;
        }
    }

    private static async Task ServeMcpAsync(HttpListener server, bool failList, CancellationToken token)
    {
        try
        {
            var secondPageRequests = 0;
            while (!token.IsCancellationRequested)
            {
                var ctx = await server.GetContextAsync().WaitAsync(token);
                using var response = ctx.Response;
                var request = await JsonNode.ParseAsync(ctx.Request.InputStream, cancellationToken: token);
                if (request?["id"] is null)
                {
                    response.StatusCode = 202;
                    continue;
                }

                var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = request["id"]!.DeepClone() };
                var method = request["method"]!.GetValue<string>();
                if (method == "initialize")
                    reply["result"] = JsonNode.Parse("""
                        {"protocolVersion":"2024-11-05","capabilities":{"tools":{}},"serverInfo":{"name":"test","version":"1"}}
                        """);
                else if (method == "tools/list" && failList)
                    reply["error"] = new JsonObject { ["code"] = -32603, ["message"] = "catalog unavailable" };
                else if (method == "tools/list" && request["params"]?["cursor"]?.GetValue<string>() == "page-2")
                    reply["result"] = ++secondPageRequests == 1
                        ? JsonNode.Parse("""{"tools":[{"name":"two","inputSchema":{"type":"object"}}]}""")
                        : JsonNode.Parse("""{"tools":[],"nextCursor":"page-2"}""");
                else if (method == "tools/list")
                    reply["result"] = JsonNode.Parse("""
                        {"tools":[{"name":"one","inputSchema":{"type":"object"}}],"nextCursor":"page-2"}
                        """);
                else
                    throw new InvalidOperationException(method);

                var bytes = Encoding.UTF8.GetBytes(reply.ToJsonString());
                response.ContentType = "application/json";
                response.ContentLength64 = bytes.Length;
                await response.OutputStream.WriteAsync(bytes, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    [Fact]
    public async Task R12_StaleBeautifyMustNotReplaceFreshManualDescription()
    {
        var p = Standalone();
        var task = p.Kanban.Create("Export", description: "original-v1");
        p.Descriptions.EnsureOriginal(task);
        var job = new BackgroundJob
        {
            Id = "bg-1", Type = KanbanBeautifyJobType.TypeId,
            PayloadJson = new JsonObject { ["taskId"] = task.Id }.ToJsonString(),
        };
        var type = new KanbanBeautifyJobType(p.Kanban, p.Descriptions);
        var prompt = type.BuildPrompt(job, 0, new BackgroundJobStep(), "", new BackgroundJobTypeOptions());
        Assert.Contains("original-v1", prompt);
        // Пока исполнитель генерировал ответ, пользователь поменял требования.
        var manual = p.Descriptions.Add(task.Id, "manual-v2", DescriptionVersionSource.Manual, null, "human");
        await type.ApplyAsync(job, "generated-from-v1");
        var current = p.Kanban.Find(task.Id)!;
        Assert.Equal("manual-v2", current.Description);
        Assert.Equal(manual.Id, current.DescriptionVersionId);
        var versions = p.Descriptions.List(task.Id);
        var draft = Assert.Single(versions, v => v.JobId == job.Id);
        Assert.Equal(versions[0].Id, draft.ParentId);
    }

    [Fact]
    public async Task R12_ReselectingTheOriginalMustNotReviveAnObsoleteJob()
    {
        var p = Standalone();
        var task = p.Kanban.Create("Export", description: "original");
        var original = p.Descriptions.EnsureOriginal(task)!;
        var job = new BackgroundJob
        {
            Id = "slow", Type = KanbanBeautifyJobType.TypeId,
            PayloadJson = new JsonObject { ["taskId"] = task.Id }.ToJsonString(),
        };
        var type = new KanbanBeautifyJobType(p.Kanban, p.Descriptions);
        type.BuildPrompt(job, 0, new BackgroundJobStep(), "", new BackgroundJobTypeOptions());
        p.Descriptions.Add(task.Id, "manual", DescriptionVersionSource.Manual, null, "human");
        Assert.True(p.Descriptions.Select(task.Id, original.Id, "human"));
        await type.ApplyAsync(job, "obsolete");
        Assert.Equal(original.Id, p.Kanban.Find(task.Id)!.DescriptionVersionId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R13_WithdrawnReviewMustNotMergeToBase(bool manual)
    {
        var repo = await InitRepo();
        var p = Standalone();
        var worker = Worker(p);
        var task = p.Kanban.Create("Review", repo: "repo", mergePolicy: MergePolicy.Director);
        await p.Supervisor.AssignTask(worker, task.Id, notify: false);
        var dir = p.Supervisor.GetSession(worker).WorkDir!;
        File.WriteAllText(Path.Combine(dir, "pending.txt"), "not approved");
        var commit = await _git.CommitAsync(dir, "pending");
        Assert.True(commit.Success, commit.Combined);
        p.Kanban.Move(task.Id, TaskStatus.Review, "human");

        // Останавливаем именно создание worktree задачи после первоначальной проверки статуса.
        var hook = Path.Combine(_root, "post-checkout");
        File.WriteAllText(hook, """
            #!/bin/sh
            hooks=$(dirname "$0")
            touch "$hooks/started"
            for i in 1 2 3 4 5 6 7 8 9 10; do
                test -f "$hooks/resume" && exit 0
                sleep 1
            done
            exit 1
            """.ReplaceLineEndings("\n") + "\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var config = await _git.RunAsync(repo, ["config", "core.hooksPath", _root.Replace('\\', '/')]);
        Assert.True(config.Success, config.Combined);
        var approval = manual
            ? p.Review.MergeManuallyAsync(task.Id, "human")
            : p.Review.ReviewAsync(task.Id, ReviewVerdict.Approve, null, "human");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!File.Exists(Path.Combine(_root, "started")) && !approval.IsCompleted)
            await Task.Delay(20, limit.Token);
        Assert.False(approval.IsCompleted);
        try
        {
            if (manual) p.Kanban.Assign(task.Id, null, "human");
            else p.Kanban.Move(task.Id, TaskStatus.InProgress, "human");
        }
        finally
        {
            File.WriteAllText(Path.Combine(_root, "resume"), "");
        }
        var result = await approval;
        Assert.False(File.Exists(Path.Combine(repo, "pending.txt")), result.Message);
        Assert.False(result.Success);
        var current = p.Kanban.Find(task.Id)!;
        Assert.Equal(manual ? TaskStatus.Review : TaskStatus.InProgress, current.Status);
        if (manual) Assert.Null(current.Assignee);
    }

    [Fact]
    public void R13_ReservationGuardsOnlyTheReviewedCardUntilRelease()
    {
        var board = Standalone().Kanban;
        var task = board.Create("A");
        var other = board.Create("B");
        var review = board.Move(task.Id, TaskStatus.Review, "human")!;
        using (var reservation = board.TryReserveMerge(review))
        {
            Assert.NotNull(reservation);
            Assert.Throws<InvalidOperationException>(() => board.Move(task.Id, TaskStatus.InProgress, "human"));
            Assert.Throws<InvalidOperationException>(() => board.Assign(task.Id, null, "human"));
            Assert.Throws<InvalidOperationException>(() => board.SetDescription(task.Id, "stale", null, "human"));
            Assert.Throws<InvalidOperationException>(() => board.Delete(task.Id, "human"));
            Assert.True(board.Delete(other.Id, "human"));
        }
        board.Move(task.Id, TaskStatus.InProgress, "human");
        board.Move(task.Id, TaskStatus.Review, "human");
        Assert.Null(board.TryReserveMerge(review));
    }

    [Fact]
    public async Task R14_InvalidVerdictMustNotApprove()
    {
        var p = Standalone();
        var card = p.Kanban.Create("No decision");
        p.Kanban.Move(card.Id, TaskStatus.Review, "human");
        var director = p.Supervisor.Spawn(DefaultProfiles.Director, "D");
        var request = new JsonObject { ["task_id"] = card.Id, ["verdict"] = "42" };
        var result = await new ReviewTaskTool(p.Review).ExecuteAsync(
            request.ToJsonString(), new ToolContext { AgentId = director });
        Assert.Equal(TaskStatus.Review, p.Kanban.Find(card.Id)!.Status);
        Assert.StartsWith("Error:", result);
        var invalid = await p.Review.ReviewAsync(card.Id, (ReviewVerdict)42, null, "human");
        Assert.False(invalid.Success);
        Assert.Equal(TaskStatus.Review, p.Kanban.Find(card.Id)!.Status);
        Assert.False(ReviewService.TryParseVerdict("0", out _));
        Assert.False(ReviewService.TryParseVerdict("Approve,Reject", out _));
        Assert.True(ReviewService.TryParseVerdict("REJECT", out var verdict));
        Assert.Equal(ReviewVerdict.Reject, verdict);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("InProgress,Review")]
    [InlineData("42")]
    public void R14_InvalidStatusMustNotBecomeBoardState(string value)
    {
        var accepted = TaskStatusParser.TryParse(value, out var status);
        Assert.False(accepted, $"Unrecognized status '{value}' became '{status}'");
    }

    public void Dispose()
    {
        foreach (var p in _registry.Containers) p.Pause();
        // Git for Windows помечает объекты в тестовом .git как read-only.
        var git = Path.Combine(_root, "repo", ".git");
        if (Directory.Exists(git))
        {
            foreach (var file in Directory.EnumerateFiles(git, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
        }
        Directory.Delete(_root, recursive: true);
    }
}
