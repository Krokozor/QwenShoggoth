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
    private static void MapBackgroundApi(WebApplication app, ProjectRegistry projects)
    {
        // Очередь фоновых джоб: чтение (дашборд/диагностика). Постановка и
        // управление — инпроцессно через фасад BackgroundJobs (страницы канбана,
        // ProjectNameTrigger, дашборд); HTTP-endpoint'ов постановки/управления нет.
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
