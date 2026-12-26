using Shoggoth.Core.Agents;
using Shoggoth.Core.Runtime;

namespace Shoggoth.Core.Scripts;

/// <summary>
/// Live-обёртка над AgentSession для скриптов (волна 5 SCRIPT_BUNDLES).
/// Директор работает с конкретным агентом: agent.History(), agent.Send(), agent.Todos().
///
/// ВАЖНО: это НЕ сущность вне рантайма. Тонкая обёртка над существующим AgentSession:
/// без своей персистентности, без своего lifecycle. Мутации идут через доменные
/// сервисы (AgentSupervisor, TodoService), guardrails сохраняются.
/// </summary>
public sealed class AgentRef
{
    private readonly AgentSession _session;
    private readonly AgentsFacade _facade;

    internal AgentRef(AgentSession session, AgentsFacade facade)
    {
        _session = session;
        _facade = facade;
    }

    // === Идентичность (live-свойства, читают из сессии) ===

    public AgentId Id => _session.Agent.Id;

    public string Name => _session.Agent.Name;

    public string Role => _session.Profile.EffectiveRole.ToString();

    public string State => _session.Agent.State.ToString();

    public bool Persistent => _session.Agent.Persistent;

    public bool IsRunning => _session.Running;

    /// <summary>Снапшот идентичности (для совместимости со старым API).</summary>
    public AgentInfo Info() => new(Id, Name, Role, State, Persistent);

    // === История (снапшот под ConversationGate) ===

    /// <summary>
    /// Снапшот истории разговора. LINQ по Messages: Where, Select, TakeLast, GroupBy.
    /// Arguments экспонируются: директор видит что воркер передал в тулз. Чтение
    /// чужой истории фиксирует ребро «внимание» на /workspace (паритет с read_agent).
    /// </summary>
    public AgentHistory History() => _facade.CaptureHistory(_session);

    // === Дерево агентов ===

    /// <summary>Начальник агента; null — корень либо сессия начальника уже мертва.</summary>
    public AgentRef? Boss
    {
        get
        {
            if (_session.Agent.SpawnedBy is not { } bossId)
                return null;
            return _facade.Get(bossId);
        }
    }

    /// <summary>Подчинённые агенты (дети этого агента).</summary>
    public IReadOnlyList<AgentRef> Subordinates =>
        [.. _facade.ListAgents().Where(a => a.Boss?.Id == Id)];

    // === Действия (делегируют фасаду, tool-политика сохраняется) ===

    /// <summary>Отправить сообщение агенту (пробуждает агента).</summary>
    public void Send(string text) => _facade.Send(Id, text);

    /// <summary>Убить агента (locked-агенты защищены).</summary>
    public Task<bool> Kill() => _facade.Kill(Id);

    /// <summary>Спавнить подчинённого агента (родитель — этот агент).</summary>
    public AgentRef Spawn(SpawnSpec spec)
    {
        // SpawnAsync синхронен внутри (Task.FromResult) — GetResult() не блокирует
        // и не дедлокает; скрипт-контекст (RunAsync) живёт без SyncContext.
        var handle = _facade.Spawn(spec, parent: Id).GetAwaiter().GetResult();
        return _facade.Get(handle) ?? throw new InvalidOperationException("спавн не удался");
    }

    // === Todos ===

    /// <summary>Todo-лист агента (строки).</summary>
    public IReadOnlyList<string> Todos() => _facade.GetTodos(Id);

    /// <summary>Заменить todo-лист агента (полная замена).</summary>
    public void SetTodo(IReadOnlyList<string> items) => _facade.SetTodo(Id, items);

    public override string ToString() => $"{Name} ({Id.Value}) {State}";
}
