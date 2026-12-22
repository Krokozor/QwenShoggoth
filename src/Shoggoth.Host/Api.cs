using System.Text.Json;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Background;
using Shoggoth.Core.Board;
using Shoggoth.Core.Browser;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Events;
using Shoggoth.Core.Git;
using Shoggoth.Core.Projects;
using Shoggoth.Core.Review;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Storage;
using Shoggoth.Core.Todo;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Images;
using Shoggoth.Core.Security;
using TaskStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Host;

/// <summary>
/// Минимальный HTTP API (DESIGN.md §10): канбан и агенты. Человек —
/// first-class участник: его действия порождают те же события, что и
/// tool-вызовы агентов.
///
/// PROJECTS (волна 2): все эндпоинты скоупятся АКТИВНЫМ проектом
/// (ProjectRegistry.Active). Волна 3: /api/projects CRUD + выбор проекта
/// (query-параметр / заголовок X-Project) для внешних скриптов.
/// </summary>
public static partial class Api
{
    public static void MapShoggothApi(this WebApplication app)
    {
        var projects = app.Services.GetRequiredService<ProjectRegistry>();

        MapProjectsApi(app, projects);
        MapBoardApi(app, projects);
        MapBoardV2Api(app, projects);
        MapBackgroundApi(app, projects);
        MapBrowserApi(app, projects);
        MapAgentsApi(app, projects);
    }

    /// <summary>Проектов нет (все удалены) — 409 вместо тихого 404.</summary>
    private static IResult NoProject() =>
        Results.Conflict(new { error = "Проект не выбран (проектов нет)" });

    // ── Браузер: WS-пампинг takeover'а (BROWSER.md §6) ──────────────────────

    /// <summary>
    /// Политика кэша превью-скриншотов: Ttl — окно актуальности записи
    /// (превью ноды и оверлей опрашивают часто, переснимать каждый раз
    /// незачем); StaleAfter — через сколько запись вычищается при записи
    /// (PNG не крошечные, статик не должен расти бесконечно).
    /// </summary>
    private static readonly TimeSpan ThumbCacheTtl = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ThumbCacheStaleAfter = TimeSpan.FromMinutes(1);

    /// <summary>Качество JPEG кадров live-стрима (превью вьюпорта ~5 fps).</summary>
    private const int StreamFrameQuality = 70;

    /// <summary>Пауза между кадрами live-стрима: ~5 fps (см. StreamFrameQuality).</summary>
    private static readonly TimeSpan FramePumpInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>Кэш превью-скриншотов (эндпоинт thumb): ключ — id агента.</summary>
    private static readonly ConcurrentDictionary<string, (DateTime At, byte[] Png)>
        BrowserThumbCache = new(StringComparer.Ordinal);

    private static readonly JsonSerializerOptions BrowserWsJsonOptions =
        new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Поток кадров: JPEG-скриншоты вьюпорта (~5 fps) бинарными WS-фреймами.
    /// Завершается при закрытии вкладки/браузера (ошибка кадра) или отмене.
    /// </summary>
    private static async Task FramePumpAsync(
        IBrowserHub hub, AgentId id, WebSocket ws, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            // Вкладка пропала (агента убили, вкладку закрыли, браузер упал) —
            // стрим окончен. Без проверки ScreenshotFrameAsync воскресил бы
            // вкладку ленивым спавном (RunAsync) — зомби-вкладка на стриме.
            if (!hub.HasPage(id))
            {
                return;
            }

            var frame = await hub.ScreenshotFrameAsync(id, quality: StreamFrameQuality, ct);
            if (!frame.Ok)
            {
                return; // вкладка/браузер исчезли — стрим окончен
            }

            await ws.SendAsync(frame.Value!, WebSocketMessageType.Binary, true, ct);
            await Task.Delay(FramePumpInterval, ct);
        }
    }

    /// <summary>
    /// Поток ввода: JSON-сообщения клиента → события Playwright (mouse/wheel/key).
    /// Ошибки отдельных событий (пропала вкладка, незнакомый ключ) не рвут стрим.
    /// </summary>
    private static async Task InputPumpAsync(
        IBrowserHub hub, AgentId id, WebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await ws.CloseAsync(
                        WebSocketCloseStatus.NormalClosure, string.Empty, CancellationToken.None);
                    return;
                }

                ms.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            BrowserInputMessage? message;
            try
            {
                message = JsonSerializer.Deserialize<BrowserInputMessage>(
                    ms.ToArray(), BrowserWsJsonOptions);
            }
            catch (JsonException)
            {
                continue; // мусор — игнор
            }

            if (message is null)
            {
                continue;
            }

            // Вкладка пропала — сессия takeover'а окончена: без проверки
            // события воскресили бы вкладку ленивым спавном (RunAsync).
            if (!hub.HasPage(id))
            {
                return;
            }

            try
            {
                switch (message.Kind)
                {
                    case "mouse":
                        await hub.SendMouseAsync(
                            id, message.Event ?? "move",
                            message.X ?? 0, message.Y ?? 0,
                            message.Button ?? "left", ct);
                        break;
                    case "wheel":
                        await hub.ScrollAsync(id, message.DeltaX ?? 0, message.DeltaY ?? 0, ct);
                        break;
                    case "key":
                        if (!string.IsNullOrEmpty(message.Key))
                        {
                            await hub.SendKeyAsync(id, message.Event ?? "down", message.Key, ct);
                        }

                        break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.Error.WriteLine($"[browser] takeover-ввод: {ex.Message}");
            }
        }
    }

    private static async Task SendTextAsync(WebSocket ws, string text, CancellationToken ct) =>
        await ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, ct);

    /// <summary>Сообщение ввода takeover'а (клиент → сервер, JSON).</summary>
    private sealed record BrowserInputMessage(
        string? Kind,
        string? Event,
        double? X,
        double? Y,
        string? Button,
        double? DeltaX,
        double? DeltaY,
        string? Key);

    /// <summary>
    /// MULTIMODAL (волна 2): путь вложения обязан лежать внутри
    /// agents/&lt;id&gt;/uploads/ этого агента (data-root-относительный). Клиенту
    /// не верим: отссекаем traversal («..») и чужие каталоги. Нормализуем
    /// разделители (Windows «\» → «/») для проверки префикса.
    /// </summary>
    private static bool IsWithinUploads(string path, string agentId)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        var normalized = path.Replace('\\', '/');
        return normalized.StartsWith(
            $"{AgentFileNames.AgentsDir}/{agentId}/{AgentFileNames.UploadsDir}/",
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Отправитель сообщения допустим: «human» либо «agent:{id}», где агент
    /// сейчас жив (мёртвый/выдуманный id — попытка подделки, 400).
    /// </summary>
    private static bool IsValidSender(string from, AgentSupervisor supervisor)
    {
        if (string.Equals(from, Actors.Human, StringComparison.Ordinal))
        {
            return true;
        }

        if (Actors.IsAgent(from))
        {
            var agentId = Actors.ParseAgentId(from);
            return agentId is not null && supervisor.IsAgentAlive(new AgentId(agentId));
        }

        return false;
    }

    /// <summary>
    /// Content-type для отдачи картинки по расширению (data-эндпоинт).
    /// ext→mime — из <see cref="ImageMimes"/> (единый источник с тулзами);
    /// неизвестное расширение — octet-stream (отдача не ломается, но и не
    /// притворяется картинкой).
    /// </summary>
    private static string ContentTypeForImage(string path) =>
        ImageMimes.TryGet(path, out var mime) ? mime : "application/octet-stream";
}

