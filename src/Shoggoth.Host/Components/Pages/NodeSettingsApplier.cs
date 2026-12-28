using Shoggoth.Core.Agents;
using Shoggoth.Core.Runtime;
using Shoggoth.Host.Components;

namespace Shoggoth.Host.Components.Pages;

/// <summary>
/// Применение изменений ноды из модалки «Настройки ноды»: имя, лок, приоритет
/// слотов, оверрайд промпта, серверный приоритет, родитель. Единая точка для
/// страниц <c>Agents</c> и <c>Workspace</c> (раньше две побайтово одинаковые
/// копии <c>SaveNodeSettings</c> — DRY-аудит 2026-12-28, п. 2). Каждая
/// операция — через <see cref="AgentSupervisor"/> (персист + события).
/// Ошибки (генерация идёт / цикл в иерархии) — через <paramref name="setStatus"/>
/// вызывающей страницы, модалка при этом закрыта.
/// </summary>
internal static class NodeSettingsApplier
{
    /// <summary>
    /// Применить <paramref name="payload"/> к сессии агента. Возвращает false,
    /// если сессии нет (вызывающий не должен перерисовывать — модалка уже
    /// закрыта вызывающим).
    /// </summary>
    internal static bool Apply(AgentSupervisor supervisor, NodeSettingsPayload payload, Action<string> setStatus)
    {
        var id = new AgentId(payload.AgentId);
        var session = supervisor.FindSession(id);
        if (session is null)
        {
            return false;
        }

        if (session.Agent.Name != payload.Name && !string.IsNullOrWhiteSpace(payload.Name))
        {
            supervisor.Rename(id, payload.Name);
        }

        if (session.Agent.Locked != payload.Locked)
        {
            supervisor.SetLocked(id, payload.Locked);
        }

        if (session.Agent.SlotPriority != payload.SlotPriority)
        {
            supervisor.SetSlotPriority(id, payload.SlotPriority);
        }

        if ((session.Agent.SystemPromptOverride ?? "") != (payload.SystemPrompt ?? ""))
        {
            if (!supervisor.SetSystemPromptOverride(id, payload.SystemPrompt))
            {
                setStatus("Промпт не изменён: агент занят — дождитесь конца его хода");
            }
        }

        if (!SameServerPreference(session.Agent.ServerPreference, payload.ServerPreference)
            || session.Agent.SoftServerPreference != payload.SoftServerPreference)
        {
            try
            {
                supervisor.SetServerPreference(id, payload.ServerPreference, payload.SoftServerPreference);
            }
            catch (InvalidOperationException ex)
            {
                setStatus(ex.Message);
            }
        }

        var currentParent = session.Agent.SpawnedBy?.Value;
        if (currentParent != payload.ParentId)
        {
            try
            {
                supervisor.Reparent(
                    id, payload.ParentId is null ? null : new AgentId(payload.ParentId));
            }
            catch (InvalidOperationException ex)
            {
                setStatus(ex.Message);
            }
        }

        return true;
    }

    /// <summary>Равенство списков приоритетов серверов (null — наследовать профиль).</summary>
    private static bool SameServerPreference(IReadOnlyList<string>? a, IReadOnlyList<string>? b) =>
        a is null == b is null && (a is null || a.SequenceEqual(b!));
}
