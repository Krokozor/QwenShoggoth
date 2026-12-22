using Shoggoth.Core.Agents;
using Shoggoth.Core.Events;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Todo;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Scripts;

/// <summary>
/// Спецификация спавна (SCRIPT_BUNDLES): гора аргументов spawn_agent превращается
/// в record с именованными полями — скрипт собирает спавн композицией, а не
/// порядком позиционных аргументов.
/// </summary>
public sealed class SpawnSpec
{
    /// <summary>Id профиля исполнителя (обязателен).</summary>
    public required string ProfileId { get; init; }

    /// <summary>Отображаемое имя; пусто — имя профиля.</summary>
    public string? Name { get; init; }

    /// <summary>Персистентный агент (живёт между задачами).</summary>
    public bool Persistent { get; init; }

    /// <summary>Карточка канбана, под которую спавним (assign + worktree).</summary>
    public string? TaskId { get; init; }

    /// <summary>Уточнение к карточке (требует TaskId, не совмещается с FirstMessage).</summary>
    public string? TaskNote { get; init; }

    /// <summary>Полная формулировка задания вместо текста карточки.</summary>
    public string? FirstMessage { get; init; }

    /// <summary>Приоритет слотов (0 — обычный).</summary>
    public int SlotPriority { get; init; }

    /// <summary>Переопределение приоритета серверов: упорядоченные id endpoint'ов.</summary>
    public IReadOnlyList<string>? Servers { get; init; }
}

/// <summary>
/// Хендл агента под рантайм-менеджментом (SCRIPT_BUNDLES: фасад инжектирует
/// сервисы-глаголы, а не конструируемые сущности — объект вне рантайма без
/// персистентности/ворктри/orphan recovery был бы ловушкой). Мутации — через
/// методы фасада; хендл — только ссылка на id.
/// </summary>
public sealed class AgentHandle
{
    public AgentHandle(AgentId id) => Id = id;

    public AgentId Id { get; }

    public override string ToString() => Id.Value;
}

/// <summary>Снимок агента для скриптов (id, имя, роль, состояние, задача, персистентность).</summary>
public sealed record AgentInfo(
    AgentId Id,
    string Name,
    string Role,
    string State,
    string? TaskId,
    bool Persistent);

/// <summary>
/// Домейн-API «управление агентами» (SCRIPT_BUNDLES волна 1): V2-поверхность над
/// теми же доменными сервисами, что и V1-тулзы (AgentSupervisor, TodoService) —
/// параллельной логики нет, паритет по построению.
///
/// Guardrails в два слоя: (1) tool-политика профиля вызывающего (маппинг метод →
/// V1-тулза: spawn_agent/send_to_agent/kill_agent/list_agents/agent_status/
/// todo_write) — V2 не обходит DeniedTools/AllowedTools/stance; (2) доменные
/// сервисы (иерархия ролей спавна — единая точка AgentSupervisor.Spawn, §4.6).
/// Отказы — InvalidOperationException: движок скриптов конвертирует в «Error: …»
/// текст (прецедент ToolRegistry, §16.6).
/// </summary>
public sealed class AgentsFacade
{
    private readonly AgentSupervisor _supervisor;
    private readonly TodoService? _todos;
    private readonly AgentId? _caller;
    private readonly AgentProfile? _callerProfile;

    /// <param name="caller">
    /// Агент-вызывающий. Null — рантайм-контекст (бандл, загруженный на старте):
    /// tool-политика профиля не применяется (профиля нет), иерархия спавна не
    /// действует (spawnedBy=null — путь человека/бутстрапа). Код бандла — траст-
    /// класса встроенных тулз (его пишет директор/владелец, §2).
    /// </param>
    public AgentsFacade(AgentSupervisor supervisor, TodoService? todos, AgentId? caller)
    {
        _supervisor = supervisor;
        _todos = todos;
        _caller = caller;
        _callerProfile = caller is { } id ? FindSession(id)?.Profile : null;
    }

    /// <summary>
    /// Поиск сессии БЕЗ броска: <see cref="AgentSupervisor.GetSession"/> при отсутствии
    /// бросает, а фасаду нужен мягкий путь (тесты/гонка «спавнера убили во время хода»).
    /// </summary>
    private AgentSession? FindSession(AgentId id) =>
        _supervisor.Sessions.FirstOrDefault(session => session.Agent.Id == id);

    /// <summary>Актор вызывающего: «agent:{id}» либо «runtime» (контекст бандла).</summary>
    private string Actor => _caller is { } callerId ? Actors.Agent(callerId.Value) : Actors.Runtime;

