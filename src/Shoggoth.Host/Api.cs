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
public static class Api
{
    public static void MapShoggothApi(this WebApplication app)
    {
        var projects = app.Services.GetRequiredService<ProjectRegistry>();

        // ── Проекты (PROJECTS.md волна 3) ─────────────────────────────────
        // UI работает через DI (MainLayout → ProjectRegistry напрямую); HTTP —
        // для внешних скриптов/харнесса.

        app.MapGet("/api/projects", () =>
            Results.Ok(projects.Containers.Select(c => ProjectView.From(projects, c)).ToList()));

        app.MapPost("/api/projects", (CreateProjectRequest request) =>
        {
            var container = projects.Create(request.Name);
            return Results.Created(
                $"/api/projects/{container.Project.Id}",
                ProjectView.From(projects, container));
        });

        app.MapPost("/api/projects/{id}/switch", (string id) =>
            projects.SetActive(id)
                ? Results.Ok(new { ok = true })
                : Results.NotFound());

        app.MapPut("/api/projects/{id}", (string id, RenameProjectRequest request) =>
        {
            if (string.IsNullOrWhiteSpace(request.Name))
            {
                return Results.BadRequest("name обязателен");
            }

            return projects.Rename(id, request.Name.Trim())
                ? Results.Ok(new { ok = true })
                : Results.NotFound();
        });

        app.MapDelete("/api/projects/{id}", async (string id) =>
            await projects.DeleteAsync(id)
                ? Results.Ok(new { ok = true })
                : Results.NotFound());

        // ── Канбан ────────────────────────────────────────────────────────

        app.MapGet("/api/board", (string? status) =>
        {
            var p = projects.Active;
            if (p is null)
            {
                return NoProject();
            }

            if (status is null)
            {
                return Results.Ok(p.Kanban.List());
            }

            if (!TaskStatusParser.TryParse(status, out var parsed))
            {
                return Results.BadRequest($"Неизвестный статус: {status}");
            }

            return Results.Ok(p.Kanban.List(parsed));
        });

        app.MapPost("/api/board", (CreateTaskRequest request) =>
        {
            var p = projects.Active;
            if (p is null)
            {
                return NoProject();
            }

            if (string.IsNullOrWhiteSpace(request.Title))
            {
                return Results.BadRequest("title обязателен");
            }

            var card = p.Kanban.Create(
                request.Title,
                Actors.Human,
                request.Description ?? "",
                priority: request.Priority,
                acceptanceCriteria: request.AcceptanceCriteria ?? "");
            return Results.Created($"/api/board/{card.Id}", card);
        });

        app.MapPost("/api/board/{id}/move", (string id, MoveTaskRequest request) =>
        {
            var p = projects.Active;
            if (p is null)
            {
                return NoProject();
            }

            if (!TaskStatusParser.TryParse(request.Status, out TaskStatus status))
            {
                return Results.BadRequest($"Неизвестный статус: {request.Status}");
            }

            try
            {
                var card = p.Kanban.Move(id, status, Actors.Human, request.Reason);
                return card is null ? Results.NotFound() : Results.Ok(card);
            }
            catch (InvalidOperationException ex)
            {
                // Недопустимый переход состояний канбана (волна 2, P3-16).
                return Results.BadRequest(ex.Message);
            }
        });

        app.MapPost("/api/board/{id}/assign", async (string id, AssignTaskRequest request) =>
        {
            var p = projects.Active;
            if (p is null)
            {
                return NoProject();
            }

            if (p.Kanban.Find(id) is null)
            {
                return Results.NotFound();
            }

            if (string.IsNullOrWhiteSpace(request.Agent))
            {
                try
                {
                    return Results.Ok(p.Kanban.Assign(id, null, Actors.Human));
                }
                catch (InvalidOperationException ex)
                {
                    return Results.Conflict(new { message = ex.Message });
                }
            }

            var session = p.Supervisor.FindAgent(request.Agent);
            if (session is null)
            {
                return Results.NotFound($"Агент '{request.Agent}' не найден");
            }

            try
            {
                await p.Supervisor.AssignTask(session.Agent.Id, id);
            }
            catch (InvalidOperationException ex)
            {
                // W3-12: агент мог быть убит между FindAgent и AssignTask
                // (Send → GetSession бросает). Раньше — необработанный 500.
                return Results.BadRequest(new { message = ex.Message });
            }

            return Results.Ok(p.Kanban.Find(id));
        });

        app.MapPost("/api/board/{id}/review", async (string id, ReviewRequest request) =>
        {
            var p = projects.Active;
            if (p is null)
            {
                return NoProject();
            }

            if (!ReviewService.TryParseVerdict(request.Verdict, out var verdict))
            {
                return Results.BadRequest($"Неизвестный verdict: {request.Verdict} (approve/reject)");
            }

            try
            {
                var result = await p.Review.ReviewAsync(id, verdict, request.Comments, Actors.Human);
                return result.Success
                    ? Results.Ok(new { message = result.Message })
                    : Results.BadRequest(new { message = result.Message });
            }
            catch (InvalidOperationException ex)
            {
                // Задача/агент исчезли между проверкой и действием (волна 2, P2-8):
                // раньше сюда приходил необработанный 500.
                return Results.BadRequest(new { message = ex.Message });
            }
        });

        app.MapPost("/api/board/{id}/merge", async (string id) =>
        {
            var p = projects.Active;
            if (p is null)
            {
                return NoProject();
            }

            var result = await p.Review.MergeManuallyAsync(id, Actors.Human);
            return result.Success
                ? Results.Ok(new { message = result.Message })
                : Results.BadRequest(new { message = result.Message });
        });

        // ── Версии описания + бьютифай (BACKGROUND_JOBS.md волна 2) ──────

        // Бьютифай: поставить фоновую джобу в очередь. Оригинал фиксируется ДО
        // enqueue (иначе генерация затрёт пред-генерационный текст как «текущий»).
        app.MapPost("/api/board/{id}/beautify", (string id, BeautifyRequest request) =>
        {
            var p = projects.Active;
            if (p is null)
            {
                return NoProject();
            }

            var card = p.Kanban.Find(id);
            if (card is null)
            {
                return Results.NotFound();
            }

            if (string.IsNullOrWhiteSpace(request.Instruction))
            {
                return Results.BadRequest("instruction обязателен");
            }

            p.Descriptions.EnsureOriginal(card);
            var payload = JsonSerializer.Serialize(new
            {
                taskId = id,
                instruction = request.Instruction,
                selection = request.Selection,
                reroll = request.Reroll,
                baseVersionId = request.BaseVersionId,
            });
            var job = p.BackgroundRunner.Enqueue(
                KanbanBeautifyJobType.TypeId,
                payload,
                [new BackgroundJobStep { Instruction = request.Instruction }]);
            return Results.Accepted($"/api/background/jobs/{job.Id}", new { jobId = job.Id });
        });

        app.MapGet("/api/board/{id}/versions", (string id) =>
        {
            var p = projects.Active;
            return p is null ? NoProject() : Results.Ok(p.Descriptions.List(id));
        });

        app.MapPost("/api/board/{id}/versions/{vid}/select", (string id, string vid) =>
        {
            var p = projects.Active;
            return p is null
                ? NoProject()
                : p.Descriptions.Select(id, vid, Actors.Human)
                    ? Results.Ok(new { ok = true })
                    : Results.NotFound();
        });

        app.MapPost("/api/board/{id}/versions/{vid}/hide", (string id, string vid) =>
        {
            var p = projects.Active;
            return p is null
                ? NoProject()
                : p.Descriptions.Hide(id, vid, Actors.Human)
                    ? Results.Ok(new { ok = true })
                    : Results.BadRequest(new { message = "версия не найдена или это оригинал" });
        });

        // Ручная правка описания (инлайн-редактор) → новая версия source=Manual.
        app.MapPut("/api/board/{id}/description", (string id, EditDescriptionRequest request) =>
        {
            var p = projects.Active;
            if (p is null)
            {
                return NoProject();
            }

            var card = p.Kanban.Find(id);
            if (card is null)
            {
                return Results.NotFound();
            }

            p.Descriptions.EnsureOriginal(card);
            var version = p.Descriptions.Add(id, request.Text ?? "", DescriptionVersionSource.Manual, null, Actors.Human);
            return Results.Ok(new { versionId = version.Id });
        });

        // Очередь фоновых джоб (дашборд/диагностика). Одиночный GET — цель
        // Location-заголовка POST beautify.
        app.MapGet("/api/background/jobs", () =>
        {
            var p = projects.Active;
            return p is null ? NoProject() : Results.Ok(p.Background.List());
        });

        app.MapGet("/api/background/jobs/{id}", (string id) =>
        {
            var p = projects.Active;
            return p is null
                ? NoProject()
                : p.Background.Get(id) is { } job
                    ? Results.Ok(job)
                    : Results.NotFound();
        });

        // ── Файлы агента (UI_PLAN §B4) ────────────────────────────────────

        app.MapGet("/api/agents/{id}/files", (string id) =>
        {
            var p = projects.Active;
            if (p is null)
            {
                return NoProject();
            }

            var agentId = new AgentId(id);
            return Results.Ok(new
            {
                root = p.Files.ResolveRoot(agentId),
                paths = p.Files.List(agentId),
            });
        });

        app.MapGet("/api/agents/{id}/file", (string id, string path) =>
        {
            var p = projects.Active;
            if (p is null)
            {
                return NoProject();
            }

            var (ok, content, error) = p.Files.Read(new AgentId(id), path);
            return ok
                ? Results.Ok(new { path, content })
                : Results.BadRequest(new { error });
        });

        // ── Браузер (BROWSER.md волна 3) ─────────────────────────────────────
        // Наблюдение и управление вкладкой агента из UI: state (url/title),
        // thumb (скриншот-превью, кэш 5 с), navigate (owner-навигация мимо
        // гарда — гард проверяют тулзы, не хаб), WS /ws/browser/{agentId}
        // (takeover: стрим кадров + форвард ввода, гард на время сессии).

        app.MapGet("/api/agents/{id}/browser/state", async (string id, HttpContext ctx) =>
        {
            var hub = ctx.RequestServices.GetService<IBrowserHub>();
            if (hub is null)
            {
                return Results.NotFound(new { error = "браузер выключен (config/browser.json)" });
            }

            var info = await hub.GetPageInfoAsync(new AgentId(id));
            return info is null
                ? Results.Ok(new { alive = false, url = (string?)null, title = (string?)null })
                : Results.Ok(new { alive = true, url = info.Value.Url, title = info.Value.Title });
        });

        app.MapGet("/api/agents/{id}/browser/thumb", async (string id, HttpContext ctx, CancellationToken ct) =>
        {
            var hub = ctx.RequestServices.GetService<IBrowserHub>();
            if (hub is null)
            {
                return Results.NotFound(new { error = "браузер выключен (config/browser.json)" });
            }

            var agentId = new AgentId(id);
            if (!hub.HasPage(agentId))
            {
                return Results.NotFound(new { error = "вкладки нет" });
            }

            // Кэш превью: см. ThumbCacheTtl/ThumbCacheStaleAfter.
            var now = DateTime.UtcNow;
            if (BrowserThumbCache.TryGetValue(id, out var cached)
                && now - cached.At < ThumbCacheTtl)
            {
                return Results.File(cached.Png, "image/png");
            }

            var shot = await hub.ScreenshotAsync(agentId, fullPage: false, ct);
            if (!shot.Ok)
            {
                return Results.NotFound(new { error = shot.Error });
            }

            // Чистка при записи: записи мёртвых агентов не переиспользуются
            // (см. ThumbCacheStaleAfter).
            foreach (var stale in BrowserThumbCache
                         .Where(pair => now - pair.Value.At > ThumbCacheStaleAfter)
                         .Select(pair => pair.Key)
                         .ToList())
            {
                BrowserThumbCache.TryRemove(stale, out _);
            }

            BrowserThumbCache[id] = (now, shot.Value!);
            return Results.File(shot.Value!, "image/png");
        });

        app.MapPost("/api/agents/{id}/browser/navigate", async (
            string id, BrowserNavigateRequest request, HttpContext ctx, CancellationToken ct) =>
        {
            var hub = ctx.RequestServices.GetService<IBrowserHub>();
            if (hub is null)
            {
                return Results.NotFound(new { error = "браузер выключен (config/browser.json)" });
            }

            var agentId = new AgentId(id);
            if (!hub.HasPage(agentId))
            {
                return Results.NotFound(new { error = "вкладки нет" });
            }

            var action = (request.Action ?? "goto").Trim().ToLowerInvariant() switch
            {
                "back" => BrowserNavAction.Back,
                "forward" => BrowserNavAction.Forward,
                "reload" => BrowserNavAction.Reload,
                _ => BrowserNavAction.Goto,
            };

            var outcome = await hub.NavigateAsync(agentId, request.Url, action, ct);
            return outcome.Ok
                ? Results.Ok(new { url = outcome.Value!.Url, title = outcome.Value.Title })
                : Results.BadRequest(new { error = outcome.Error });
        });

        app.Map("/ws/browser/{agentId}", async (HttpContext http, string agentId, CancellationToken ct) =>
        {
            var hub = http.RequestServices.GetService<IBrowserHub>();
            if (hub is null || !http.WebSockets.IsWebSocketRequest)
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            var id = new AgentId(agentId);

            // Takeover — только живой вкладки: иначе WS-подключение могло бы
            // спавнить браузер для несуществующего/мёртвого агента.
            if (!hub.HasPage(id))
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                await http.Response.WriteAsync("у агента нет открытой вкладки браузера");
                return;
            }

            // Один владелец на вкладку (BROWSER.md §6): повторный takeover —
            // вежливый отказ и закрытие.
            if (!hub.TryBeginTakeover(id))
            {
                using var reject = await http.WebSockets.AcceptWebSocketAsync();
                try
                {
                    await SendTextAsync(
                        reject,
                        """{"type":"error","message":"владелец уже управляет браузером"}""",
                        ct);
                }
                catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
                {
                    // Клиент отвалился, не дождавшись отказа — не беда.
                }

                return;
            }

            WebSocket ws;
            try
            {
                ws = await http.WebSockets.AcceptWebSocketAsync();
            }
            catch
            {
                // Клиент отвалился до accept — гард не оставляем висеть,
                // иначе мутящие тулзы агента отклоняются вечно.
                hub.EndTakeover(id);
                throw;
            }

            using (ws)
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                try
                {
                    var frames = FramePumpAsync(hub, id, ws, linked.Token);
                    var input = InputPumpAsync(hub, id, ws, linked.Token);
                    await Task.WhenAny(frames, input);
                    linked.Cancel(); // второй пампинг останавливаем
                    try
                    {
                        await Task.WhenAll(frames, input);
                    }
                    catch (Exception ex) when (ex is OperationCanceledException or WebSocketException)
                    {
                        // штатное завершение
                    }
                }
                catch (WebSocketException)
                {
                    // клиент отвалился
                }
                catch (OperationCanceledException)
                {
                    // shutdown
                }
                finally
                {
                    hub.EndTakeover(id);
                }
            }
        });

        // ── Агенты ────────────────────────────────────────────────────────

        app.MapGet("/api/agents", () =>
        {
            var p = projects.Active;
            return p is null
                ? NoProject()
                : Results.Ok(p.Supervisor.Sessions.Select(session => AgentView.From(session) with
                {
                    SlotWait = p.Supervisor.QueueFor(session.Agent.Id)
                }).ToList());
        });

        app.MapPost("/api/agents", async (SpawnAgentRequest request, CancellationToken token) =>
        {
            var p = projects.Active;
            if (p is null)
            {
                return NoProject();
            }

            if (string.IsNullOrWhiteSpace(request.ProfileId))
            {
                return Results.BadRequest("profileId обязателен");
            }

            try
            {
                var id = await p.Supervisor.SpawnAndAssignAsync(
                    request.ProfileId,
                    string.IsNullOrWhiteSpace(request.Name) ? request.ProfileId : request.Name,
                    request.Persistent,
                    request.TaskId, Actors.Human, cancellationToken: token);
                return Results.Created($"/api/agents/{id.Value}", new { id = id.Value });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(ex.Message);
            }
        });

        app.MapPost("/api/agents/{id}/messages", (string id, SendMessageRequest request) =>
        {
            var p = projects.Active;
            if (p is null)
            {
                return NoProject();
            }

            var session = p.Supervisor.FindAgent(id);
            if (session is null)
            {
                return Results.NotFound();
            }

            if (string.IsNullOrWhiteSpace(request.Text))
            {
                return Results.BadRequest("text обязателен");
            }

            // MULTIMODAL (волна 2): вложения валидируем (путь строго внутри
            // uploads/ этого агента — клиенту не верим), затем прокидываем в
            // inbox как ссылки (ChatAttachment), не base64.
            List<ChatAttachment>? attachments = null;
            if (request.Attachments is { Count: > 0 })
            {
                attachments = [];
                foreach (var a in request.Attachments)
                {
                    if (!IsWithinUploads(a.Path, id))
                    {
                        return Results.BadRequest(
                            new { error = $"путь вне uploads агента: {a.Path}" });
                    }

                    attachments.Add(new ChatAttachment
                    {
                        Path = a.Path,
                        Mime = a.Mime,
                        SizeBytes = a.Size,
                    });
                }
            }

            // Аудит: From не доверяем клиенту — подделка «agent:{id}» позволила
            // бы инъекцию сообщений от имени другого агента (prompt injection в
            // контекст: «директор» может сказать воркеру что угодно). Разрешены
            // human и ЖИВЫЕ агенты; прочее — 400. UI шлёт human/пусто.
            var from = string.IsNullOrWhiteSpace(request.From) ? Actors.Human : request.From.Trim();
            if (!IsValidSender(from, p.Supervisor))
            {
                return Results.BadRequest(
                    new { error = $"недопустимый отправитель: {from} (human или живой агент)" });
            }

            try
            {
                p.Supervisor.Send(
                    session.Agent.Id,
                    request.Text,
                    from,
                    attachments: attachments);
            }
            catch (InvalidOperationException ex)
            {
                // W3-12: агент мог быть убит между FindAgent и Send.
                return Results.NotFound(new { message = ex.Message });
            }

            return Results.Ok(new { ok = true });
        });

        // MULTIMODAL (волна 2): загрузка вложения. Отдельный шаг от отправки
        // сообщения: сохранение в uploads/ (каталог проекта агента), ответ
        // {path, mime, size, name} — path уходит в SendMessageRequest.
        // MIME здесь НЕ фильтруем: единая кнопка 📎 принимает любой тип, а
        // multimodal/attachment разделение происходит при отправке
        // (ChatAttachments.PrepareSend: картинки-whitelist → image-часть,
        // прочее → <attachment path> в тексте). Ограничение — только размер.
        app.MapPost("/api/agents/{id}/attachments", async (
            string id,
            HttpRequest request,
            MultimodalOptions options) =>
        {
            var p = projects.Active;
            if (p is null)
            {
                return NoProject();
            }

            var session = p.Supervisor.FindAgent(id);
            if (session is null)
            {
                return Results.NotFound();
            }

            var form = await request.ReadFormAsync();
            var file = form.Files.FirstOrDefault();
            if (file is null || file.Length == 0)
            {
                return Results.BadRequest(new { error = "file обязателен (multipart, поле file)" });
            }

            var mime = file.ContentType;
            if (file.Length > options.MaxUploadBytes)
            {
                return Results.BadRequest(
                    new { error = $"файл {file.Length} байт > лимит {options.MaxUploadBytes}" });
            }

            await using var ms = new MemoryStream();
            await file.CopyToAsync(ms);
            var bytes = ms.ToArray();

            var path = p.Agents.SaveUpload(id, file.FileName, bytes);
            return Results.Created(
                $"/api/agents/{id}/attachments",
                new { path, mime, size = bytes.Length, name = file.FileName });
        });

        // MULTIMODAL (волна 2): отдача байтов загруженной картинки для <img src>
        // в UI. Путь data-root-относительный (agents/<id>/uploads/<file>);
        // песочница — строго uploads/ этого агента (cross-agent read отсечён).
        app.MapGet("/api/agents/{id}/data", (string id, string path) =>
        {
            var p = projects.Active;
            if (p is null)
            {
                return NoProject();
            }

            if (!IsWithinUploads(path, id))
            {
                return Results.NotFound();
            }

            var bytes = p.Agents.ReadDataFile(path);
            return bytes is null
                ? Results.NotFound()
                : Results.Bytes(bytes, ContentTypeForImage(path));
        });

        app.MapGet("/api/projects/{project}/agents/{id}/output/{name}", async (string project, string id, string name, CancellationToken token) =>
        {
            var active = projects.Active;
            if (active == null || active.Project.Id != project) return Results.NotFound();
            var path = new OutputSearch(active.Agents).Resolve(id, name);
            if (path == null) return Results.NotFound();
            var text = SecretRedactor.Redact(await File.ReadAllTextAsync(path, token));
            return Results.File(Encoding.UTF8.GetBytes(text), "text/plain", name);
        });

        app.MapPost("/api/agents/{id}/kill", async (string id) =>
        {
            var p = projects.Active;
            if (p is null)
            {
                return NoProject();
            }

            var session = p.Supervisor.FindAgent(id);
            if (session is null)
            {
                return Results.NotFound();
            }

            await p.Supervisor.Kill(session.Agent.Id);
            return Results.Ok(new { ok = true });
        });

        // ── TODO-план агента (AGENT_TODO.md) ──────────────────────────────
        // GET — план (404 — файла нет: «нет файла — нет списка»);
        // POST — полное замещение списка (семантика todo_write), source=user.

        app.MapGet("/api/agents/{id}/todo", (string id) =>
        {
            var p = projects.Active;
            return p is null
                ? NoProject()
                : p.Todos.Get(new AgentId(id)) is { } list
                    ? Results.Ok(list)
                    : Results.NotFound(new { message = "TODO-план отсутствует (todo.json нет)" });
        });

        app.MapPost("/api/agents/{id}/todo", (string id, TodoWriteRequest request) =>
        {
            var p = projects.Active;
            if (p is null)
            {
                return NoProject();
            }

            if (p.Supervisor.FindAgent(id) is null)
            {
                return Results.NotFound();
            }

            var items = new List<TodoItem>();
            foreach (var dto in request.Todos ?? [])
            {
                var content = dto.Content?.Trim();
                if (string.IsNullOrWhiteSpace(content))
                {
                    continue;
                }

                var status = TodoStatus.Pending;
                if (!string.IsNullOrWhiteSpace(dto.Status))
                {
                    // in_progress/in-progress/In Progress → InProgress (enum-имя):
                    // оставляем только буквы/цифры, парсим без регистра.
                    var normalized = new string(
                        dto.Status.Where(char.IsLetterOrDigit).ToArray());
                    if (!Enum.TryParse<TodoStatus>(normalized, ignoreCase: true, out status))
                    {
                        return Results.BadRequest(
                            $"Неизвестный статус: {dto.Status} (допустимы: pending, in_progress, completed)");
                    }
                }

                items.Add(new TodoItem { Content = content, Status = status });
            }

            p.Todos.Write(new AgentId(id), items, TodoList.SourceUser);
            return Results.Ok(new { ok = true });
        });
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
