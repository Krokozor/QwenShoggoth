using Shoggoth.Core.Agents;
using Shoggoth.Core.Runtime;

namespace Shoggoth.Core.Workflows;

/// <summary>
/// Применение шаблона команды (TEAM_SETUP): «сборка команды до работы». Заменяет
/// текущую команду на шаблонную: убивает всех агентов, кроме залоченных, спавнит
/// дерево шаблона, залоченные ноды выживают и становятся корнями (юзер реатачит
/// их сам). Гейт «во время генерации» — <see cref="AgentSupervisor.EnsureNoTurnsRunning"/>.
/// </summary>
public sealed class WorkflowService
{
    private readonly AgentSupervisor _supervisor;

    public WorkflowService(AgentSupervisor supervisor) => _supervisor = supervisor;

    /// <summary>
    /// Применяет шаблон: валидирует, проверяет отсутствие идущих генераций,
    /// регистрирует снапшоты профилей, убивает нелокнутых, спавнит дерево,
    /// разлокачивает выживших (корни). Атомарности «всё или ничего» нет —
    /// это ручная операция сборки команды, промежуточные состояния допустимы.
    /// </summary>
    public async Task<WorkflowApplyResult> ApplyAsync(
        WorkflowTemplate template, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var errors = template.Validate().ToList();

        // Приоритеты серверов профиля (SERVER_PREFERENCE): валидация ДО мутаций —
        // выключенный/несуществующий сервер в списке профиля не должен ронять
        // команду на середине применения. Легаси-пин (ServerId) мигрирует в
        // список при RegisterProfile — валидируем и его, иначе невалидный
        // сервер проскочит до миграции.
        foreach (var profile in template.Profiles)
        {
            try
            {
                // «is { Count: > 0 }» — null-безопасно: «serverPreference»: null
                // в ручном JSON шаблона не должен ронять применение (политика
                // ProfileLoader/RegisterProfile — null нормализуется там же).
                var preference = profile.ServerPreference is { Count: > 0 }
                    ? profile.ServerPreference
                    : profile.ServerId is { } legacy ? [legacy] : null;
                _supervisor.ValidateServerPreference(preference);
            }
            catch (InvalidOperationException ex)
            {
                errors.Add($"Профиль '{profile.Id}' — {ex.Message}");
            }
        }

        if (errors.Count > 0)
        {
            throw new InvalidOperationException(
                "Шаблон воркфлоу невалиден: " + string.Join("; ", errors));
        }

        // Гейт «сборка команды до работы»: под идущую генерацию команду не трогаем.
        _supervisor.EnsureNoTurnsRunning("Применение воркфлоу");

        // Шаблон — источник истины о составе команды: регистрируем снапшоты профилей
        // (в памяти супервайзера; запись в config/profiles — забота импорта, волна 3).
        foreach (var profile in template.Profiles)
        {
            _supervisor.RegisterProfile(profile);
        }

        // Убиваем всех, кроме залоченных. Залоченные выживают (TEAM_SETUP).
        var killed = 0;
        var preservedLocked = new List<AgentId>();
        foreach (var session in _supervisor.Sessions.ToList())
        {
            if (session.Agent.Locked)
            {
                preservedLocked.Add(session.Agent.Id);
                continue;
            }

            if (await _supervisor.Kill(session.Agent.Id, cancellationToken))
            {
                killed++;
            }
        }

        // Спавним дерево шаблона (родители раньше детей), мапя ключи в AgentId.
        // humanInitiated: человек — архитектор графа, иерархия ролей не связывает.
        var specByKey = template.Agents.ToDictionary(a => a.Key, StringComparer.Ordinal);
        var spawned = new Dictionary<string, AgentId>(StringComparer.Ordinal);

        void SpawnSpec(WorkflowAgentSpec spec)
        {
            if (spawned.ContainsKey(spec.Key))
            {
                return;
            }

            AgentId? parentId = null;
            if (spec.ParentKey is not null
                && specByKey.TryGetValue(spec.ParentKey, out var parentSpec))
            {
                SpawnSpec(parentSpec);
                parentId = spawned[spec.ParentKey];
            }

            var id = _supervisor.Spawn(
                spec.ProfileId,
                string.IsNullOrWhiteSpace(spec.Name) ? spec.ProfileId : spec.Name,
                spec.Persistent,
                slotPriority: spec.SlotPriority,
                spawnedBy: parentId,
                systemPromptOverride: spec.SystemPrompt,
                locked: spec.Locked,
                humanInitiated: true);
            spawned[spec.Key] = id;
        }

        foreach (var spec in template.Agents)
        {
            SpawnSpec(spec);
        }

        // Выжившие залоченные становятся корнями (SpawnedBy=null): их прежние
        // спавнеры мертваны, юзер реатачит их куда нужно (решение владельца).
        foreach (var lockedId in preservedLocked)
        {
            _supervisor.Reparent(lockedId, null);
        }

        return new WorkflowApplyResult(killed, spawned.Count, preservedLocked.Count);
    }
}

/// <summary>Итог применения воркфлоу (для обратной связи UI).</summary>
/// <param name="Killed">Сколько агентов снесено (нелокнутые).</param>
/// <param name="Spawned">Сколько агентов создано из шаблона.</param>
/// <param name="PreservedLocked">Сколько залоченных нод выжило (стали корнями).</param>
public sealed record WorkflowApplyResult(int Killed, int Spawned, int PreservedLocked);