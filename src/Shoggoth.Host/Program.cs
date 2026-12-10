using System.Text.Json;
using System.Text.Json.Serialization;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Background;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Compaction;
using Shoggoth.Core.Events;
using Shoggoth.Core.Git;
using Shoggoth.Core.IO;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Review;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.SelfBuild;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Storage;
using Shoggoth.Core.Todo;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Files;
using Shoggoth.Core.Tools.Git;
using Shoggoth.Core.Tools.Management;
using Shoggoth.Core.Tools.SelfBuild;
using Shoggoth.Core.Tools.Shell;
using Shoggoth.Core.Tools.Todo;
using Shoggoth.Host;
using Shoggoth.Host.Components;
using Shoggoth.Infrastructure.Config;
using Shoggoth.Infrastructure.Git;
using Shoggoth.Infrastructure.Llm;
using Shoggoth.Infrastructure.Profiles;
using Shoggoth.Infrastructure.SelfBuild;
using Shoggoth.Infrastructure.Shell;
using Shoggoth.Infrastructure.Storage;
using Microsoft.Extensions.Logging;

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

// Самосборка (DESIGN.md §17): корень репозитория + каталог run/.
var repoRoot = builder.Configuration["Shoggoth:RepoRoot"]
    ?? FindRepoRoot()
    ?? builder.Environment.ContentRootPath;
var runDir = Path.Combine(repoRoot, "run");

// C-1 (волна 2/v2): data/config резолвятся ОТ КОРНЯ РЕПОЗИТОРИЯ, а не от
// ContentRootPath. Иначе каждая версия run/<id> получает собственный data/ —
// канбан и история агентов теряются при ребилде/рестарте, а prune их уничтожает.
// Явные переопределения конфигурации имеют приоритет.
var dataDirectory = builder.Configuration["Shoggoth:DataDirectory"]
    ?? Path.Combine(repoRoot, "data");
var configDirectory = builder.Configuration["Shoggoth:ConfigDirectory"]
    ?? Path.Combine(repoRoot, "config");
var serverUrl = builder.Configuration["Shoggoth:ServerUrl"]
    ?? "http://127.0.0.1:8000/v1";

// Одноразовая миграция legacy-состояния (C-1): из ContentRoot (src/Shoggoth.Host
// в dev, run/<version> в проде) в канонические repoRoot/data|config.
MigrateLegacyState(builder.Environment.ContentRootPath, repoRoot, dataDirectory, configDirectory);

// Конфиг-файлы (единый источник истины для настроек; UI читает/пишет их).
var profilesDir = Path.Combine(configDirectory, "profiles");
var serversFile = Path.Combine(configDirectory, "servers.json");
var reposFile = Path.Combine(configDirectory, "repos.json");
var toolsFile = Path.Combine(configDirectory, "tools.json");
var settingsFile = Path.Combine(configDirectory, "settings.json");
var backgroundFile = Path.Combine(configDirectory, "background.json");

// D-18 (волна 4): предупреждения загрузки конфигов/профилей видны в UI
// (баннер MainLayout), а не только в консоли — битый director.json раньше
// означал пустой экран без объяснений.
var startupNotices = new StartupNotices();
void Notice(string source, string message)
{
    Console.Error.WriteLine($"[{source}] {message}");
    startupNotices.Add($"{source}: {message}");
}

// LLM-эндпоинты (config/servers.json, DESIGN.md §5.3): при первом запуске
// создаём конфиг с дефолтным эндпоинтом из appsettings.
// W3-8: файл создаём ТОЛЬКО если его нет — битый servers.json не должен молча
// затираться дефолтом (конфиг пользователя; семья потери данных H-4).
var serversFileExists = File.Exists(serversFile);
var serverEndpoints = ServerConfigStore.Load(serversFile, message => Notice("servers", message));
if (serverEndpoints.Count == 0)
{
    serverEndpoints = [new ServerEndpoint { Id = "default", BaseUrl = serverUrl }];
    if (!serversFileExists)
    {
        ServerConfigStore.Save(serversFile, serverEndpoints);
    }
}

