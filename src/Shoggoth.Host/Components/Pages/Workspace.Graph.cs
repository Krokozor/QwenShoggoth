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
using Shoggoth.Core.Browser;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Compaction;
using Shoggoth.Core.Events;
using Shoggoth.Core.IO;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Mcp;
using Shoggoth.Core.Projects;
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

namespace Shoggoth.Host.Components.Pages;

public partial class Workspace
{
    private void Rebuild()
    {
        var nodes = new List<WorkspaceNodeModel>();

        // CHAT_STYLE_EDGES (волна 4): рёбра-потоки — кто писал в каждую ноду.
        // Формат "fromId:epochMs,...": свежесть («пульс») считает workspace.js
        // по своим часам, атрибут не протухает между перерисовками .NET.
        var links = Supervisor.Links.List();

        // TEAM_SETUP: директор — единственный легитимный корень от системы;
        // остальные корни (SpawnedBy=null) — созданы вручную («важные» ноды).
        var directorIdValue = Supervisor.DirectorId?.Value;

        foreach (var session in Supervisor.Sessions)
        {
            var agent = session.Agent;
            var model = new WorkspaceNodeModel
            {
                Id = agent.Id.Value,
                ParentId = agent.SpawnedBy?.Value,
                Name = agent.Name,
                Kind = WorkspaceNodeKind.Agent,
                State = agent.State.ToString(),
                Session = session,
                LiveTail = Hub.GetStream(agent.Id),
                CurrentTool = Hub.GetCurrentTool(agent.Id),
                IsHumanCreated = agent.SpawnedBy is null && agent.Id.Value != directorIdValue,
                Locked = agent.Locked,
                FlowIn = WorkspaceFlow.FlowInFor(links, agent.Id.Value),
            };

            var conversation = session.ConversationSnapshot();
            // Хвост = MaxMessages + то, что юзер подгрузил кнопкой «показать
            // старше» (LoadedOlder). Старое НЕ рендерится по умолчанию — DOM
            // лога пропорционален числу сообщений, а это главный усилитель
            // тормозов (см. MaxMessages в Workspace.razor.cs).
            var extra = _uis.TryGetValue(agent.Id.Value, out var uiState) ? uiState.LoadedOlder : 0;
            var cap = MaxMessages + extra;
            if (conversation.Count > cap)
            {
                model.Truncated = true;
                model.Messages = conversation.TakeLast(cap).ToList();
            }
            else
            {
                model.Messages = conversation.ToList();
            }

            nodes.Add(model);
        }

        // BROWSER.md §7.1: нода 🌐 — рядом с агентом, только когда вкладка
        // заспавнена (ленивый спавн). Рёбра агент→браузер рисует workspace.js
        // по data-parent. FlowIn — потоки браузерных тулзов (AgentSupervisor
        // пишет agent→browser на вызов и browser→agent на ответ): щупальце
        // дёргается кометой в обе стороны. Превью и редкий ре-рендер — внутри
        // BrowserNode.
        if (_browserHub is not null)
        {
            foreach (var session in Supervisor.Sessions)
            {
                if (_browserHub.HasPage(session.Agent.Id))
                {
                    var browserNodeId = BrowserNodeIds.For(session.Agent.Id.Value);
                    nodes.Add(new WorkspaceNodeModel
                    {
                        Id = browserNodeId,
                        ParentId = session.Agent.Id.Value,
                        Name = "Браузер",
                        Kind = WorkspaceNodeKind.Browser,
                        FlowIn = WorkspaceFlow.FlowInFor(links, browserNodeId),
                    });
                }
            }
        }

        // Летающие ноды фоновых процессов (shell detach / PTY): «чем агент
        // занят» на канвасе — по аналогии с нодой 🌐. Одна нода на ЖИВОЙ
        // процесс (Detached.List — только живые); процесс вышел — нода
        // исчезнет при следующем Rebuild (выход подхватит вотчер → wake →
        // Hub.Changed). Мёртвые агенты сюда не попадают: их сироты живут на
        // /processes.
        foreach (var session in Supervisor.Sessions)
        {
            foreach (var proc in Detached.List(session.Agent.Id))
            {
                var procNodeId = $"proc-{session.Agent.Id.Value}-{proc.Pid}";
                nodes.Add(new WorkspaceNodeModel
                {
                    Id = procNodeId,
                    ParentId = session.Agent.Id.Value,
                    Name = proc.Command,
                    Kind = WorkspaceNodeKind.Process,
                    Pid = proc.Pid,
                    Command = proc.Command,
                    LogPath = proc.LogPath,
                    // Ребро-поток «агент запустил эту консоль» (WORKSPACE_AESTHETICS):
                    // связь пишется в OnSpawn (Program.cs), здесь становится
                    // data-flow-in ноды → пульс при свежем спавне процесса.
                    FlowIn = WorkspaceFlow.FlowInFor(links, procNodeId),
                });
            }
        }

        // Нода TODO-плана (T-5, «тентакль с записной книжкой»): отдельная
        // сущность на канвасе рядом с агентом. Показ: у агента есть план
        // ИЛИ юзер открыл ноду вручную (ToggleTodoNode → TodoForced).
        // Закрытие («×» в шапке ноды): HiddenTodoNodes — юзер спрятал ноду;
        // кнопка «☑ TODO» в шапке агента скрывает/показывает (переоткрытие).
        // Ребро агент→todo рисует workspace.js по data-parent; flow-in
        // (агент→todo при todo_write) даёт пульс-вспышку при изменении плана.
        foreach (var session in Supervisor.Sessions)
        {
            var hasTodo = Todos.Get(session.Agent.Id) is { Items.Count: > 0 };
            var forced = _todoNodesOpendown.Contains(session.Agent.Id.Value);
            var hidden = _todoNodesHidden.Contains(session.Agent.Id.Value);
            if ((hasTodo || forced) && !hidden)
            {
                var todoNodeId = $"todo-{session.Agent.Id.Value}";
                nodes.Add(new WorkspaceNodeModel
                {
                    Id = todoNodeId,
                    ParentId = session.Agent.Id.Value,
                    Name = "TODO-план",
                    Kind = WorkspaceNodeKind.Todo,
                    TodoForced = forced,
                    FlowIn = WorkspaceFlow.FlowInFor(links, todoNodeId),
                });
            }
        }

        // Нода закреплённых файлов — привязана к директору (или корню).
        var directorId = Supervisor.DirectorId?.Value
            ?? nodes.FirstOrDefault()?.Id;
        if (Pinned.List().Count > 0 || directorId is not null)
        {
            nodes.Add(new WorkspaceNodeModel
            {
                Id = "__files",
                ParentId = directorId,
                Name = "Закреплённые файлы",
                Kind = WorkspaceNodeKind.Files,
            });
        }

        // KANBAN_VISIBILITY волна 3: нода-доска «аквариум» — канбан как
        // плавающие горошины. Проектный синглтон, креплён к директору (как
        // 📌 файлы). По умолчанию видима ПОСТОЯННО (решение владельца
        // 2026-12-19); событийная видимость с linger и конфиг «директор —
        // постоянно / остальные — временно» — возможное развитие, не дефолт.
        if (directorId is not null)
        {
            nodes.Add(new WorkspaceNodeModel
            {
                Id = "__board",
                ParentId = directorId,
                Name = "Канбан",
                Kind = WorkspaceNodeKind.Board,
            });
        }

        Layout(nodes);
        Nodes = nodes;
    }