// ── DTO ──────────────────────────────────────────────────────────────────

public sealed record CreateProjectRequest(string? Name);

public sealed record RenameProjectRequest(string Name);

/// <summary>Плоское представление проекта для API (PROJECTS.md волна 3).</summary>
public sealed record ProjectView(
    string Id,
    string Name,
    string NameSource,
    string Status,
    bool Active,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastActiveAt)
{
    public static ProjectView From(ProjectRegistry registry, ProjectContainer container) => new(
        container.Project.Id,
        container.Project.Name,
        container.Project.NameSource.ToString(),
        container.Project.Status.ToString(),
        ReferenceEquals(registry.Active, container),
        container.Project.CreatedAt,
        container.Project.LastActiveAt);
}

public sealed record CreateTaskRequest(string Title, string? Description, int Priority, string? AcceptanceCriteria);

public sealed record MoveTaskRequest(string Status, string? Reason = null);

public sealed record AssignTaskRequest(string? Agent);

public sealed record ReviewRequest(string Verdict, string? Comments);

public sealed record SpawnAgentRequest(string ProfileId, string? Name, bool Persistent, string? TaskId);

public sealed record SendMessageRequest(string Text, string? From, List<AttachmentRef>? Attachments);

/// <summary>
/// Ссылка на уже загруженное вложение (MULTIMODAL волна 2): путь из ответа
/// upload-эндпоинта. Сервер валидирует, что путь внутри uploads/ агента.
/// </summary>
public sealed record AttachmentRef(string Path, string Mime, long Size);

/// <summary>Полное замещение TODO-плана агента (AGENT_TODO.md): весь список.</summary>
public sealed record TodoWriteRequest(List<TodoItemDto>? Todos);

public sealed record TodoItemDto(string Content, string? Status);

public sealed record BeautifyRequest(
    string? Instruction,
    string? Selection,
    bool Reroll,
    string? BaseVersionId = null);

public sealed record EditDescriptionRequest(string? Text);

/// <summary>Навигация вкладки браузера агента из UI (owner-навигация, BROWSER.md §6).</summary>
public sealed record BrowserNavigateRequest(string? Action, string? Url);

/// <summary>Плоское представление сессии агента для API (без разговора).</summary>
public sealed record AgentView(
    string Id,
    string Name,
    string ProfileId,
    string State,
    string? CurrentTaskId,
    string? LastReport,
    int InboxCount,
    bool Running)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SlotWait? SlotWait { get; init; }

    public static AgentView From(AgentSession session) => new(
        session.Agent.Id.Value,
        session.Agent.Name,
        session.Agent.ProfileId,
        session.Agent.State.ToString(),
        session.Agent.CurrentTaskId,
        session.LastReport,
        session.Inbox.Count,
        session.Running);
}
