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

public static partial class Api
{
    private static void MapAgentsApi(WebApplication app, ProjectRegistry projects)
    {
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
}
