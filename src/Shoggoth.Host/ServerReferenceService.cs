using Shoggoth.Core.Background;
using Shoggoth.Core.Projects;
using Shoggoth.Core.Workflows;
using Shoggoth.Infrastructure.Config;
using Shoggoth.Infrastructure.Profiles;

namespace Shoggoth.Host;

/// <summary>
/// Единая точка «забыть сервер»: вычищает Id endpoint'а из всех мест, где он
/// может быть упомянут, — пины агентов, пины профилей, белые списки фоновых
/// джоб и пины воркфлоу. Сами хранилища остаются на своих местах (state.json,
/// profiles/*.json, background.json, workflows/*.json); консолидировано именно
/// действие — по образцу <c>RenameServerReferences</c> при переименовании.
/// </summary>
public sealed class ServerReferenceService
{
    private readonly ProjectRegistry _projects;
    private readonly BackgroundJobOptions _background;
    private readonly ConfigPaths _paths;

    /// <summary>Cleanup'ы, зарегистрированные через <see cref="RegisterCleanup"/>.</summary>
    private readonly List<Action<string>> _cleanups = new();
    private readonly object _gate = new();

    public ServerReferenceService(ProjectRegistry projects, BackgroundJobOptions background, ConfigPaths paths)
    {
        _projects = projects;
        _background = background;
        _paths = paths;
        // Встроенные чистки идут через тот же механизм регистрации — «забыть
        // сервер» трогает все списки единообразно, а новые места хранения
        // подключаются тем же RegisterCleanup.
        RegisterCleanup(ForgetFromBackground);
        RegisterCleanup(ForgetFromWorkflows);
    }

    /// <summary>
    /// Регистрация cleanup'а для контекста, хранящего ссылки на серверы:
    /// <paramref name="cleanup"/> будет вызван при <see cref="Forget"/>.
    /// Позволяет новым местам хранения подключаться к «забыть», не правя сам
    /// Forget. Вызывать при инициализации контекста.
    /// </summary>
    public void RegisterCleanup(Action<string> cleanup)
    {
        lock (_gate) _cleanups.Add(cleanup);
    }

    /// <summary>
    /// Забывает сервер: сбрасывает пины агентов и профилей в авто, убирает Id из
    /// белых списков джоб и из воркфлоу. Возвращает число разпиненных агентов
    /// (для отчёта в UI).
    /// </summary>
    public int Forget(string serverId)
    {
        var agents = 0;
        var supervisor = _projects.Active?.Supervisor;
        if (supervisor is not null)
        {
            agents = supervisor.ForgetServerPin(serverId);
            foreach (var profile in supervisor.Profiles.Values)
            {
                if (string.Equals(profile.ServerId, serverId, StringComparison.Ordinal))
                {
                    profile.ServerId = null;
                    ProfileStore.Save(_paths.ProfilesDirectory, profile);
                }
            }
        }

        // Зарегистрированные чистки (белые списки джоб, воркфлоу и любые
        // будущие контексты). Снимок списка — на случай регистрации во время
        // обхода.
        Action<string>[] cleanups;
        lock (_gate) cleanups = _cleanups.ToArray();
        foreach (var cleanup in cleanups) cleanup(serverId);

        return agents;
    }

    /// <summary>Убрать Id из белых списков всех типов фоновых джоб.</summary>
    private void ForgetFromBackground(string serverId)
    {
        var changed = false;
        foreach (var type in _background.Types.Values)
        {
            if (type.AllowedEndpoints.Remove(serverId))
            {
                changed = true;
            }
        }

        if (changed)
        {
            BackgroundConfigStore.Save(_paths.BackgroundFile, _background);
        }
    }

    private void ForgetFromWorkflows(string serverId)
    {
        var dir = Path.Combine(_paths.ConfigDirectory, "workflows");
        foreach (var template in WorkflowStore.Load(dir))
        {
            var changed = false;
            foreach (var agent in template.Agents)
            {
                if (string.Equals(agent.ServerId, serverId, StringComparison.Ordinal))
                {
                    agent.ServerId = null;
                    changed = true;
                }
            }

            if (changed)
            {
                WorkflowStore.Save(dir, template);
            }
        }
    }
}