// Git-воркспейсы (DESIGN.md §9.1): repos.json настраиваем, worktree'ы — в data/workspaces.
var repos = RepoConfigLoader.Load(reposFile, message => Notice("repos", message));
var workspaceRoot = builder.Configuration["Shoggoth:WorkspaceDirectory"]
    ?? Path.Combine(dataDirectory, "workspaces");

// Лимиты тулз (config/tools.json, DESIGN.md §18): битый/отсутствующий файл →
// дефолты. Мутабельный синглтон: правка из UI (Настройки → Инструменты)
// действует немедленно — тулзы читают значения при каждом вызове.
var toolLimits = ToolLimitsStore.Load(toolsFile, message => Notice("tools", message));

// Настройки рантайма (config/settings.json, волна 3): сохранение промптов —
// ВЫКЛ по умолчанию (QP-паттерн SaveGenerationPrompts: промпт жжёт память).
// Мутабельный синглтон: супервайзер читает значение при каждом ходе.
var hostOptions = HostSettingsStore.Load(settingsFile, message => Notice("settings", message));

// Настройки фоновых джоб (config/background.json, BACKGROUND_JOBS.md): кап
// параллельности, endpoint'ы и системные инструкции по типам. Мутабельный
// синглтон: раннер читает значения при каждой джобе.
var backgroundOptions = BackgroundConfigStore.Load(backgroundFile, message => Notice("background", message));

var fileStore = new JsonFileStore(dataDirectory);
AtomicFile.Warning = message => Notice("atomic", message);

builder.Services.AddSingleton(startupNotices);
builder.Services.AddSingleton(fileStore);
builder.Services.AddSingleton<ITaskBoard>(_ => new JsonTaskBoard(fileStore));
builder.Services.AddSingleton<IEventLog>(_ => new FileEventLog(fileStore));
builder.Services.AddSingleton<IAgentStore>(_ => new FileAgentStore(fileStore));
// TODO-планы агентов (AGENT_TODO.md): единственная точка мутаций todo.json
// (тулза todo_write + UI/API); live-обновление UI — через LiveHub (Changed).
builder.Services.AddSingleton<TodoService>();
builder.Services.AddSingleton<InMemoryToolRegistry>();
builder.Services.AddSingleton<IToolRegistry>(sp => sp.GetRequiredService<InMemoryToolRegistry>());

// MULTIMODAL (волна 1): resolver байтов вложений (data-root-относительный путь
// → bytes). Песочница: путь обязан лежать строго внутри dataDirectory (traversal
// отсечён). Файла нет / вне песочницы / битый путь → null (клиент деградирует
// вложения в текстовую заглушку, запрос не падает).
Func<string, byte[]?> ResolveAttachment = relative =>
{
    try
    {
        var root = Path.GetFullPath(dataDirectory);
        var full = Path.GetFullPath(Path.Combine(root, relative));
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return File.Exists(full) ? File.ReadAllBytes(full) : null;
    }
    catch (Exception)
    {
        return null;
    }
};

// Кэш клиентов по base URL: один HttpClient на endpoint. Новый HttpClient на
// каждый LLM-вызов — исчерпание сокетов (TIME_WAIT) под многоагентной нагрузкой.
// RetryingLlmClient (stateless): connection-level retry с бэкоффом
// (DESIGN §5.1, волна 2, P2-5).
var llmClients = new System.Collections.Concurrent.ConcurrentDictionary<string, OpenAiLlmClient>(
    StringComparer.Ordinal);
builder.Services.AddSingleton<SlotManager>(services => new SlotManager(
    serverEndpoints,
    baseUrl => new RetryingLlmClient(
        llmClients.GetOrAdd(baseUrl, url => new OpenAiLlmClient(url, attachmentResolver: ResolveAttachment))),
    // W3-9: при удалении endpoint'а / смене его URL вытеснять запись кэша
    // старого baseUrl (иначе OpenAiLlmClient с HttpClient течёт).
    onClientEvict: baseUrl => llmClients.TryRemove(baseUrl, out _)));
builder.Services.AddSingleton(new ConfigPaths(
    configDirectory, profilesDir, serversFile, reposFile, toolsFile, dataDirectory, backgroundFile,
    settingsFile));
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
    gitWorkspace: sp.GetRequiredService<GitWorkspace>(),
    toolLimits: sp.GetRequiredService<ToolLimitsOptions>(),
    hostOptions: sp.GetRequiredService<HostRuntimeOptions>(),
    multimodal: sp.GetRequiredService<MultimodalOptions>()));
