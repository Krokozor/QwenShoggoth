using Shoggoth.Core.Background;

namespace Shoggoth.Host;

/// <summary>
/// Фоновый сервис: крутит цикл <see cref="BackgroundJobRunner"/> (хвостовая очередь
/// низкоприоритетных операций, BACKGROUND_JOBS.md). Логика — в Core, здесь только
/// обёртка (паттерн <c>SupervisorWakeService</c>).
/// </summary>
public sealed class BackgroundJobRunnerService(BackgroundJobRunner runner) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => runner.RunAsync(stoppingToken);
}