using Shoggoth.Core.Projects;

namespace Shoggoth.Host;

/// <summary>
/// Фоновый сервис: крутит цикл <see cref="Core.Background.BackgroundJobRunner"/>
/// (хвостовая очередь низкоприоритетных операций, BACKGROUND_JOBS.md) для
/// АКТИВного проекта (PROJECTS.md волна 2): раннеры per-project, джобы
/// на паузе не исполняются. Смена проекта — остановка старого раннера
/// (незавершённые джобы ре-энqueue'ятся без учёта попытки) и запуск нового.
/// Опрос смены — 500 мс (дешевле событийной проводки, задержка незаметна).
/// </summary>
public sealed class BackgroundJobRunnerService(ProjectRegistry registry) : BackgroundService
{
    private static readonly TimeSpan SwitchPoll = TimeSpan.FromMilliseconds(500);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        ProjectContainer? running = null;
        CancellationTokenSource? cts = null;
        Task? task = null;

        while (!stoppingToken.IsCancellationRequested)
        {
            var active = registry.Active;
            if (!ReferenceEquals(active, running))
            {
                var oldCts = cts;
                cts = null;
                oldCts?.Cancel();

                if (task is not null)
                {
                    try
                    {
                        await task;
                    }
                    catch (OperationCanceledException)
                    {
                        // Остановка раннера при смене проекта — штатно.
                    }

                    task = null;
                }

                // CTS диспозим ТОЛЬКО после завершения задачи раннера: токен ещё
                // в обороте (WaitAsync/Delay внутри RunAsync), диспоз раньше дал бы
                // ObjectDisposedException — его там не ловят, и он уронил бы хост.
                oldCts?.Dispose();

                running = active;
                if (active is not null)
                {
                    cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    var token = cts.Token;
                    task = Task.Run(
                        () => active.BackgroundRunner.RunAsync(token),
                        CancellationToken.None);
                }
            }

            try
            {
                await Task.Delay(SwitchPoll, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        // Shutdown: остановить раннер (идущие джобы ре-энqueueятся). CTS — после
        // задачи (см. комментарий выше).
        cts?.Cancel();
        if (task is not null)
        {
            try
            {
                await task;
            }
            catch (OperationCanceledException)
            {
                // штатно
            }

            task = null;
        }

        cts?.Dispose();
    }
}
