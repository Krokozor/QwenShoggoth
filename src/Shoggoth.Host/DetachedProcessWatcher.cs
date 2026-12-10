using Shoggoth.Core.Tools.Shell;

namespace Shoggoth.Host;

/// <summary>
/// Фоновый сервис: поллинг выходов detach-процессов (shell detach, PTY).
/// Выход → DetachedProcessManager.OnExit → уведомление агенту в inbox + wake
/// (проводка в Program.cs). Период 2 с — компромисс отзывчивости и нагрузки.
/// Заодно чистит мёртвые PTY-сессии (W5-1, волна 5): хендлы/логи освобождаются,
/// даже если агент больше не обращается к своему pid.
/// </summary>
public sealed class DetachedProcessWatcher(
    DetachedProcessManager manager,
    IPtyService pty) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(PollInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                manager.PollExits();
                pty.CleanupDeadSessions();
            }
        }
        catch (OperationCanceledException)
        {
            // shutdown — штатно
        }
    }
}