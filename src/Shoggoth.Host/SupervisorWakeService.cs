using Shoggoth.Core.Runtime;

namespace Shoggoth.Host;

/// <summary>
/// Фоновый сервис: потребляет очередь пробуждений и крутит агентов до простоя
/// (DESIGN.md §4.5). Сериализация на агента — внутри RunUntilIdleAsync.
/// </summary>
public sealed class SupervisorWakeService(AgentSupervisor supervisor) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => supervisor.RunWakeLoopAsync(stoppingToken);
}