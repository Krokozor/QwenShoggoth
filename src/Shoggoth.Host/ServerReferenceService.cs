using Shoggoth.Core.Agents;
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
                // Снимок исходного состояния: при сбое записи откатываем память,
                // и повторный Forget снова выполнит удаление и сохранение
                // (issue #132 — повторный Forget после IOException оставлял сервер
                // в дисковом списке приоритетов: Remove уже вернул false, и
                // сохранение пропускалось).
                var original = new List<string>(serverPreference.AllowedEndpoints);
                var originalSoft = serverPreference.SoftGlobal;
                var changed = serverPreference.AllowedEndpoints.Remove(id);
                // Мягкость без списка бессмысленна (как и в Settings.Save):
                // опустевший глобальный список сбрасывает SoftGlobal, иначе
                // флаг «воскреснет» при добавлении первого сервера.
                if (serverPreference.AllowedEndpoints.Count == 0 && serverPreference.SoftGlobal)
                {
                    serverPreference.SoftGlobal = false;
                    changed = true;
                }

                if (!changed)
                {
                    return;
                }

                try
                {
                    ServerPreferenceStore.Save(_paths.ServerPreferenceFile, serverPreference);
                }
                catch
                {
                    // Откат: восстанавливаем список (порядок значим — снимок
                    // оригинала) и флаг, чтобы повтор был идентичен первому.
                    serverPreference.AllowedEndpoints.Clear();
                    serverPreference.AllowedEndpoints.AddRange(original);
                    serverPreference.SoftGlobal = originalSoft;
                    throw;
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
        // Пины чистим во ВСЕХ проектах, а не только в активном: сервер удалён
        // из конфигурации глобально, висячий пин в неактивном проекте переживал
        // бы «забыть» и падал в ValidateServerPreference при следующем ходе
        // агента (паттерн GatewayWarmupService — тот же обход Containers).
        // Профили — общие инстанции loadedProfiles во всех контейнерах
        // (Program.cs регистрирует один список), поэтому пишем файл один раз
        // на экземпляр, а не на проект.
        var agents = 0;
        var touchedProfiles = new HashSet<AgentProfile>();
        foreach (var container in _projects.Containers)
        {
            agents += container.Supervisor.ForgetServerPin(serverId);
            foreach (var profile in container.Supervisor.Profiles.Values)
            {
                if (touchedProfiles.Add(profile)
                    && profile.ServerPreference.Remove(serverId))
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
        var touched = new List<BackgroundJobTypeOptions>();
        foreach (var type in _background.Types.Values)
        {
            if (type.AllowedEndpoints.Remove(serverId))
            {
                touched.Add(type);
            }
        }

        if (touched.Count == 0)
        {
            return;
        }

        try
        {
            BackgroundConfigStore.Save(_paths.BackgroundFile, _background);
        }
        catch
        {
            // Откат памяти: возвращаем Id (порядок в белом списке не значим),
            // чтобы повторный Forget снова сохранил изменение (issue #132).
            foreach (var type in touched)
            {
                type.AllowedEndpoints.Add(serverId);
            }

            throw;
        }
    }
}
