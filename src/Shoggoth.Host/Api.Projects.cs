using System.Text.Json;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Background;
using Shoggoth.Core.Browser;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Events;
using Shoggoth.Core.Projects;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Storage;
using Shoggoth.Core.Todo;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Images;
using Shoggoth.Core.Security;

namespace Shoggoth.Host;

public static partial class Api
{
    private static void MapProjectsApi(WebApplication app, ProjectRegistry projects)
    {
        // UI работает через DI (MainLayout → ProjectRegistry напрямую); HTTP —
        // для внешних скриптов/харнесса.
        app.MapGet("/api/projects", () =>
            Results.Ok(projects.Containers.Select(c => ProjectView.From(projects, c)).ToList()));

        app.MapPost("/api/projects", (CreateProjectRequest request) =>
        {
            try
            {
                var container = projects.Create(request.Name, request.WorkDir);
                return Results.Created(
                    $"/api/projects/{container.Project.Id}",
                    ProjectView.From(projects, container));
            }
            catch (InvalidOperationException ex)
            {
                // Битый путь папки — 400, проект не создан.
                return Results.BadRequest(ex.Message);
            }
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

        // Папка проекта (PROJECTS.md «Рабочая папка»): где проект «херачит».
        // Путь должен существовать (битый путь — 400, не 500). Пустая строка
        // снимает папку.
        app.MapPut("/api/projects/{id}/workdir", (string id, SetWorkDirRequest request) =>
        {
            try
            {
                return projects.SetWorkDir(id, request.Path)
                    ? Results.Ok(new { ok = true })
                    : Results.NotFound();
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(ex.Message);
            }
        });

        app.MapDelete("/api/projects/{id}", async (string id) =>
            await projects.DeleteAsync(id)
                ? Results.Ok(new { ok = true })
                : Results.NotFound());

    }
}
