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
    private static void MapBrowserApi(WebApplication app, ProjectRegistry projects)
    {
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

    }
}
