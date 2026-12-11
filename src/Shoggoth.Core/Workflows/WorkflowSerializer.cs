using Shoggoth.Core.Runtime;

namespace Shoggoth.Core.Workflows;

/// <summary>
/// Сериализация текущего графа команды в шаблон воркфлоу (TEAM_SETUP волна 3):
/// «сохранить как воркфлоу». Читает сессии супервайзера, собирает снапшоты
/// используемых профилей и дерево агентов (ключ = id агента, parentKey =
/// SpawnedBy). Обратная операция — <see cref="WorkflowService.ApplyAsync"/>.
/// </summary>
public static class WorkflowSerializer
{
    /// <summary>
    /// Собрать шаблон из живого графа. Имена/промпты/локи/приоритеты/родители —
    /// как сейчас; история чатов НЕ переносится (шаблон — это «состоя чата без
    /// сообщений», решение владельца 2026-12-12).
    /// </summary>
    /// <param name="supervisor">Источник графа (сессии + профили).</param>
    /// <param name="name">Имя шаблона (отображаемое).</param>
    /// <param name="id">Id шаблона (имя файла; безопасные символы).</param>
    public static WorkflowTemplate FromGraph(
        AgentSupervisor supervisor, string name, string id)
    {
        ArgumentNullException.ThrowIfNull(supervisor);

        var sessions = supervisor.Sessions.ToList();
        var currentIds = new HashSet<string>(
            sessions.Select(s => s.Agent.Id.Value), StringComparer.Ordinal);

        var template = new WorkflowTemplate
        {
            Id = id,
            Name = name,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        // Снапшоты профилей (уникальные по id) — шаблон самодостаточен.
        var seenProfiles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var session in sessions)
        {
            var profileId = session.Agent.ProfileId;
            if (seenProfiles.Add(profileId)
                && supervisor.Profiles.TryGetValue(profileId, out var profile))
            {
                template.Profiles.Add(profile);
            }
        }

        foreach (var session in sessions)
        {
            var agent = session.Agent;
            // Родитель — только если он в текущем графе (иначе корень): сирота
            // с мёртвым SpawnedBy не должен ломать валидацию шаблона.
            var parentKey = agent.SpawnedBy is { Value: var spawnerId }
                            && currentIds.Contains(spawnerId)
                ? spawnerId
                : null;

            template.Agents.Add(new WorkflowAgentSpec
            {
                Key = agent.Id.Value,
                ProfileId = agent.ProfileId,
                Name = agent.Name,
                SystemPrompt = agent.SystemPromptOverride,
                Persistent = agent.Persistent,
                ServerId = agent.ServerId,
                SlotPriority = agent.SlotPriority,
                Locked = agent.Locked,
                ParentKey = parentKey,
            });
        }

        return template;
    }
}