    /// <summary>Аккуратное дерево: листья получают слоты, родители центрируются над детьми.
    /// Сама раскладка — чистая WorkspaceLayout (Фаза 0 WORKSPACE_DECOMPOSE);
    /// здесь только проекция WorkspaceNodeModel ↔ WorkspaceLayout.Node.</summary>
    private static void Layout(List<WorkspaceNodeModel> nodes)
    {
        var projected = nodes
            .Select(n => new WorkspaceLayout.Node(n.Id, n.ParentId) { AutoX = n.AutoX, AutoY = n.AutoY })
            .ToList();
        WorkspaceLayout.Assign(projected);
        for (var i = 0; i < nodes.Count; i++)
        {
            nodes[i].AutoX = projected[i].AutoX;
            nodes[i].AutoY = projected[i].AutoY;
        }
    }

    // — Меню ноды «⋮» и панели (паритет с меню «Чат» на странице агента) —

    private WorkspaceNodeUi Ui(string agentId)
    {
        if (!_uis.TryGetValue(agentId, out var ui))
        {
            _uis[agentId] = ui = new WorkspaceNodeUi();
        }

        return ui;
    }

    private void TogglePriorities(string agentId)
    {
        var ui = Ui(agentId);
        ui.PrioritiesOpen = !ui.PrioritiesOpen;
        if (ui.PrioritiesOpen)
        {
            ui.MenuOpen = false;
            // Одна открытая панель: остальные закрываем, иначе панели
            // разных нод перекрываются.
            foreach (var (id, other) in _uis)
            {
                if (!string.Equals(id, agentId, StringComparison.Ordinal))
                {
                    other.PrioritiesOpen = false;
                }
            }
        }
    }

    /// <summary>
    /// T-5: открыть/закрыть ноду TODO-плана агента на канвасе. Кнопка «☑ TODO»
    /// в шапке агента управляет флагом принудительного открытия (TodoForced):
    /// нода рисуется, если у агента ЕСТЬ план ИЛИ она открыта вручную. Если юзер
    /// скрыл ноду («×» в шапке ноды) — кнопка переоткрывает её. Без плана
    /// кнопка работает как тумблер (открыть/закрыть); при наличии плана нода
    /// видна, пока её не скрыли «×» (план сам по себе держит ноду открытой).
    /// </summary>
    private void ToggleTodoNode(string agentId)
    {
        if (_todoNodesHidden.Contains(agentId))
        {
            // Скрыта кнопкой «×» — переоткрываем.
            _todoNodesHidden.Remove(agentId);
            _todoNodesOpendown.Add(agentId);
        }
        else if (_todoNodesOpendown.Contains(agentId))
        {
            _todoNodesOpendown.Remove(agentId);
        }
        else
        {
            _todoNodesOpendown.Add(agentId);
        }

        Rebuild();
        StateHasChanged();
    }

    /// <summary>Т-5: скрыть ноду TODO («×» в шапке ноды). Открывается заново
    /// кнопкой «☑ TODO» в шапке агента.</summary>
    private void HideTodoNode(string agentId)
    {
        _todoNodesHidden.Add(agentId);
        _todoNodesOpendown.Remove(agentId);
        Rebuild();
        StateHasChanged();
    }

}
