using Shoggoth.Core.Projects;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;

namespace Shoggoth.Host;

/// <summary>
/// T-16 (баг «именованный сервер не резолвится»): gateway-эндпоинты
/// добавляются асинхронно (GatewayDiscovery, первый поллинг ~5с после старта).
/// В это окно spawn с serverPreference=[gw-*] падает в ValidateServerPreference
/// («не найден в конфигурации»), а agents/state.json переживает рестарт —
/// мёртвый пин висит в профиле вечно.
///
/// Сервис после первого снапшота шлюза проходит по всем сессиям всех проектов
/// и сбрасывает пины, которых нет среди живых gateway-эндпоинтов (в авто),
/// вместо тихой смерти агента при каждом ходе.
/// </summary>
public sealed class GatewayWarmupService(
    SlotManager slots,
    GatewayDiscovery discovery,
    ProjectRegistry projects,
    ILogger<GatewayWarmupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await discovery.WaitForFirstSnapshotAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return; // shutdown до первого снапшота — нечего чинить
        }

        // Живые gateway-эндпоинты после снапшота.
        var liveGatewayIds = slots.RoutedEndpoints
            .Where(e => e.GatewayManaged)
            .Select(e => e.Id)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var container in projects.Containers)
        {
            foreach (var session in container.Supervisor.Sessions)
            {
                var preference = session.Agent.ServerPreference;
                if (preference is null || preference.Count == 0) continue;

                // Пин мёртв, если есть gateway- id, которых нет среди живых.
                var dead = preference
                    .Where(id => id.StartsWith("gw-", StringComparison.Ordinal)
                                 && !liveGatewayIds.Contains(id))
                    .ToList();
                if (dead.Count == 0) continue;

                logger.LogWarning(
                    "GatewayWarmup: сброс мёртвых пинов {Dead} у агента {Agent} ({Name}) — эндпоинты шлюза не найдены",
                    string.Join(", ", dead), session.Agent.Id.Value, session.Agent.Name);

                // Сбрасываем все мёртвые gw-пины, а не только первый: если у агента
                // несколько (dead[0], dead[1], …), оставшиеся продолжат валидиться
                // и агент снова умрёт на ходе.
                foreach (var deadPin in dead)
                {
                    container.Supervisor.ForgetServerPin(deadPin);
                }
            }
        }
    }
}