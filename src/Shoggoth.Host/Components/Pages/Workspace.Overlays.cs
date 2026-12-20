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
    private void OpenBrowserOverlay(string? agentId)
    {
        if (agentId is null)
        {
            return;
        }

        _browserOverlayAgentId = agentId;
        _browserOverlayAgentName = Supervisor.Sessions
            .FirstOrDefault(s => s.Agent.Id.Value == agentId)?.Agent.Name ?? agentId;
    }

    private void CloseBrowserOverlay() => _browserOverlayAgentId = null;

    // — Оверлей консоли фонового процесса (летающая нода 🖥) —

    /// <summary>Открыть консоль процесса: «Открыть» на летающей ноде.</summary>
    private void OpenConsole(WorkspaceNodeModel node)
    {
        if (node.ParentId is null)
        {
            return;
        }

        var agentName = Supervisor.Sessions
            .FirstOrDefault(s => s.Agent.Id.Value == node.ParentId)?.Agent.Name
            ?? node.ParentId;
        _console = new ConsoleTarget(
            node.ParentId, agentName, node.Command, node.Pid, node.LogPath);
    }

    private void CloseConsole() => _console = null;

    /// <summary>
    /// Убить процесс из оверлея. Живость подхватит вотчер (≤2 с) → wake агента
    /// → Hub.Changed → Rebuild, и летающая нода исчезнет. Оверлей закрываем
    /// сразу: смотреть на умирающий лог смысла нет.
    /// </summary>
    private void KillConsoleProcess()
    {
        if (_console is null)
        {
            return;
        }

        Detached.Kill(new AgentId(_console.AgentId), _console.Pid);
        _console = null;
        Rebuild();
        StateHasChanged();
    }

    /// <summary>
    /// Хвост лога для летающей ноды (последние <paramref name="lines"/> строк).
    /// ReadDataFile уже отдаёт хвост больших файлов и читает с FileShare.ReadWrite
    /// (лог пишет живой процесс) — безопасно тикать.
    /// </summary>
    private string ReadProcessTail(string? agentId, string logPath, int lines = 8)
    {
        if (agentId is null || string.IsNullOrEmpty(logPath))
        {
            return "";
        }

        var (ok, content, _) = Files.ReadDataFile(new AgentId(agentId), logPath);
        if (!ok || string.IsNullOrEmpty(content))
        {
            return "";
        }

        return string.Join("\n", content.Split('\n').TakeLast(lines));
    }

    /// <summary>Полный лог для оверлея консоли (ReadDataFile тримит большие файлы).</summary>
    private string ReadProcessLog(string? agentId, string logPath)
    {
        if (agentId is null || string.IsNullOrEmpty(logPath))
        {
            return "";
        }

        var (ok, content, _) = Files.ReadDataFile(new AgentId(agentId), logPath);
        return ok ? content : "";
    }

    /// <summary>
    /// Issue #46: закрыть вкладку браузера агента из интерфейса (✕ на ноде 🌐).
    /// Нода исчезнет после Rebuild — HasPage станет false; оверлей этого агента
    /// закрываем сразу, иначе он останется смотреть на мёртвую вкладку.
    /// </summary>
    private async Task CloseBrowserTab(string? agentId)
    {
        if (agentId is null || _browserHub is null)
        {
            return;
        }

        if (_browserOverlayAgentId == agentId)
        {
            CloseBrowserOverlay();
        }

        await _browserHub.ClosePageAsync(new AgentId(agentId));
        Rebuild();
        StateHasChanged();
    }

    /// <summary>
    /// «Убить агента» из меню ноды (паритет с кнопкой «убить» на /agents):
    /// ход останавливается, сессия удаляется — нода исчезает с канвы по
    /// SessionsChanged. Ветки и работа в git сохраняются.
    /// Залоченная нода (TEAM_SETUP) — только через подтверждение.
    /// </summary>
    private async Task KillAgentAsync(WorkspaceNodeModel node)
    {
        Ui(node.Id).MenuOpen = false;

        if (node.Session?.Agent.Locked == true)
        {
            _confirmKillId = node.Id;
            _confirmKillName = node.Name;
            return;
        }

        await Supervisor.Kill(new AgentId(node.Id));
    }

    /// <summary>Id залоченной ноды, ждущей подтверждения убийства (null — нет).</summary>
    private string? _confirmKillId;

    /// <summary>Имя ноды для модалки подтверждения.</summary>
    private string _confirmKillName = "";

    private async Task ConfirmKillLocked()
    {
        if (_confirmKillId is not { } id)
        {
            return;
        }

        _confirmKillId = null;
        await Supervisor.Kill(new AgentId(id));
    }

    // — Фоновые процессы ноды (TOOL_VISIBILITY волна 4) —

    private void OnProcessLog((WorkspaceNodeModel Node, DetachedProcessRecord Record) args) => OpenProcessLog(args.Node, args.Record);

    /// <summary>Лог процесса — в общем ридере (хвост файла через ReadDataFile).</summary>
    private void OpenProcessLog(WorkspaceNodeModel node, DetachedProcessRecord record)
    {
        var (ok, content, error) = Files.ReadDataFile(record.AgentId, record.LogPath);
        reader = new ReaderOverlay.ReaderView(
            node.Name,
            $"pid {record.Pid}: {ChatExport.Truncate(record.Command, 60)}",
            ok ? content : $"Ошибка: {error}");
    }

    private Task Copy(string text) =>
        JS.InvokeVoidAsync("copyToClipboard", text).AsTask();

    // — Хирургия истории (правка / откат / реролл) —

    private void OpenReader(PinnedFile pin, string ownerName)
    {
        string content;
        string? error;

        if (Path.IsPathRooted(pin.Path))
        {
            // Проектный пин с диска: читаем напрямую (лимиты/бинарники —
            // в DiskFileBrowser, тот же контракт, что у пикера).
            var (ok, text, err) = Disk.ReadTextFile(pin.Path);
            content = text;
            error = ok ? null : err;
        }
        else if (pin.AgentId is not { } agentId)
        {
            content = "";
            error = "У пина нет агента-владельца";
        }
        else
        {
            // Агентный пин: песочница — рабочая директория агента.
            var (ok, text, err) = Files.Read(new AgentId(agentId), pin.Path);
            content = text;
            error = ok ? null : err;
        }

        reader = new ReaderOverlay.ReaderView(
            ownerName,
            pin.Path,
            error is null ? content : $"Ошибка: {error}");
    }

    private void CloseReader() => reader = null;

    // — Редактирование закреплённых файлов человеком (WORKSPACE_V2, вопрос 2):
    //   пин/анпин из UI наравне с тулзами директора; actor — "human" —
    //   пикер с диска (PinFileModal): абсолютный путь, пин без агента —
    //   проектная документация (уходит первым сообщением всем агентам).

    private bool _pinModalOpen;

    private void PinFromModal(string path)
    {
        Pinned.Pin(null, path, "human");
        StateHasChanged();
    }

    private void UnpinFile(PinnedFile pin)
    {
        Pinned.Unpin(pin.AgentId, pin.Path);
        StateHasChanged();
    }

    // — TEAM_SETUP волна 2: настройки ноды (ручное редактирование) —

    /// <summary>Id ноды с открытой модалкой настроек (null — закрыта).</summary>
    private string? _settingsAgentId;

    private WorkspaceNodeModel? SettingsNode => _settingsAgentId is null
        ? null
        : Nodes.FirstOrDefault(n => n.Id == _settingsAgentId);

    private void OpenNodeSettings(WorkspaceNodeModel node)
    {
        Ui(node.Id).MenuOpen = false;
        _settingsAgentId = node.Id;
    }

    private void CloseNodeSettings() => _settingsAgentId = null;

    // — Быстрый виджет приоритетов (хедер ноды): каждое изменение применяется
    // сразу через AgentSupervisor (персист + SessionsChanged), панель остаётся
    // открытой. Непустой список ноды побеждает, пустой («авто» на уровне
    // ноды) наследует профиль, затем глобал. —

}

