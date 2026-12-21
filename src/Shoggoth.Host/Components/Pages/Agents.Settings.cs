using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Background;
using Shoggoth.Core.Board;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Compaction;
using Shoggoth.Core.Events;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Projects;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Storage;
using Shoggoth.Core.Todo;
using Shoggoth.Core.Tools;
using Shoggoth.Host;
using Shoggoth.Host.Components;
using Shoggoth.Host.Components.Chat;
using Shoggoth.Infrastructure.Config;
using Shoggoth.Infrastructure.Llm;
using Shoggoth.Infrastructure.Storage;
using System.IO;

namespace Shoggoth.Host.Components.Pages;

public partial class Agents
{
    /// <summary>Чип серверного слота: id сервера, индекс слота, класс точки, тултип.</summary>
    private sealed record SlotChipView(string ServerId, string Slot, string DotClass, string Title);

    private SlotChipView? SlotChip(AgentSession session)
    {
        var usage = Slots.Usage.List();
        if (AgentEfficiencyReport.WarmSlot(Supervisor, session, usage) is { } warm)
            return new(warm.ServerId, warm.Slot, warm.DotClass, warm.Title);
        var lease = usage.FirstOrDefault(l => l.AgentId == session.Agent.Id.Value);
        if (lease is not null && AgentEfficiencyReport.OwnsSlot(Projects, session))
        {
            var slot = lease.Capacity >= 2 && lease.SlotIndex >= 0
                ? $"[{lease.SlotIndex}]"
                : "";
            var slotPhrase = slot.Length > 0 ? $" слот {slot} сервера" : " слот сервера";
            return new SlotChipView(
                lease.ServerId,
                slot,
                "run",
                $"Трудится сейчас: держит{slotPhrase} {lease.ServerId} " +
                $"(аренда с {lease.AcquiredAt.LocalDateTime:HH:mm:ss}).");
        }

        if (Supervisor.EffectiveServerPreference(session) is { Count: > 0 } preference)
        {
            var head = preference[0];
            var hint = AgentEfficiencyReport.ServerPriority(Slots, head);
            return new SlotChipView(head, "", hint.DotClass, hint.Title);
        }

        return null;
    }

    /// <summary>Быстрый контроль: выбор одного = оверрайд, пусто = наследовать профиль.</summary>
    private void SetServerPreference(AgentSession session, IReadOnlyList<string> ids)
    {
        try
        {
            // Мягкость сохраняем: быстрый Single-пикер меняет только список,
            // а не режим (пустой список флаг сам сбрасывает SetServerPreference).
            Supervisor.SetServerPreference(session.Agent.Id, ids.Count == 0 ? null : ids,
                session.Agent.SoftServerPreference);
        }
        catch (InvalidOperationException)
        {
            // Endpoint удалён/выключен (SERVER_TOGGLE) между рендером и выбором —
            // игнор: перерисовка покажет актуальный список.
        }

        Ui(session.Agent.Id.Value).ServerMenuOpen = false;
    }

    /// <summary>«Забыть» сироту в селекторе: сервер вычищается из всех списков и пинов.</summary>
    private void ForgetServer(string serverId) => ServerRefs.Forget(serverId);

    private void ToggleServerEnabled((string Id, bool Enabled) command)
    {
        var endpoint = Slots.Endpoints.FirstOrDefault(e => e.Id == command.Id);
        if (endpoint is null)
        {
            return;
        }

        // Единая точка toggle'а (ServerStateService → server-states.json), как в
        // виджете «Система» и настройках — состояние «включён» не разъезжается.
        States.SetEnabled(command.Id, command.Enabled);
    }

    // — Полки инструментов (TOOL_SHELVES): бейдж карточки + тумблеры меню «⋮» —

    /// <summary>Имена активных полок для бейджа; помеченные на staged-деактивацию — «→off».</summary>
    private static string ShelfBadge(AgentSession session) => string.Join(", ",
        session.ActiveShelves.Select(name =>
            session.PendingShelves.Contains(name, StringComparer.OrdinalIgnoreCase)
                ? $"{name.ToLowerInvariant()}→off"
                : name.ToLowerInvariant()));

