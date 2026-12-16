using Shoggoth.Core.Background;
using Shoggoth.Core.Projects;
using Shoggoth.Core.Slots;
using Shoggoth.Infrastructure.Config;
using Shoggoth.Infrastructure.Profiles;

namespace Shoggoth.Host;

/// <summary>
/// Единая точка «забыть сервер»: вычищает Id endpoint'а из всех мест, где он
/// может быть упомянут, — пины агентов, пины профилей, глобальные приоритеты
/// серверов и белые списки фоновых джоб. Сами хранилища остаются на своих
/// местах (state.json, profiles/*.json, server-preference.json,
/// background.json); консолидировано именно действие — по образцу
/// <c>RenameServerReferences</c> при переименовании.
/// </summary>
public sealed class ServerReferenceService
{
    private readonly ProjectRegistry _projects;
    private readonly BackgroundJobOptions _background;
    private readonly ConfigPaths _paths;

    /// <summary>Cleanup'ы, зарегистрированные через <see cref="RegisterCleanup"/>.</summary>
    private readonly List<Action<string>> _cleanups = new();
    private readonly object _gate = new();

    public ServerReferenceService(
        ProjectRegistry projects,
        BackgroundJobOptions background,
        ConfigPaths paths,
        ServerPreferenceOptions? serverPreference = null)
    {
        _projects = projects;
        _background = background;
        _paths = paths;
        // Встроенные чистки идут через тот же механизм регистрации — «забыть
        // сервер» трогает все списки единообразно, а новые места хранения
        // подключаются тем же RegisterCleanup.
        RegisterCleanup(ForgetFromBackground);
        if (serverPreference is not null)
        {
            // Write-through: правка в памяти без сохранения в файл жила бы до
            // рестарта — забытый сервер воскресал бы из server-preference.json.
            RegisterCleanup(id =>
            {
                if (serverPreference.AllowedEndpoints.Remove(id))
                {
                    ServerPreferenceStore.Save(_paths.ServerPreferenceFile, serverPreference);
                }
            });
        }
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
    /// глобальных приоритетов и белых списков джоб. Возвращает число разпиненных
    /// агентов (для отчёта в UI).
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
                if (profile.ServerPreference.Remove(serverId))
                {
                    ProfileStore.Save(_paths.ProfilesDirectory, profile);
                }
            }
        }

        // Зарегистрированные чистки (глобальные приоритеты, белые списки джоб
        // и любые будущие контексты). Снимок списка — на случай регистрации во
        // время обхода.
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
}
