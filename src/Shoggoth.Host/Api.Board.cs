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
    private static void MapBoardApi(WebApplication app, ProjectRegistry projects)
    {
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

    }
}
