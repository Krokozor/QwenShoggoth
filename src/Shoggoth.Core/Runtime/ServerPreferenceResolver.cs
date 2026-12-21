using Shoggoth.Core.Agents;
using Shoggoth.Core.Slots;

namespace Shoggoth.Core.Runtime;

/// <summary>
/// Разрешение серверных предпочтений (SERVER_PREFERENCE), вынесено из
/// <see cref="AgentSupervisor"/> (CONSOLIDATION, фронт AgentSupervisor).
/// Чистая логика над тремя уровнями «нода → профиль → глобал → авто»:
/// ни состояния супервайзера, ни I/O — только входные списки и флаги.
/// Поведение зафиксировано characterization-тестами
/// (<c>AgentSupervisorCharacterizationTests</c>) до выноса.
/// </summary>
public static class ServerPreferenceResolver
{
    /// <summary>
    /// Нормализация + миграция легаси-пина (SERVER_PREFERENCE): список null
    /// («serverPreference»: null в ручном JSON / шаблоне воркфлоу) — это
    /// «авто»; одиночный serverId старого профиля/шаблона становится списком
    /// из одного элемента, иначе пин молча игнорировался бы (резолв читает
    /// только ServerPreference). Единая точка для ProfileLoader,
    /// WorkflowService.ApplyAsync и SyncProfiles (иначе профиль с null-списком
    /// пережил бы «перезагрузить с диска» и уронил Forget/переименование).
    /// </summary>
    public static void NormalizeProfile(AgentProfile profile)
    {
        if (profile.ServerPreference is null)
        {
            profile.ServerPreference = [];
        }

        if (profile.ServerId is { } legacy && profile.ServerPreference.Count == 0)
        {
            profile.ServerPreference = [legacy];
            profile.ServerId = null;
        }
    }

    /// <summary>
    /// Валидация списка приоритетов серверов (SERVER_PREFERENCE): каждый Id
    /// должен существовать в конфигурации и быть включён (выключенный сервер
    /// в списке — тихий пропуск на каждом ходе). Пустой/null — ок (авто).
    /// </summary>
    public static void Validate(
        IReadOnlyList<ServerEndpoint> endpoints,
        IReadOnlyList<string>? preference)
    {
        if (preference is null)
        {
            return;
        }

        foreach (var serverId in preference)
        {
            var endpoint = endpoints.FirstOrDefault(e => e.Id == serverId);
            if (endpoint is null)
            {
                throw new InvalidOperationException(
                    $"Endpoint '{serverId}' не найден в конфигурации серверов");
            }

            if (!endpoint.Enabled)
            {
                throw new InvalidOperationException(
                    $"Endpoint '{serverId}' выключен — включите его в настройках серверов");
            }
        }
    }

    /// <summary>
    /// Цепочка нода → профиль → глобал → авто: первый НЕПУСТОЙ список
    /// побеждает. Пустой список (или null) на уровне — «авто на этом
    /// уровне»: идём дальше по цепочке, а не пропускаем уровни.
    /// </summary>
    public static IReadOnlyList<string>? Effective(
        Agent agent,
        AgentProfile profile,
        ServerPreferenceOptions global)
    {
        if (agent.ServerPreference is { Count: > 0 }) return [.. agent.ServerPreference];
        if (profile.ServerPreference is { Count: > 0 }) return [.. profile.ServerPreference];
        // { Count: > 0 } — null-безопасно: AllowedEndpoints может быть null
        // («allowedEndpoints»: null в ручном JSON) — тогда авто, без NRE.
        return global.AllowedEndpoints is { Count: > 0 } ? [.. global.AllowedEndpoints] : null;
    }

    /// <summary>
    /// Мягкий ли эффективный список: мягкость берётся у того же уровня,
    /// чей список выбран (<see cref="Effective"/>): нода → профиль → глобал.
    /// Пустой список уровня пропускает его (и его мягкость) и идёт дальше.
    /// </summary>
    public static bool IsSoft(
        Agent agent,
        AgentProfile profile,
        ServerPreferenceOptions global)
    {
        if (agent.ServerPreference is { Count: > 0 })
            return agent.SoftServerPreference;
        if (profile.ServerPreference is { Count: > 0 })
            return profile.SoftServerPreference;
        return global.SoftGlobal && global.AllowedEndpoints is { Count: > 0 };
    }
}
