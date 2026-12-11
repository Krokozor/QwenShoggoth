using Shoggoth.Core.Projects;

namespace Shoggoth.Host;

/// <summary>
/// Фоновый сервис (замена SupervisorWakeService, PROJECTS.md волна 2):
/// выдаёт реестру токен хоста и запускает wake-цикл АКТИВного проекта.
/// Цикл живёт в контейнере (ProjectContainer.StartWakeLoop); переключение
/// проекта ставит старый контейнер на паузу и запускает новый (реестр).
/// </summary>
public sealed class ProjectWakeService(ProjectRegistry registry) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        registry.SetHostToken(stoppingToken);
        registry.StartActiveWakeLoop();
        return Task.CompletedTask;
    }
}
