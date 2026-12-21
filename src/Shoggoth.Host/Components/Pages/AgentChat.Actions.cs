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
using System.Text;

namespace Shoggoth.Host.Components.Pages;

public partial class AgentChat
{
    private void ToggleFilesPanel()
    {
        filesOpen = !filesOpen;
        chatMenuOpen = false;
    }

    private void ToggleTurnsPanel()
    {
        turnsOpen = !turnsOpen;
        chatMenuOpen = false;
    }

    private void ToggleEventsPanel()
    {
        eventsOpen = !eventsOpen;
        chatMenuOpen = false;
    }

    /// <summary>
    /// «Убить агента» из меню «Чат» (паритет с /agents и /workspace): сессия
    /// удаляется — страница покажет «Агент не найден» со ссылкой на список.
    /// Залоченная нода (TEAM_SETUP) — только через подтверждение (решение #5).
    /// </summary>
    private async Task KillAgent()
    {
        if (session is null)
        {
            return;
        }

        chatMenuOpen = false;

        if (session.Agent.Locked)
        {
            _confirmKill = true;
            return;
        }

        await Supervisor.Kill(session.Agent.Id);
    }

    /// <summary>Показана ли модалка подтверждения убийства залоченной ноды.</summary>
    private bool _confirmKill;

    private void CancelConfirmKill() => _confirmKill = false;

    private async Task ConfirmKillLocked()
    {
        _confirmKill = false;
        if (session is not null)
        {
            await Supervisor.Kill(session.Agent.Id);
        }
    }

    private void ToggleMemoryPanel()
    {
        memoryOpen = !memoryOpen;
        chatMenuOpen = false;
        if (memoryOpen)
        {
            ReloadLayers();
        }
    }

    private void ReloadLayers()
    {
        if (session is not null)
        {
            layers = Store.LoadLayers(session.Agent.Id.Value);
        }
    }

    /// <summary>
    /// «Сжать контекст» доступна, когда компакция настроена и агент не идёт
    /// ходом (в ходе разговор мутирует циклом — компакция по снимку его затрёт).
    /// </summary>
    private bool CanCompact => session is { } s
        && Supervisor.CompactionEnabled
        && !s.Running
        && !s.Compacting;

    private string CompactTitle => !Supervisor.CompactionEnabled
        ? "Компакция не настроена (нет хранилища/опций)"
        : session is { Running: true }
            ? "Агент занят: компакция возможна в простое (иначе — автоматически после хода)"
            : "Сжать историю разговора в слои памяти: сводка старых сегментов + ротация L1/L2/L3. Перед компакцией делается бэкап истории.";

    private async Task CompactNow()
    {
        if (session is null)
        {
            return;
        }

        chatMenuOpen = false;
        var (ok, message) = await Supervisor.CompactNowAsync(session.Agent.Id);
        statusText = message;
        ReloadLayers();
        StateHasChanged();
    }

    /// <summary>
    /// «Сжать весь контекст» (QP-паттерн): вся история после system уходит
    /// в слои памяти, в чате остаётся только system-промпт.
    /// </summary>
    private string CompactAllTitle => !Supervisor.CompactionEnabled
        ? "Компакция не настроена (нет хранилища/опций)"
        : session is { Running: true }
            ? "Агент занят: компакция возможна в простое (иначе — автоматически после хода)"
            : "Суммаризовать ВЕСЬ контекст: вся история после system уходит в слои памяти (L1/L2/L3), в чате остаётся только system-промпт. Перед компакцией делается бэкап истории.";

    private async Task CompactAllNow()
    {
        if (session is null)
        {
            return;
        }

        chatMenuOpen = false;
        var (_, message) = await Supervisor.CompactAllNowAsync(session.Agent.Id);
        statusText = message;
        ReloadLayers();
        StateHasChanged();
    }

    // — Усилие размышления (QP: комбо у ввода, write-through в state.json) —

    private void OnEffortChanged(ChangeEventArgs e)
    {
        if (session is null)
        {
            return;
        }

        var value = e.Value?.ToString();
        Supervisor.SetReasoningEffort(
            session.Agent.Id, string.IsNullOrEmpty(value) ? null : value);
    }

    private void OnFinalAnswerToUserChanged(ChangeEventArgs e)
    {
        if (session is null)
        {
            return;
        }

        // Тогл «кому уходит конечный ответ» (DIRECTOR_PROTOCOL, волна 2):
        // «Юзер» — на юзер-ходах финальный текст остаётся в чате, иначе —
        // спавнеру. SetFinalAnswerToUser поднимает SessionsChanged → перерисовка.
        Supervisor.SetFinalAnswerToUser(session.Agent.Id, e.Value?.ToString() == "user");
    }

    // — Хирургия истории (QP: правка / откат / реролл) —

}