builder.Services.AddSingleton(sp => new ReviewService(
    sp.GetRequiredService<KanbanService>(),
    sp.GetRequiredService<GitWorkspace>(),
    sp.GetRequiredService<IGitService>(),
    sp.GetRequiredService<AgentSupervisor>(),
    sp.GetRequiredService<IEventLog>()));
builder.Services.AddSingleton<IProcessRunner>(sp =>
{
    var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("process");
    return new ProcessRunner(log: msg => log.LogInformation("{Message}", msg));
});
builder.Services.AddSingleton(toolLimits);
builder.Services.AddSingleton(hostOptions);
// MULTIMODAL (волна 2): лимиты загрузок/компакции. Дефолты; config-файл —
// полировка (бэклог), сейчас мутабельный синглтон без внешнего источника.
builder.Services.AddSingleton(new MultimodalOptions());
builder.Services.AddSingleton<IShellService>(sp =>
{
    var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("shell");
    return new ShellService(msg => log.LogInformation("{Message}", msg));
});
builder.Services.AddSingleton<IPtyService>(sp =>
{
    var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("shell");
    return new PtyService(msg => log.LogInformation("{Message}", msg));
});
builder.Services.AddSingleton<DetachedProcessManager>();
builder.Services.AddSingleton<AgentFileService>();
builder.Services.AddSingleton(sp => new PinnedFilesService(
    Path.Combine(dataDirectory, "pinned-files.json"),
    // D-15 (волна 4): сбой чтения — предупреждение, а не падение старта хоста.
    message => Console.Error.WriteLine($"[pinned] {message}")));
builder.Services.AddSingleton(sp => new RebuildService(
    repoRoot, runDir,
    sp.GetRequiredService<IProcessRunner>(),
    sp.GetRequiredService<AgentSupervisor>(),
    sp.GetRequiredService<KanbanService>()));

// Фоновые джобы (BACKGROUND_JOBS.md): «хвостовая» очередь низкоприоритетных
// операций на слотах. Очередь + реестр типов + раннер (наименьший приоритет слотов).
builder.Services.AddSingleton(backgroundOptions);
builder.Services.AddSingleton<IBackgroundJobStore>(_ => new JsonBackgroundJobStore(fileStore));
builder.Services.AddSingleton(sp => new BackgroundJobQueue(
    sp.GetRequiredService<IBackgroundJobStore>()));

// Версионирование описаний карточек (волна 2): отдельный стор + сервис.
builder.Services.AddSingleton<ITaskDescriptionStore>(_ => new JsonTaskDescriptionStore(fileStore));
builder.Services.AddSingleton(sp => new TaskDescriptionService(
    sp.GetRequiredService<ITaskDescriptionStore>(),
    sp.GetRequiredService<KanbanService>(),
    sp.GetRequiredService<IEventLog>()));

builder.Services.AddSingleton(sp =>
{
    var registry = new BackgroundJobTypeRegistry();
    registry.Register(new KanbanBeautifyJobType(
        sp.GetRequiredService<KanbanService>(),
        sp.GetRequiredService<TaskDescriptionService>()));
    return registry;
});
builder.Services.AddSingleton(sp => new BackgroundJobRunner(
    sp.GetRequiredService<BackgroundJobQueue>(),
    sp.GetRequiredService<BackgroundJobTypeRegistry>(),
    sp.GetRequiredService<BackgroundJobOptions>(),
    sp.GetRequiredService<SlotManager>(),
    sp.GetRequiredService<IEventLog>()));
builder.Services.AddHostedService<BackgroundJobRunnerService>();
builder.Services.AddHostedService<SupervisorWakeService>();
builder.Services.AddHostedService<DetachedProcessWatcher>();

var app = builder.Build();

