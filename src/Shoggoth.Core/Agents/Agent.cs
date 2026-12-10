namespace Shoggoth.Core.Agents;

/// <summary>Состояния агента (DESIGN.md §4.4): idle → running → waiting → idle / dead.</summary>
public enum AgentState
{
    Idle,
    Running,
    Waiting,
    Dead,
}

/// <summary>
/// Экземпляр агента: профиль + жизненный цикл. Persistent-агенты живут между
/// задачами и имеют историю; one-shot умирают после делегированного хода
/// (delegate_task убивает их в finally; DESIGN.md §4.2).
/// </summary>
public sealed class Agent
{
    public required AgentId Id { get; init; }

    /// <summary>Отображаемое имя (из профиля).</summary>
    public required string Name { get; init; }

    /// <summary>Id профиля (config/profiles/*.json).</summary>
    public required string ProfileId { get; init; }

    public AgentState State { get; set; } = AgentState.Idle;

    /// <summary>Persistent: живёт между задачами, получает push-сообщения.</summary>
    public bool Persistent { get; init; }

    /// <summary>Текущая задача (null — свободен).</summary>
    public string? CurrentTaskId { get; set; }

    /// <summary>Пиннинг сервера (null — из профиля или любой доступный).</summary>
    public string? ServerId { get; set; }

    /// <summary>
    /// Кто заспавнил этого агента (иерархия директор→воркеры, UI_PLAN §B2).
    /// null — корень (директор или агент, спавненный человеком).
    /// </summary>
    public AgentId? SpawnedBy { get; set; }

    /// <summary>
    /// Приоритет на серверные слоты (DESIGN.md §5.2): когда слотов endpoint'а
    /// не хватает, агенты с большим приоритетом обслуживаются раньше.
    /// Выставляется при спавне (директор); 0 — обычный приоритет.
    /// </summary>
    public int SlotPriority { get; set; }
}