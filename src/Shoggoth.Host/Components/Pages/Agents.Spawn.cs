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
    private void ToggleSpawnForm() => showSpawnForm = !showSpawnForm;

    private void SpawnAgent()
    {
        if (string.IsNullOrWhiteSpace(spawnProfile))
        {
            return;
        }

        var name = string.IsNullOrWhiteSpace(spawnName) ? spawnProfile : spawnName;
        Supervisor.Spawn(spawnProfile, name, slotPriority: spawnSlotPriority);
        showSpawnForm = false;
        spawnName = "";
        spawnSlotPriority = 0;
    }

    /// <summary>
    /// «Убить» из карточки агента. Залоченная нода (TEAM_SETUP) — только
    /// через подтверждение (решение #5): лок защищает от директора, но
    /// случайный клик человека тоже стоит отсечь.
    /// </summary>
    private async Task KillAsync(AgentId id)
    {
        CloseAllMenus();
        var session = Supervisor.FindSession(id);
        if (session?.Agent.Locked == true)
        {
            _confirmKillId = id;
            _confirmKillName = session.Agent.Name;
            return;
        }

        await Supervisor.Kill(id);
    }

    /// <summary>Id залоченного агента, ждущего подтверждения (null — нет).</summary>
    private AgentId? _confirmKillId;

    /// <summary>Имя агента для модалки подтверждения.</summary>
    private string _confirmKillName = "";

    private async Task ConfirmKillLocked()
    {
        if (_confirmKillId is not { } id)
        {
            return;
        }

        _confirmKillId = null;
        await Supervisor.Kill(id);
    }

    /// <summary>Копирование id агента в буфер обмена (клик по id в шапке карточки).</summary>
    private async Task CopyAgentIdAsync(string agentId)
    {
        try
        {
            await JS.InvokeVoidAsync("copyToClipboard", agentId);
            Ui(agentId).StatusText = "id агента скопирован в буфер обмена";
        }
        catch
        {
            Ui(agentId).StatusText = "Буфер обмена недоступен";
        }
    }

    /// <summary>
    /// Заполненность контекста для мини-бара на карточке: оценка текущего
    /// разговора (chars/4 — та же метрика, что у компакции) против окна
    /// сервера (ContextLimit последнего сервера чата). Null — окно неизвестно
    /// (сервер не разрешён / лимит не задан): бар скрываем, числа остаются.
    /// </summary>
    private TokenMeterView? TokenMeter(AgentSession session)
    {
        if (session.LastServerId is not { } serverId)
        {
            return null;
        }

        var endpoint = Slots.Endpoints.FirstOrDefault(e => e.Id == serverId);
        if (endpoint is null)
        {
            return null;
        }

        var profile = Slots.ModelProfiles.Find(endpoint);
        var limit = profile?.ContextFor(endpoint) ?? endpoint.ContextLimit;
        if (limit <= 0)
        {
            return null;
        }

        var used = ContextCompactor.EstimateTokens(session.ConversationSnapshot());
        var percent = (int)Math.Clamp(used * 100L / limit, 0, 100);
        return new TokenMeterView(percent, used, limit,
            percent >= 90 ? "crit" : percent >= 70 ? "warn" : "",
            $"Контекст ≈ {used:N0} из {limit:N0} токенов (окно сервера {serverId})");
    }

    private sealed record TokenMeterView(int Percent, int UsedTokens, int LimitTokens, string Class, string Title);

    private static string Truncate(string text, int max) =>
        string.IsNullOrEmpty(text) ? "" : text.Length <= max ? text : text[..max] + "…";

    public void Dispose()
    {
        Hub.Changed -= OnChanged;
        Slots.EnabledChanged -= OnChanged;
        Hub.StreamChanged -= OnStreamChanged;
        _selfRef?.Dispose();
    }
}
