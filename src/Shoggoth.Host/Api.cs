using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Git;
using Shoggoth.Core.Review;
using Shoggoth.Core.Runtime;
using TaskStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Host;

/// <summary>
/// Минимальный HTTP API (DESIGN.md §10): канбан и агенты. Человек —
/// first-class участник: его действия порождают те же события, что и
/// tool-вызовы агентов.
/// </summary>
public static class Api
{
    public static void MapShoggothApi(this WebApplication app)
    {
        var board = app.Services.GetRequiredService<KanbanService>();
        var supervisor = app.Services.GetRequiredService<AgentSupervisor>();
        var review = app.Services.GetRequiredService<ReviewService>();

        // ── Канбан ────────────────────────────────────────────────────────

        app.MapGet("/api/board", (string? status) =>
        {
            if (status is null)
            {
                return Results.Ok(board.List());
            }

            if (!TaskStatusParser.TryParse(status, out var parsed))
            {
                return Results.BadRequest($"Неизвестный статус: {status}");
            }

            return Results.Ok(board.List(parsed));
        });

        app.MapPost("/api/board", (CreateTaskRequest request) =>
        {
            if (string.IsNullOrWhiteSpace(request.Title))
            {
                return Results.BadRequest("title обязателен");
            }

            var card = board.Create(
                request.Title,
                "human",
                request.Description ?? "",
                priority: request.Priority,
                acceptanceCriteria: request.AcceptanceCriteria ?? "");
            return Results.Created($"/api/board/{card.Id}", card);
        });

        app.MapPost("/api/board/{id}/move", (string id, MoveTaskRequest request) =>
        {
            if (!TaskStatusParser.TryParse(request.Status, out TaskStatus status))
            {
                return Results.BadRequest($"Неизвестный статус: {request.Status}");
            }

            try
            {
                var card = board.Move(id, status, "human");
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
            if (board.Find(id) is null)
            {
                return Results.NotFound();
            }

            if (string.IsNullOrWhiteSpace(request.Agent))
            {
                board.Assign(id, null, "human");
                return Results.Ok(board.Find(id));
            }

            var session = supervisor.FindAgent(request.Agent);
            if (session is null)
            {
                return Results.NotFound($"Агент '{request.Agent}' не найден");
            }

            try
            {
                await supervisor.AssignTask(session.Agent.Id, id);
            }
            catch (InvalidOperationException ex)
            {
                // W3-12: агент мог быть убит между FindAgent и AssignTask
                // (Send → GetSession бросает). Раньше — необработанный 500.
                return Results.BadRequest(new { message = ex.Message });
            }

            return Results.Ok(board.Find(id));
        });

        app.MapPost("/api/board/{id}/review", async (string id, ReviewRequest request) =>
        {
            if (!Enum.TryParse(request.Verdict, ignoreCase: true, out ReviewVerdict verdict))
            {
                return Results.BadRequest($"Неизвестный verdict: {request.Verdict} (approve/reject)");
            }

            try
            {
                var result = await review.ReviewAsync(id, verdict, request.Comments, "human");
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
            var result = await review.MergeManuallyAsync(id, "human");
            return result.Success
                ? Results.Ok(new { message = result.Message })
                : Results.BadRequest(new { message = result.Message });
        });

        // ── Файлы агента (UI_PLAN §B4) ────────────────────────────────────

        app.MapGet("/api/agents/{id}/files", (string id, AgentFileService files) =>
        {
            var agentId = new AgentId(id);
            return Results.Ok(new
            {
                root = files.ResolveRoot(agentId),
                paths = files.List(agentId),
            });
        });

        app.MapGet("/api/agents/{id}/file", (string id, string path, AgentFileService files) =>
        {
            var (ok, content, error) = files.Read(new AgentId(id), path);
            return ok
                ? Results.Ok(new { path, content })
                : Results.BadRequest(new { error });
        });

        // ── Агенты ────────────────────────────────────────────────────────

        app.MapGet("/api/agents", () =>
            Results.Ok(supervisor.Sessions.Select(AgentView.From).ToList()));

        app.MapPost("/api/agents", (SpawnAgentRequest request) =>
        {
            if (string.IsNullOrWhiteSpace(request.ProfileId))
            {
                return Results.BadRequest("profileId обязателен");
            }

            try
            {
                var id = supervisor.Spawn(
                    request.ProfileId,
                    string.IsNullOrWhiteSpace(request.Name) ? request.ProfileId : request.Name,
                    request.Persistent,
                    request.TaskId);
                return Results.Created($"/api/agents/{id.Value}", new { id = id.Value });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(ex.Message);
            }
        });

        app.MapPost("/api/agents/{id}/messages", (string id, SendMessageRequest request) =>
        {
            var session = supervisor.FindAgent(id);
            if (session is null)
            {
                return Results.NotFound();
            }

            if (string.IsNullOrWhiteSpace(request.Text))
            {
                return Results.BadRequest("text обязателен");
            }

            try
            {
                supervisor.Send(
                    session.Agent.Id,
                    request.Text,
                    string.IsNullOrWhiteSpace(request.From) ? "human" : request.From);
            }
            catch (InvalidOperationException ex)
            {
                // W3-12: агент мог быть убит между FindAgent и Send.
                return Results.NotFound(new { message = ex.Message });
            }

            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/agents/{id}/kill", async (string id) =>
        {
            var session = supervisor.FindAgent(id);
            if (session is null)
            {
                return Results.NotFound();
            }

            await supervisor.Kill(session.Agent.Id);
            return Results.Ok(new { ok = true });
        });
    }
}

// ── DTO ──────────────────────────────────────────────────────────────────

public sealed record CreateTaskRequest(string Title, string? Description, int Priority, string? AcceptanceCriteria);

public sealed record MoveTaskRequest(string Status);

public sealed record AssignTaskRequest(string? Agent);

public sealed record ReviewRequest(string Verdict, string? Comments);

public sealed record SpawnAgentRequest(string ProfileId, string? Name, bool Persistent, string? TaskId);

public sealed record SendMessageRequest(string Text, string? From);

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