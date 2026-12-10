using System.Text.Json;
using System.Text.Json.Serialization;
using Shoggoth.Core.Board;
using Shoggoth.Core.Compaction;
using Shoggoth.Core.Git;
using Shoggoth.Core.IO;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Review;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.SelfBuild;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Storage;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Git;
using Shoggoth.Core.Tools.Management;
using Shoggoth.Core.Tools.SelfBuild;
using Shoggoth.Host;
using Shoggoth.Host.Components;
using Shoggoth.Infrastructure.Config;
using Shoggoth.Infrastructure.Git;
using Shoggoth.Infrastructure.Llm;
using Shoggoth.Infrastructure.Profiles;
using Shoggoth.Infrastructure.SelfBuild;
using Shoggoth.Infrastructure.Storage;

var builder = WebApplication.CreateBuilder(args);

// Enum'ы строками в JSON API.
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(
        new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower)));

// Blazor Server (DESIGN.md §10): интерактивный рендер + live-хаб обновлений.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();
builder.Services.AddSingleton<LiveHub>();

// Композиционный корень (DESIGN.md §16.8): единственный владелец графа сервисов.
var dataDirectory = builder.Configuration["Shoggoth:DataDirectory"]
    ?? Path.Combine(builder.Environment.ContentRootPath, "data");
var configDirectory = builder.Configuration["Shoggoth:ConfigDirectory"]
    ?? Path.Combine(builder.Environment.ContentRootPath, "config");
var serverUrl = builder.Configuration["Shoggoth:ServerUrl"]
    ?? "http://127.0.0.1:8000/v1";

// Конфиг-файлы (единый источник истины для настроек; UI читает/пишет их).
var profilesDir = Path.Combine(configDirectory, "profiles");
var serversFile = Path.Combine(configDirectory, "servers.json");
var reposFile = Path.Combine(configDirectory, "repos.json");

// LLM-эндпоинты (config/servers.json, DESIGN.md §5.3): при первом запуске
// создаём конфиг с дефолтным эндпоинтом из appsettings.
var serverEndpoints = ServerConfigStore.Load(
    serversFile, message => Console.Error.WriteLine($"[servers] {message}"));
if (serverEndpoints.Count == 0)
{
    serverEndpoints = [new ServerEndpoint { Id = "default", BaseUrl = serverUrl }];
    ServerConfigStore.Save(serversFile, serverEndpoints);
}

// Самосборка (DESIGN.md §17): корень репозитория + каталог run/.
var repoRoot = builder.Configuration["Shoggoth:RepoRoot"]
    ?? FindRepoRoot()
    ?? builder.Environment.ContentRootPath;
var runDir = Path.Combine(repoRoot, "run");

// Git-воркспейсы (DESIGN.md §9.1): repos.json настраиваем, worktree'ы — в data/workspaces.
var repos = RepoConfigLoader.Load(
    reposFile, message => Console.Error.WriteLine($"[repos] {message}"));
var workspaceRoot = builder.Configuration["Shoggoth:WorkspaceDirectory"]
    ?? Path.Combine(dataDirectory, "workspaces");

var fileStore = new JsonFileStore(dataDirectory);
AtomicFile.Warning = message =>
    Console.Error.WriteLine($"[atomic] {message}");

builder.Services.AddSingleton(fileStore);
builder.Services.AddSingleton<ITaskBoard>(_ => new JsonTaskBoard(fileStore));
builder.Services.AddSingleton<IEventLog>(_ => new FileEventLog(fileStore));
builder.Services.AddSingleton<IAgentStore>(_ => new FileAgentStore(fileStore));
builder.Services.AddSingleton<InMemoryToolRegistry>();
builder.Services.AddSingleton<IToolRegistry>(sp => sp.GetRequiredService<InMemoryToolRegistry>());

// Кэш клиентов по base URL: один HttpClient на endpoint. Новый HttpClient на
// каждый LLM-вызов — исчерпание сокетов (TIME_WAIT) под многоагентной нагрузкой.
// RetryingLlmClient (stateless): connection-level retry с бэкоффом
// (DESIGN §5.1, волна 2, P2-5).
var llmClients = new System.Collections.Concurrent.ConcurrentDictionary<string, OpenAiLlmClient>(
    StringComparer.Ordinal);
builder.Services.AddSingleton<SlotManager>(_ => new SlotManager(
    serverEndpoints,
    baseUrl => new RetryingLlmClient(
        llmClients.GetOrAdd(baseUrl, url => new OpenAiLlmClient(url)))));
builder.Services.AddSingleton(new ConfigPaths(
    configDirectory, profilesDir, serversFile, reposFile, dataDirectory));
