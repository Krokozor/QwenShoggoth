using System.IO;
using System.Net.Http;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Background;
using Shoggoth.Core.Board;
using Shoggoth.Core.Browser;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Compaction;
using Shoggoth.Core.Events;
using Shoggoth.Core.Git;
using Shoggoth.Core.IO;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Mcp;
using Shoggoth.Core.Projects;
using Shoggoth.Core.Review;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Security;
using Shoggoth.Core.SelfBuild;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Storage;
using Shoggoth.Core.Todo;
using Shoggoth.Core.Toolbar;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Images;
using Shoggoth.Core.Tools.Shell;
using Shoggoth.Host;
using Shoggoth.Host.Components;
using Shoggoth.Host.Components.Chat;
using Shoggoth.Host.Components.Layout;
using Shoggoth.Host.Components.Rail;
using Shoggoth.Infrastructure.Config;
using Shoggoth.Infrastructure.Llm;
using Shoggoth.Infrastructure.Profiles;
using TaskStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Host.Components.Pages;

public partial class Workspace
{
    /// <summary>
    /// Идёт ли генерация (ход хоть одного агента). Гейт «сборка команды до
    /// работы» (TEAM_SETUP): структурные операции (смена родителя, применение
    /// воркфлоу) заблокированы, пока агент генерит.
    /// </summary>
    private bool AnyAgentRunning() => Supervisor.Sessions.Any(s => s.Running);

    private static string RoleLabel(WorkspaceNodeModel? node) =>
        node?.Session?.Profile.EffectiveRole.ToString() ?? "";

    /// <summary>Кандидаты в родители: все агентские ноды кроме редактируемой.</summary>
    private IReadOnlyList<ParentOption> ParentOptions() => Nodes
        .Where(n => n.Kind == WorkspaceNodeKind.Agent && n.Id != _settingsAgentId)
        .Select(n => new ParentOption(n.Id, n.Name))
        .ToList();

    /// <summary>
    /// Применяет изменения ноды из модалки: имя, лок, приоритет слотов, оверрайд
    /// промпта, смену родителя. Каждая операция — через AgentSupervisor (персист +
    /// события + SessionsChanged → перерисовка). Ошибки (генерация идёт / цикл в
    /// иерархии) — в статусную строку ноды, модалка при этом закрыта.
    /// </summary>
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

    // — TEAM_SETUP волна 2: палитра + drag-and-drop спавн —

    /// <summary>Профиль, который сейчас тянут (id); null — драга нет.</summary>
    private string? _draggingProfileId;

    /// <summary>«Типы» агентов для палитры (профили, отсортированные по имени).</summary>
    private IReadOnlyList<AgentProfile> PaletteProfiles =>
        Supervisor.Profiles.Values.OrderBy(p => p.Name, StringComparer.Ordinal).ToList();

    private void OnPaletteDragStart(string profileId) => _draggingProfileId = profileId;

    private void OnPaletteDragEnd() => _draggingProfileId = null;

    // — WORKSPACE_RAIL: правый релс — виджеты —

    /// <summary>Шорткат: настройки → вкладка «Профили агентов» → форма нового профиля.</summary>
    private void OpenNewProfile() => Nav.NavigateTo("/settings?tab=profiles&new=1");

    /// <summary>
    /// Сброс на канву: спавн агента из тянутого профиля. На ноду — ребёнок
    /// (spawnedBy), в пустое место — корень (чатбот). Иерархия ролей не
    /// связывает (humanInitiated) — человек архитектор графа.
    /// </summary>
    private async Task OnCanvasDrop(DragEventArgs e)
    {
        var profileId = _draggingProfileId;
        _draggingProfileId = null;
        if (profileId is null)
        {
            return;
        }

        string? targetId = null;
        try
        {
            targetId = await JS.InvokeAsync<string?>(
                "workspace.nodeAtPoint", e.ClientX, e.ClientY);
        }
        catch
        {
            // JS-модуль устарел/не загрузился — спавним корнем.
        }

        SpawnFromPalette(profileId, targetId);
    }

    private void SpawnFromPalette(string profileId, string? targetId)
    {
        if (!Supervisor.Profiles.TryGetValue(profileId, out var profile))
        {
            return;
        }

        AgentId? spawnedBy = null;
        if (targetId is not null && Supervisor.FindSession(new AgentId(targetId)) is { } target)
        {
            spawnedBy = target.Agent.Id;
        }

        Supervisor.Spawn(
            profileId,
            UniqueAgentName(profile.Name),
            spawnedBy: spawnedBy,
            humanInitiated: true);
    }

    /// <summary>Имя агента без коллизий в текущей сессии («Исполнитель 2», …).</summary>
    private string UniqueAgentName(string baseName)
    {
        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = "Агент";
        }

        var taken = new HashSet<string>(
            Supervisor.Sessions.Select(s => s.Agent.Name), StringComparer.Ordinal);
        if (taken.Contains(baseName))
        {
            for (var n = 2; ; n++)
            {
                var candidate = $"{baseName} {n}";
                if (!taken.Contains(candidate))
                {
                    return candidate;
                }
            }
        }

        return baseName;
    }

    private void OnNodeSamplingChanged(AgentSamplingOverride? o)
    {
        if (SettingsNode?.Session is not { } s) return;
        Supervisor.SetSamplingOverride(s.Agent.Id, o);
    }

    private async Task FitAsync()
    {
        await JS.InvokeVoidAsync("workspace.fit");
    }

    private async Task ResetLayoutAsync()
    {
        await JS.InvokeVoidAsync("workspace.resetLayout");
    }

}

