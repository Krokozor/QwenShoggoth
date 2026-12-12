using System.Security.Cryptography;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Browser;
using Shoggoth.Core.Events;
using Shoggoth.Core.Projects;
using Shoggoth.Infrastructure.Config;

namespace Shoggoth.Host;

/// <summary>
/// Детект изменений страниц в браузерах агентов (BROWSER.md §7.4, волна 4).
///
/// Сценарий владельца: агент ждёт ответа/статуса на странице — вместо того
/// чтобы жечь ходы поллингом, воркер раз в интервал снимает кадр живой
/// вкладки, сверяет хеш с прошлым и, если страница изменилась, а агент
/// свободен (ход не идёт), кладёт заметку в inbox (+ wake).
///
/// Safeguards:
/// - первый кадр вкладки — baseline, без уведомления (иначе спам при спавне);
/// - кулдаун на агента (WatchCooldownSeconds) — «страница с часом» не дёргает
///   агента каждый тик;
/// - агент занят ходом — пропускаем: кадр не снимаем, хеш остаётся старым,
///   поэтому изменение уйдёт в заметку на первом тике после освобождения;
/// - конфиг перечитывается каждый тик — интервал/выключатель применяются
///   без рестарта.
/// </summary>
public sealed class BrowserWatcherService(
    ConfigPaths paths,
    ProjectRegistry projects,
    IServiceProvider services,
    ILogger<BrowserWatcherService> logger) : BackgroundService
{
    private const int FallbackIntervalSeconds = 60;
    private const int FrameQuality = 40;

    /// <summary>Хеш последнего увиденного кадра на агента (baseline/сравнение).</summary>
    private readonly Dictionary<AgentId, string> _lastHashes = [];

    /// <summary>Момент последней заметки на агента (кулдаун).</summary>
    private readonly Dictionary<AgentId, DateTime> _lastNotified = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var delaySeconds = FallbackIntervalSeconds;
            try
            {
                delaySeconds = await TickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // shutdown — штатно
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "browser watcher: сбой тика");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(5, delaySeconds)), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <returns>Секунды до следующего тика (из конфига; дефолт при выключенном).</returns>
    private async Task<int> TickAsync(CancellationToken ct)
    {
        var config = BrowserConfigStore.Load(paths.BrowserFile, null);
        if (!config.Enabled || config.WatchIntervalSeconds <= 0)
        {
            return FallbackIntervalSeconds; // выключено — перепроверим позже
        }

        var hub = services.GetService<IBrowserHub>();
        if (hub is null)
        {
            return config.WatchIntervalSeconds;
        }

        foreach (var agentId in hub.GetLiveAgents())
        {
            ct.ThrowIfCancellationRequested();
            await CheckAgentAsync(hub, config, agentId, ct);
        }

        // Мёртвые вкладки — чистим память воркера.
        foreach (var key in _lastHashes.Keys.ToList())
        {
            if (!hub.HasPage(key))
            {
                _lastHashes.Remove(key);
                _lastNotified.Remove(key);
            }
        }

        return config.WatchIntervalSeconds;
    }

    private async Task CheckAgentAsync(
        IBrowserHub hub, BrowserConfig config, AgentId agentId, CancellationToken ct)
    {
        var container = projects.FindByAgent(agentId);
        if (container is null)
        {
            return;
        }

        var session = container.Supervisor.GetSession(agentId);
        if (session is null || session.Running)
        {
            return; // агента нет или ход идёт — не мешаем
        }

        var frame = await hub.ScreenshotFrameAsync(agentId, FrameQuality, ct);
        if (!frame.Ok)
        {
            _lastHashes.Remove(agentId);
            return;
        }

        var hash = Convert.ToHexString(SHA256.HashData(frame.Value!));
        if (!_lastHashes.TryGetValue(agentId, out var last))
        {
            _lastHashes[agentId] = hash; // baseline — первый кадр не уведомляем
            return;
        }

        if (last == hash)
        {
            return; // без изменений
        }

        if (_lastNotified.TryGetValue(agentId, out var notified)
            && DateTime.UtcNow - notified < TimeSpan.FromSeconds(config.WatchCooldownSeconds))
        {
            _lastHashes[agentId] = hash; // изменение запомнили, но молчим (кулдаун)
            return;
        }

        _lastHashes[agentId] = hash;
        _lastNotified[agentId] = DateTime.UtcNow;

        var info = await hub.GetPageInfoAsync(agentId, ct);
        var where = info is null ? "страница" : $"страница {info.Value.Url}";
        container.Supervisor.Send(
            agentId,
            $"[browser] {where} изменилась — гляни browser_screenshot/browser_extract, " +
            "если ждал(а) обновления.",
            from: Actors.Runtime);
    }
}