builder.Services.AddSingleton<KanbanService>(sp => new KanbanService(
    sp.GetRequiredService<ITaskBoard>(),
    sp.GetRequiredService<IEventLog>()));
builder.Services.AddSingleton<IGitService>(_ => new GitService());
builder.Services.AddSingleton(sp => new GitWorkspace(
    sp.GetRequiredService<IGitService>(), repos, workspaceRoot));
builder.Services.AddSingleton(sp => new AgentSupervisor(
    sp.GetRequiredService<IToolRegistry>(),
    sp.GetRequiredService<IEventLog>(),
    sp.GetRequiredService<KanbanService>(),
    sp.GetRequiredService<SlotManager>(),
    sp.GetRequiredService<IAgentStore>(),
    compactionOptions: new CompactionOptions(),
    gitWorkspace: sp.GetRequiredService<GitWorkspace>()));
builder.Services.AddSingleton(sp => new ReviewService(
    sp.GetRequiredService<KanbanService>(),
    sp.GetRequiredService<GitWorkspace>(),
    sp.GetRequiredService<IGitService>(),
    sp.GetRequiredService<AgentSupervisor>(),
    sp.GetRequiredService<IEventLog>()));
builder.Services.AddSingleton<IProcessRunner>(_ => new ProcessRunner());
builder.Services.AddSingleton<AgentFileService>();
builder.Services.AddSingleton(sp => new PinnedFilesService(
    Path.Combine(dataDirectory, "pinned-files.json")));
builder.Services.AddSingleton(sp => new RebuildService(
    repoRoot, runDir,
    sp.GetRequiredService<IProcessRunner>(),
    sp.GetRequiredService<AgentSupervisor>(),
    sp.GetRequiredService<KanbanService>()));
builder.Services.AddHostedService<SupervisorWakeService>();

var app = builder.Build();

app.UseStaticFiles();
app.UseAntiforgery();

// Опциональный ключ для /api/* (Shoggoth:ApiKey). Blazor UI работает через
// DI и ключ не требует; ключ нужен, когда порт проброшен наружу.
var apiKey = builder.Configuration["Shoggoth:ApiKey"];
if (!string.IsNullOrWhiteSpace(apiKey))
{
    app.Use(async (context, next) =>
    {
        if (context.Request.Path.StartsWithSegments("/api")
            && !string.Equals(context.Request.Headers["X-API-Key"], apiKey, StringComparison.Ordinal)
            && !string.Equals(context.Request.Query["api-key"], apiKey, StringComparison.Ordinal))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        await next();
    });
}

// Инициализация корня (порядок важен):
// 1. профили → 2. менеджмент-тулзы → 3. восстановление сессий → 4. бустрап директора.
ProfileLoader.EnsureDefaults(profilesDir);
var profiles = ProfileLoader.Load(
    profilesDir, message => app.Logger.LogWarning("Профиль: {Message}", message));

var supervisor = app.Services.GetRequiredService<AgentSupervisor>();
foreach (var profile in profiles)
{
    supervisor.RegisterProfile(profile);
}

ManagementTools.RegisterAll(
    app.Services.GetRequiredService<InMemoryToolRegistry>(),
    app.Services.GetRequiredService<KanbanService>(),
    supervisor,
    app.Services.GetRequiredService<PinnedFilesService>());

GitTools.RegisterAll(
    app.Services.GetRequiredService<InMemoryToolRegistry>(),
    app.Services.GetRequiredService<IGitService>(),
    app.Services.GetRequiredService<GitWorkspace>(),
    app.Services.GetRequiredService<KanbanService>(),
    supervisor);

ReviewTools.RegisterAll(
    app.Services.GetRequiredService<InMemoryToolRegistry>(),
    app.Services.GetRequiredService<ReviewService>());

app.Services.GetRequiredService<InMemoryToolRegistry>().Register(
    new RebuildTool(app.Services.GetRequiredService<RebuildService>()));

var restoredSessions = supervisor.RestoreSessions();
app.Logger.LogInformation("Восстановлено сессий агентов: {Restored}", restoredSessions);

if (supervisor.DirectorId is null && profiles.Any(profile => profile.Id == "director"))
{
    supervisor.Spawn("director", "Директор", persistent: true);
    app.Logger.LogInformation("Директор не найден — создан новый");
}

app.MapGet("/health", () => Results.Ok(new
{
    status = "ok",
    dataDirectory,
    restoredSessions,
    agents = supervisor.Sessions.Count,
}));
app.MapShoggothApi();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();

// Поиск корня репозитория (вверх от bin-каталога до *.slnx/*.sln).
string? FindRepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null)
    {
        if (dir.EnumerateFiles("*.slnx").Any() || dir.EnumerateFiles("*.sln").Any())
        {
            return dir.FullName;
        }

        dir = dir.Parent;
    }

    return null;
}