// D-9 (волна 4): graceful restart — вместо Environment.Exit(42) из потока
// запроса (тулза директора / кнопка UI) хост останавливается штатно:
// hosted-сервисы получают stopping token, ходы отменяются и дописывают
// персистентность в finally; процесс завершается кодом 42, watchdog
// поднимает новую версию по pointer (маркер уже записан).
RestartRequest.Requested += () =>
{
    app.Logger.LogInformation("Запрошен рестарт — штатная остановка хоста");
    Environment.ExitCode = RestartRequest.ExitCode;
    app.Lifetime.StopApplication();
};

// D-2 (волна 4): битые JSON-файлы видны в логе и UI, а не исчезают молча.
fileStore.CorruptFile = message =>
{
    app.Logger.LogWarning("Хранилище: {Message}", message);
    Notice("storage", message);
};

// D-1 (волна 4): defense-in-depth — даже при обходе санитизации маркдауна
// браузер не исполнит инлайн-скрипты. Blazor Server обходится без inline-script
// (все скрипты — _framework/blazor.web.js, scroll.js, workspace.js).
app.Use(async (context, next) =>
{
    context.Response.Headers["Content-Security-Policy"] =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; " +
        "img-src 'self' data: http: https:; connect-src 'self' ws: wss:; " +
        "frame-ancestors 'none'; base-uri 'self'";
    await next();
});

// Локалхост-приложение: JS/CSS браузер не должен кэшировать молча. Иначе
// после подмены версии watchdog'ом браузер выполняет СТАРЫЙ скрипт (без
// cache-busting у <script src>): новый серверный код зовёт функцию, которой
// в старом JS нет → JSException и смерть circuit (инцидент: stale
// workspace.js без pinBodies). no-cache = ревалидация каждый запрос:
// ETag/Last-Modified проставляет сам middleware, неизменное отдаётся 304.
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        var path = ctx.Context.Request.Path.Value;
        if (path is not null
            && (path.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".mjs", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".css", StringComparison.OrdinalIgnoreCase)))
        {
            ctx.Context.Response.Headers.CacheControl = "no-cache";
        }
    },
});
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
    profilesDir, message =>
    {
        app.Logger.LogWarning("Профиль: {Message}", message);
        Notice("profile", message);
    });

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

// Базовый набор тулз (DESIGN.md §18, docs/internal/research/qwenplayground/tools-inventory.md):
// руки агента (файлы) и shell. PTY — только Windows (ConPTY).
FileTools.RegisterAll(
    app.Services.GetRequiredService<InMemoryToolRegistry>(),
    app.Services.GetRequiredService<ToolLimitsOptions>());

ShellTools.RegisterAll(
    app.Services.GetRequiredService<InMemoryToolRegistry>(),
    app.Services.GetRequiredService<ToolLimitsOptions>(),
    app.Services.GetRequiredService<IShellService>(),
    app.Services.GetRequiredService<DetachedProcessManager>());

if (OperatingSystem.IsWindows())
{
    PtyTools.RegisterAll(
        app.Services.GetRequiredService<InMemoryToolRegistry>(),
        app.Services.GetRequiredService<IPtyService>(),
        app.Services.GetRequiredService<DetachedProcessManager>());
}

app.Services.GetRequiredService<InMemoryToolRegistry>().Register(
    new RebuildTool(app.Services.GetRequiredService<RebuildService>()));

// TODO-план агента (AGENT_TODO.md): одна тулза todo_write (весь список).
// Профили не трогаем: allowedTools=[] у director/worker — всё разрешено.
app.Services.GetRequiredService<InMemoryToolRegistry>().Register(
    new TodoWriteTool(app.Services.GetRequiredService<TodoService>()));

// Выход detach/PTY-процесса → уведомление агенту (inbox + wake). Батч: все
// выходы одного цикла поллинга — одно сообщение на агента. Мёртвому агенту
// уведомление не нужно; ошибка Send не роняет поллинг и не съедает батч:
// каждая группа изолирована (агент мог быть убит между IsAgentAlive и Send),
// сбой рапортует OnError (культура W5-6 волны 5).
var detachedManager = app.Services.GetRequiredService<DetachedProcessManager>();
var agentStore = app.Services.GetRequiredService<IAgentStore>();

// Реестр detach-процессов переживает рестарт хоста (processes.json в каталоге
// агента): выжившие перерегистрируются, смерти простоя репортятся агенту.
detachedManager.ResolveRecordsPath = agentId =>
    agentStore.ResolveAgentPath(agentId.Value, Path.Combine("detach", "processes.json"));

