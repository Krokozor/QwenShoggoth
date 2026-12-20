namespace Shoggoth.Host.Components;

/// <summary>
/// Изменения ноды из модалки «Настройки ноды» (TEAM_SETUP волна 2).
/// Workspace.razor применяет их к <c>AgentSupervisor</c> (Rename /
/// SetSystemPromptOverride / SetLocked / Reparent).
/// </summary>
/// <param name="AgentId">Id редактируемой ноды.</param>
/// <param name="Name">Новое отображаемое имя.</param>
/// <param name="SystemPrompt">
/// Оверрайд системного промпта; null/пусто — сброс (промпт из профиля).
/// </param>
/// <param name="Locked">Защита от удаления (kill_agent отклоняет).</param>
/// <param name="SlotPriority">Приоритет внутри слота (порядок в очереди на слот).</param>
/// <param name="ParentId">Новый родитель; null — корень иерархии.</param>
/// <param name="ServerPreference">
/// Приоритеты серверов ноды (SERVER_PREFERENCE): непустой список побеждает,
/// null — нет оверрайда (наследует профиль, затем глобал).
/// </param>
/// <param name="SoftServerPreference">Мягкий ли оверрайд («авто, порядок из списка»).</param>
public sealed record NodeSettingsPayload(
    string AgentId,
    string Name,
    string? SystemPrompt,
    bool Locked,
    int SlotPriority,
    string? ParentId,
    IReadOnlyList<string>? ServerPreference,
    bool SoftServerPreference = false);

/// <summary>Вариант родителя для дропдауна «Указать родителя».</summary>
/// <param name="Id">Id агента-родителя.</param>
/// <param name="Name">Отображаемое имя (для списка).</param>
public sealed record ParentOption(string Id, string Name);