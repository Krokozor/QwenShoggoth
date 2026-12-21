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
    private void OnChanged() => InvokeAsync(StateHasChanged);

    private void OnStreamChanged(AgentId agentId) =>
        _ = InvokeAsync(StateHasChanged);

    private AgentUi Ui(string agentId)
    {
        if (!_uis.TryGetValue(agentId, out var ui))
        {
            _uis[agentId] = ui = new AgentUi();
        }

        return ui;
    }

    /// <summary>Дерево агентов: закреплённые сверху, затем иерархия спавна.</summary>
    private List<(AgentSession Session, int Depth)> Tree
    {
        get
        {
            var sessions = Supervisor.Sessions;
            var byId = sessions.ToDictionary(s => s.Agent.Id);
            var children = new Dictionary<AgentId, List<AgentSession>>();
            var roots = new List<AgentSession>();

            foreach (var session in sessions)
            {
                if (session.Agent.SpawnedBy is { } parent
                    && parent != session.Agent.Id
                    && byId.ContainsKey(parent))
                {
                    if (!children.TryGetValue(parent, out var list))
                    {
                        children[parent] = list = [];
                    }

                    list.Add(session);
                }
                else
                {
                    roots.Add(session);
                }
            }

            var result = new List<(AgentSession, int)>();

            void Walk(AgentSession session, int depth)
            {
                result.Add((session, depth));
                if (children.TryGetValue(session.Agent.Id, out var kids))
                {
                    foreach (var kid in kids.OrderBy(k => k.Agent.Name, StringComparer.Ordinal))
                    {
                        Walk(kid, depth + 1);
                    }
                }
            }

            foreach (var pinnedSession in sessions
                         .Where(s => pinned.Contains(s.Agent.Id.Value))
                         .OrderBy(s => s.Agent.Name, StringComparer.Ordinal))
            {
                Walk(pinnedSession, 0);
            }

            foreach (var root in roots
                         .Where(r => !pinned.Contains(r.Agent.Id.Value))
                         .OrderBy(r => r.Agent.Name, StringComparer.Ordinal))
            {
                Walk(root, 0);
            }

            return result;
        }
    }

    private static IEnumerable<ChatMessage> LastMessages(AgentSession session) =>
        // Снимок под ConversationGate (волна 2, P1-3): живое перечисление
        // падает на конкурентной мутации AgentLoop.
        session.ConversationSnapshot()
            .Where(m => m.Role is ChatRole.User or ChatRole.Assistant)
            .TakeLast(4);

    private static string RoleLabel(ChatRole role) => role switch
    {
        ChatRole.User => "вы",
        ChatRole.Assistant => "агент",
        _ => role.ToString().ToLowerInvariant(),
    };

    private static string PreviewOf(ChatMessage message)
    {
        if (!string.IsNullOrWhiteSpace(message.Content))
        {
            return message.Content;
        }

        return message.ToolCalls.Count > 0
            ? $"→ {string.Join(", ", message.ToolCalls.Select(c => c.Name))}"
            : "(пусто)";
    }

    // — Меню карточки и панели (паритет с меню ноды /workspace) —

    /// <summary>Закрыть все открытые меню всех карточек (одно меню за раз).</summary>
    private void CloseAllMenus()
    {
        foreach (var ui in _uis.Values)
        {
            ui.MenuOpen = false;
            ui.ServerMenuOpen = false;
        }
    }

    private void ToggleMenu(string agentId)
    {
        var wasOpen = Ui(agentId).MenuOpen;
        CloseAllMenus();
        if (!wasOpen)
        {
            Ui(agentId).MenuOpen = true;
        }
    }

    private void ToggleServerMenu(string agentId)
    {
        var wasOpen = Ui(agentId).ServerMenuOpen;
        CloseAllMenus();
        if (!wasOpen)
        {
            Ui(agentId).ServerMenuOpen = true;
        }
    }

    private void ToggleTodo(string agentId)
    {
        CloseAllMenus();
        Ui(agentId).TodoOpen = !Ui(agentId).TodoOpen;
    }

    private void ToggleFiles(string agentId)
    {
        CloseAllMenus();
        var ui = Ui(agentId);
        ui.FilesOpen = !ui.FilesOpen;
        if (ui.FilesOpen)
        {
            var id = new AgentId(agentId);
            ui.FilesRoot = Files.ResolveRoot(id);
            ui.FileList = Files.List(id);
            ui.OpenFileContent = null;
        }
    }

    private void ToggleProcesses(string agentId)
    {
        CloseAllMenus();
        Ui(agentId).ProcessesOpen = !Ui(agentId).ProcessesOpen;
    }

    private void ToggleEvents(string agentId)
    {
        CloseAllMenus();
        Ui(agentId).EventsOpen = !Ui(agentId).EventsOpen;
    }

    private void ToggleMemory(string agentId)
    {
        CloseAllMenus();
        var ui = Ui(agentId);
        ui.MemoryOpen = !ui.MemoryOpen;
        if (ui.MemoryOpen)
        {
            ui.Layers = Store.LoadLayers(agentId);
        }
    }

    private void OpenFile(string agentId, string path)
    {
        var (ok, content, error) = Files.Read(new AgentId(agentId), path);
        Ui(agentId).OpenFileContent = ok ? content : $"Ошибка: {error}";
    }

    // — Копирование / сохранение чата —

    private async Task CopyChatAsync(AgentSession session)
    {
        Ui(session.Agent.Id.Value).MenuOpen = false;
        await Copy(ChatExport.BuildChatText(session.ConversationSnapshot()));
        Ui(session.Agent.Id.Value).StatusText = "Чат скопирован в буфер обмена";
    }

    private async Task SaveChatAsync(AgentSession session)
    {
        var ui = Ui(session.Agent.Id.Value);
        ui.MenuOpen = false;
        var rawName = $"chat_{session.Agent.Name}_{DateTime.Now:yyyy-MM-dd_HH-mm}.md";
        var name = string.Join("_", rawName.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));
        try
        {
            await JS.InvokeVoidAsync("downloadFile", name,
                ChatExport.BuildChatText(session.ConversationSnapshot()));
            ui.StatusText = $"Чат сохранён: {name}";
        }
        catch (Exception ex)
        {
            ui.StatusText = $"Не удалось сохранить чат: {ex.Message}";
        }
    }

    private Task Copy(string text) =>
        JS.InvokeVoidAsync("copyToClipboard", text).AsTask();

    // — Компакция контекста —

    private bool CanCompact(AgentSession session) =>
        Supervisor.CompactionEnabled
        && !session.Running
        && !session.Compacting;

    private string CompactTitle(AgentSession session) => !Supervisor.CompactionEnabled
        ? "Компакция не настроена (нет хранилища/опций)"
        : session.Running
            ? "Агент занят: компакция возможна в простое (иначе — автоматически после хода)"
            : "Сжать историю разговора в слои памяти: сводка старых сегментов + ротация L1/L2/L3. Перед компакцией делается бэкап истории.";

    private async Task CompactNowAsync(AgentSession session)
    {
        var ui = Ui(session.Agent.Id.Value);
        ui.MenuOpen = false;
        var (_, message) = await Supervisor.CompactNowAsync(session.Agent.Id);
        ui.StatusText = message;
        if (ui.MemoryOpen)
        {
            ui.Layers = Store.LoadLayers(session.Agent.Id.Value);
        }

        StateHasChanged();
    }

    private string CompactAllTitle(AgentSession session) => !Supervisor.CompactionEnabled
        ? "Компакция не настроена (нет хранилища/опций)"
        : session.Running
            ? "Агент занят: компакция возможна в простое (иначе — автоматически после хода)"
            : "Суммаризовать ВЕСЬ контекст: вся история после system уходит в слои памяти (L1/L2/L3), в чате остаётся только system-промпт. Перед компакцией делается бэкап истории.";

    private async Task CompactAllNowAsync(AgentSession session)
    {
        var ui = Ui(session.Agent.Id.Value);
        ui.MenuOpen = false;
        var (_, message) = await Supervisor.CompactAllNowAsync(session.Agent.Id);
        ui.StatusText = message;
        if (ui.MemoryOpen)
        {
            ui.Layers = Store.LoadLayers(session.Agent.Id.Value);
        }

        StateHasChanged();
    }

    // — Бейдж пункта меню «TODO-план» —

    private string TodoBadge(AgentSession session)
    {
        var todo = Todos.Get(session.Agent.Id);
        return todo is { Items.Count: > 0 } ? $" {todo.DoneCount}/{todo.Items.Count}" : "";
    }

    // — Ход агента: продолжение, усилие размышления, маршрут ответа —

    private bool CanContinue(AgentSession session) =>
        session.Agent.State != AgentState.Running
        && session.ConversationSnapshot() is { Count: > 0 } conv
        && conv[^1].Role != ChatRole.System;

    private async Task ContinueAsync(AgentSession session)
    {
        var id = session.Agent.Id;

        // Агент мог быть убит между рендером и кликом.
        if (Supervisor.FindSession(id) is null)
        {
            return;
        }

        try
        {
            await Supervisor.ContinueTurnAsync(id);
        }
        catch (InvalidOperationException)
        {
            // Убит между проверкой и вызовом — тихо (состояние покажет бейдж).
        }
    }

    private void OnEffortChanged(AgentSession session, ChangeEventArgs e)
    {
        var value = e.Value?.ToString();
        Supervisor.SetReasoningEffort(
            session.Agent.Id, string.IsNullOrEmpty(value) ? null : value);
    }

    private void OnFinalAnswerToUserChanged(AgentSession session, ChangeEventArgs e) =>
        Supervisor.SetFinalAnswerToUser(session.Agent.Id, e.Value?.ToString() == "user");

    // — Приоритеты серверов чата (SERVER_PREFERENCE) + вкл/выкл серверов (SERVER_TOGGLE) —

}