    /// <summary>
    /// Tool-политика вызывающего для маппинга V2-метод → V1-тулза: V2-поверхность
    /// не обходит DeniedTools/AllowedTools/stance профиля (паритет с V1).
    /// Сессия вызывающего не найдена — не блокируем (прецедент guard'а Spawn).
    /// </summary>
    private void RequireTool(string toolName)
    {
        if (_callerProfile is null)
        {
            return;
        }

        if (!ToolPolicy.IsRegistryAllowed(_callerProfile, toolName))
        {
            throw new InvalidOperationException(
                $"тулза '{toolName}' недоступна твоему профилю ({_callerProfile.Id}) — " +
                "V2-поверхность не обходит tool-политику.");
        }
    }

    private AgentSession RequireSession(AgentHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        return FindSession(handle.Id)
               ?? throw new InvalidOperationException($"агент '{handle.Id.Value}' не найден");
    }

    [ScriptApiDoc("Spawn an agent by profile; role hierarchy (director -> any, manager -> workers only) is enforced by the runtime. Returns a handle.")]
    public async Task<AgentHandle> Spawn(SpawnSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        RequireTool(ToolNames.SpawnAgent);
        if (string.IsNullOrWhiteSpace(spec.ProfileId))
        {
            throw new InvalidOperationException("SpawnSpec.ProfileId обязателен");
        }

        var id = await _supervisor.SpawnAndAssignAsync(
            spec.ProfileId,
            string.IsNullOrWhiteSpace(spec.Name) ? spec.ProfileId : spec.Name,
            spec.Persistent,
            spec.TaskId,
            Actor,
            spec.SlotPriority,
            spawnedBy: _caller,
            notify: true,
            taskNote: spec.TaskNote,
            serverPreference: spec.Servers,
            firstMessage: spec.FirstMessage);
        return new AgentHandle(id);
    }

    [ScriptApiDoc("Send a text message to an agent inbox (wakes the agent up).")]
    public void Send(AgentHandle to, string text)
    {
        RequireTool(ToolNames.SendToAgent);
        var session = RequireSession(to);
        _supervisor.Send(session.Agent.Id, text, from: Actor);
    }

    [ScriptApiDoc("Replace an agent TODO list (full replacement). Self is always allowed; other agents - director/manager only.")]
    public void SetTodo(AgentHandle agent, IReadOnlyList<string> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        RequireTool(ToolNames.TodoWrite);
        var session = RequireSession(agent);
        var isSelf = _caller is { } callerId && session.Agent.Id.Equals(callerId);
        if (!isSelf
            && _callerProfile?.EffectiveRole is not (AgentRole.Director or AgentRole.Manager))
        {
            throw new InvalidOperationException(
                $"todo другого агента правит только директор/менеджер (твоя роль: " +
                $"{_callerProfile?.EffectiveRole.ToString() ?? "неизвестна"}).");
        }

        if (_todos is null)
        {
            throw new InvalidOperationException("todo-сервис недоступен в этом контексте");
        }

        _todos.Write(
            session.Agent.Id,
            [.. items.Select(text => new TodoItem { Content = text })],
            TodoList.SourceAgent);
    }

    [ScriptApiDoc("Kill an agent; locked nodes are protected (parity with kill_agent).")]
    public async Task<bool> Kill(AgentHandle agent)
    {
        RequireTool(ToolNames.KillAgent);
        var session = RequireSession(agent);
        if (session.Agent.Locked)
        {
            throw new InvalidOperationException(
                $"агент '{session.Agent.Name}' залочен владельцем — удаление заблокировано.");
        }

        return await _supervisor.Kill(session.Agent.Id);
    }

    [ScriptApiDoc("List all live agents: id, name, role, state, task, persistent.")]
    public IReadOnlyList<AgentInfo> List()
    {
        RequireTool(ToolNames.ListAgents);
        return [.. _supervisor.Sessions.Select(Info).OrderBy(info => info.Name, StringComparer.Ordinal)];
    }

    [ScriptApiDoc("Read one agent status; null - not found.")]
    public AgentInfo? Get(AgentHandle agent)
    {
        RequireTool(ToolNames.AgentStatus);
        return agent is null ? null : FindSession(agent.Id) is { } session ? Info(session) : null;
    }

    private static AgentInfo Info(AgentSession session) => new(
        session.Agent.Id,
        session.Agent.Name,
        session.Profile.EffectiveRole.ToString(),
        session.Agent.State.ToString(),
        session.Agent.CurrentTaskId,
        session.Agent.Persistent);
}