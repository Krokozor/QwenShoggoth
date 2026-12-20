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
    /// Саммари виджета «📋 Канбан» (KANBAN_VISIBILITY волна 2): число карточек,
    /// требующих внимания (Ревью + Заблокировано), иначе «чисто». Живёт на
    /// Hub.Changed (страница рендерится на события доски/агентов).
    /// </summary>
    private string KanbanWidgetSummary()
    {
        var cards = Board.List();
        var attention = cards.Count(c =>
            c.Status is TaskStatus.Review or TaskStatus.Blocked);
        return attention > 0 ? $"⚠ {attention} ждут внимания" : "чисто";
    }

    /// <summary>
    /// Переключение режима виджета «📋 Канбан» (компакт/детально): персист в
    /// localStorage этого браузера (тот же паттерн, что у UiPrefs — личная
    /// настройка наблюдения). Битое значение → дефолт compact.
    /// </summary>
    private async Task OnKanbanModeChanged(ChangeEventArgs e)
    {
        _kanbanWidgetMode = e.Value?.ToString() == "detailed" ? "detailed" : "compact";
        try
        {
            await JS.InvokeVoidAsync("setItem", WorkspaceStorageKeys.KanbanMode, _kanbanWidgetMode);
        }
        catch
        {
            // localStorage недоступен — режим живёт до перезагрузки.
        }
    }

    /// <summary>
    /// Саммари виджета «Система»: занято/ёмкость слотов + очередь + деградация.
    /// Живёт на Hub.Changed (страница рендерится на события агентов).
    /// </summary>
    private string RailSlotSummary()
    {
        var endpoints = Slots.MonitoredEndpoints;
        if (endpoints.Count == 0)
        {
            return "нет серверов";
        }

        var active = 0;
        var capacity = 0;
        var leases = 0;
        var waiting = 0;
        var down = 0;
        foreach (var endpoint in endpoints)
        {
            var gate = Slots.GetGate(endpoint.Id);
            if (endpoint.ExactRouting) leases += gate?.Active ?? 0;
            else
            {
                active += gate?.Active ?? 0;
                capacity += gate?.Capacity ?? endpoint.MaxParallel;
            }
            waiting += Slots.WaitingFor(endpoint.Id);
            if (Slots.GetState(endpoint.Id) != EndpointState.Up)
            {
                down++;
            }
        }

        var text = $"{active}/{capacity}";
        if (endpoints.Any(e => e.ExactRouting))
        {
            var free = Slots.GatewayAvailability() is { } devices ? $"{devices.Free}/{devices.Total}" : "—";
            text = (capacity > 0 ? $"{text} · " : "") + $"своб. {free} · аренд {leases}";
        }
        if (waiting > 0)
        {
            text += $" +{waiting}";
        }

        return down > 0 ? $"⚠ {text}" : text;
    }

}

