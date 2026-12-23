using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Background;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Serialization;

namespace Shoggoth.Core.Projects;

/// <summary>
/// Триггер авто-именования (PROJECTS.md «Именование», волна 4): когда чат
/// с директором накопил N сообщений (BackgroundJobOptions.AutoNameThreshold)
/// и проект ещё ждёт именования (nameSource: pending) — один раз ставит
/// джобу project_name в очередь проекта. Джоба едет «хвостовой» очередью
/// (наименьший приоритет слотов): дождётся свободного слота, уступит ходу
/// агента (BACKGROUND_JOBS.md).
/// </summary>
public sealed class ProjectNameTrigger : IDisposable
{
    private readonly ProjectContainer _container;
    private readonly BackgroundJobs _jobs;
    private readonly BackgroundJobOptions _options;
    private bool _enqueued;

    public ProjectNameTrigger(
        ProjectContainer container,
        BackgroundJobs jobs,
        BackgroundJobOptions options)
    {
        _container = container;
        _jobs = jobs;
        _options = options;
        container.Supervisor.OnAgentEvent += OnAgentEvent;
    }

    private void OnAgentEvent(AgentId agentId, AgentEvent ev)
    {
        if (_enqueued || ev is not AgentDoneEvent)
        {
            return;
        }

        // Триггеримся только завершённым ходом ДИРЕКТОРА (его чат — источник
        // для именования; воркеры переписку с человеком не ведут).
        if (_container.Supervisor.DirectorId != agentId)
        {
            return;
        }

        if (_container.Project.NameSource != ProjectNameSource.Pending)
        {
            return;
        }

        // Считаем сообщения ЖИВОГО разговора: на момент AgentDoneEvent история
        // хода ещё не персистится (PersistHistory — в finally RunTurnAsync
        // позже), а LoadHistory на диске отстала бы на текущий ход.
        var session = _container.Supervisor.FindSession(agentId);
        if (session is null)
        {
            return;
        }

        var threshold = Math.Max(2, _options.AutoNameThreshold);
        var dialog = session.ConversationSnapshot()
            .Count(m => m.Role is ChatRole.User or ChatRole.Assistant);
        if (dialog < threshold)
        {
            return;
        }

        _enqueued = true;
        // #113: джоба без шагов структурно пуста — цикл шагов раннера не выполнится,
        // ApplyAsync("") упадёт без запроса к модели. Передаём один шаг (промпт всё
        // равно строит BuildPrompt из истории; инструкция — подпись для UI/журнала).
        _jobs.Enqueue(
            ProjectNameJobType.TypeId,
            JsonSerializer.Serialize(
                new ProjectNamePayload { ProjectId = _container.Project.Id, DirectorId = agentId.Value },
                DomainJson.Options),
            [new BackgroundJobStep { Instruction = "Придумай название проекта по переписке с директором." }]);
    }

    public void Dispose() => _container.Supervisor.OnAgentEvent -= OnAgentEvent;
}