detachedManager.OnExit = exits =>
{
    foreach (var group in exits.GroupBy(exit => exit.AgentId))
    {
        try
        {
            if (!supervisor.IsAgentAlive(group.Key))
            {
                continue;
            }

            var text = group.Count() == 1
                ? FormatDetachedExit(group.Single())
                : "Фоновые процессы завершились:\n"
                    + string.Join("\n", group.Select(exit => "- " + FormatDetachedExit(exit)));
            supervisor.Send(group.Key, text, from: Actors.Runtime);
        }
        catch (Exception ex)
        {
            detachedManager.OnError?.Invoke(
                $"DetachedProcessManager: сбой уведомления агента {group.Key.Value}: {ex.Message}");
        }
    }
};
detachedManager.OnError = message =>
    Console.Error.WriteLine($"[detached] {message}");

var restoredSessions = supervisor.RestoreSessions();
app.Logger.LogInformation("Восстановлено сессий агентов: {Restored}", restoredSessions);

// Перерегистрировать detach-процессы, пережившие рестарт (уведомления о их
// выходах продолжают работать; смерти во время простоя уйдут в inbox агентов).
foreach (var session in supervisor.Sessions)
{
    detachedManager.LoadAgent(session.Agent.Id);
}

if (supervisor.DirectorId is null && profiles.Any(profile => profile.Id == DefaultProfiles.Director))
{
    supervisor.Spawn(DefaultProfiles.Director, "Директор", persistent: true);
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

// Строка уведомления о завершении detach-процесса. ExitCode < 0 — код неизвестен
// (процесс умер, пока хост был остановлен, либо хендл уже недоступен).
static string FormatDetachedExit(Shoggoth.Core.Tools.Shell.DetachedExit exit)
{
    var code = exit.ExitCode >= 0
        ? $"код выхода {exit.ExitCode}"
        : "код выхода неизвестен (процесс завершился, пока хост был остановлен)";
    return $"pid {exit.Pid} ({exit.Command}): {code}. Лог: {exit.LogPath}";
}

// Одноразовая миграция legacy-состояния (C-1): из ContentRoot (src/Shoggoth.Host
// в dev, run/<version> в проде) в канонические repoRoot/data|config. Best-effort:
// копируем только если приёмник пуст, worktree не трогаем (git-метаданные
// привязаны к абсолютным путям — пересоздаются при назначении задачи).
void MigrateLegacyState(string contentRoot, string root, string dataDir, string configDir)
{
    if (Path.GetFullPath(contentRoot)
        .Equals(Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase))
    {
        return; // ContentRoot == корень репо — мигрировать нечего
    }

    try
    {
        MigrateTree(Path.Combine(contentRoot, "data"), dataDir, skipDirNames: ["workspaces"]);
        MigrateTree(Path.Combine(contentRoot, "config"), configDir, skipDirNames: []);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[migrate] не удалось перенести legacy-состояние: {ex.Message}");
    }
}

void MigrateTree(string source, string target, string[] skipDirNames)
{
    if (!Directory.Exists(source) || Directory.Exists(target))
    {
        return; // приёмник уже есть — не перетираем (миграция одноразовая)
    }

    if (!Directory.EnumerateFileSystemEntries(source).Any())
    {
        return; // источник пуст
    }

    Directory.CreateDirectory(target);
    foreach (var dir in Directory.EnumerateDirectories(source))
    {
        if (skipDirNames.Contains(Path.GetFileName(dir), StringComparer.OrdinalIgnoreCase))
        {
            continue;
        }

        CopyTree(dir, Path.Combine(target, Path.GetFileName(dir)));
    }

    foreach (var file in Directory.EnumerateFiles(source))
    {
        File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
    }

    Console.Error.WriteLine($"[migrate] {source} → {target}");
}

void CopyTree(string source, string target)
{
    Directory.CreateDirectory(target);
    foreach (var file in Directory.EnumerateFiles(source))
    {
        File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
    }

    foreach (var dir in Directory.EnumerateDirectories(source))
    {
        CopyTree(dir, Path.Combine(target, Path.GetFileName(dir)));
    }
}