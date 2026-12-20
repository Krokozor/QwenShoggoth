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
    private static void MapBackgroundApi(WebApplication app, ProjectRegistry projects)
    {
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

    }
}