    /// <summary>
    /// Тумблер полки: активна и не помечена — деактивировать (staged); помечена
    /// (пере-активация отменяет отложенную деактивацию) или неактивна — активировать.
    /// </summary>
    private void ToggleShelf(AgentSession session, ToolGroup group)
    {
        var name = group.ToString();
        var isPending = session.PendingShelves.Contains(name, StringComparer.OrdinalIgnoreCase);
        var isActive = session.ActiveShelves.Contains(name, StringComparer.OrdinalIgnoreCase);
        if (isActive && !isPending)
        {
            Supervisor.DeactivateShelf(session.Agent.Id, group);
        }
        else
        {
            Supervisor.ActivateShelf(session.Agent.Id, group);
        }

        StateHasChanged();
    }

    // — Настройки ноды (паритет с /workspace) —

    /// <summary>Id агента с открытой модалкой настроек (null — закрыта).</summary>
    private string? _settingsAgentId;

    private AgentSession? SettingsSession => _settingsAgentId is null
        ? null
        : Supervisor.FindSession(new AgentId(_settingsAgentId));

    private void OpenNodeSettings(AgentSession session)
    {
        Ui(session.Agent.Id.Value).MenuOpen = false;
        _settingsAgentId = session.Agent.Id.Value;
    }

    private void CloseNodeSettings() => _settingsAgentId = null;

    /// <summary>Цепочка семплера в настройках ноды: оверрайд уровня агента (действует со следующего хода).</summary>
    private void OnNodeSamplingChanged(AgentSamplingOverride? o)
    {
        if (SettingsSession is null) return;
        Supervisor.SetSamplingOverride(SettingsSession.Agent.Id, o);
    }

    private bool AnyAgentRunning() => Supervisor.Sessions.Any(s => s.Running);

    private static string RoleLabel(AgentSession? session) =>
        session?.Profile.EffectiveRole.ToString() ?? "";

    /// <summary>Кандидаты в родители: все агенты кроме редактируемого.</summary>
    private IReadOnlyList<ParentOption> ParentOptions() => Supervisor.Sessions
        .Where(s => s.Agent.Id.Value != _settingsAgentId)
        .Select(s => new ParentOption(s.Agent.Id.Value, s.Agent.Name))
        .ToList();

    private void SaveNodeSettings(NodeSettingsPayload payload)
    {
        _settingsAgentId = null;
        var id = new AgentId(payload.AgentId);
        var session = Supervisor.FindSession(id);
        if (session is null)
        {
            return;
        }

        var ui = Ui(payload.AgentId);

        if (session.Agent.Name != payload.Name && !string.IsNullOrWhiteSpace(payload.Name))
        {
            Supervisor.Rename(id, payload.Name);
        }

        if (session.Agent.Locked != payload.Locked)
        {
            Supervisor.SetLocked(id, payload.Locked);
        }

        if (session.Agent.SlotPriority != payload.SlotPriority)
        {
            Supervisor.SetSlotPriority(id, payload.SlotPriority);
        }

        if ((session.Agent.SystemPromptOverride ?? "") != (payload.SystemPrompt ?? ""))
        {
            if (!Supervisor.SetSystemPromptOverride(id, payload.SystemPrompt))
            {
                ui.StatusText = "Промпт не изменён: агент занят — дождитесь конца его хода";
            }
        }

        if (!SameServerPreference(session.Agent.ServerPreference, payload.ServerPreference)
            || session.Agent.SoftServerPreference != payload.SoftServerPreference)
        {
            try
            {
                Supervisor.SetServerPreference(id, payload.ServerPreference, payload.SoftServerPreference);
            }
            catch (InvalidOperationException ex)
            {
                ui.StatusText = ex.Message;
            }
        }

        var currentParent = session.Agent.SpawnedBy?.Value;
        if (currentParent != payload.ParentId)
        {
            try
            {
                Supervisor.Reparent(
                    id, payload.ParentId is null ? null : new AgentId(payload.ParentId));
            }
            catch (InvalidOperationException ex)
            {
                ui.StatusText = ex.Message;
            }
        }

        StateHasChanged();
    }

    /// <summary>Равенство списков приоритетов серверов (null — наследовать профиль).</summary>
    private static bool SameServerPreference(IReadOnlyList<string>? a, IReadOnlyList<string>? b) =>
        a is null == b is null && (a is null || a.SequenceEqual(b!));
}
