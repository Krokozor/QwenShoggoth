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
    // PROJECTS (волна 2, PROJECTS.md): агенты и планы — из контейнера активного проекта.
    private ProjectContainer Proj => Projects.Active
        ?? throw new InvalidOperationException("Проект не выбран");

    private AgentSupervisor Supervisor => Proj.Supervisor;

    private TodoService Todos => Proj.Todos;

    private AgentFileService Files => Proj.Files;

    private IAgentStore Store => Proj.Agents;
    private const string PinStorageKey = "shoggoth.pinned-agents";

    private bool showSpawnForm;
    private string spawnProfile = "";
    private string spawnName = "";
    private int spawnSlotPriority;

    private readonly HashSet<string> pinned = [];
    private readonly HashSet<string> collapsed = [];
    private string? focused;

    /// <summary>UI-состояние карточки агента (меню, панели, статус) — по id.</summary>
    private sealed class AgentUi
    {
        public bool MenuOpen;
        public bool ServerMenuOpen;
        public bool TodoOpen;
        public bool FilesOpen;
        public bool ProcessesOpen;
        public bool EventsOpen;
        public bool MemoryOpen;
        public string StatusText = "";
        public int Uploads; // #101: идущие загрузки вложений — >0 блокирует отправку
        public AgentLayers? Layers;
        public IReadOnlyList<string> FileList = [];
        public string? FilesRoot;
        public string? OpenFileContent;
    }

    private readonly Dictionary<string, AgentUi> _uis = [];


    /// <summary>
    /// MULTIMODAL волна 5: Ctrl+V — page-level paste-обработчик (chatPaste.
    /// attachPage в scroll.js). Textarea композеров помечены data-paste-agent,
    /// JS грузит файл на сервер и маршрутизирует метаданные нужному агенту
    /// через OnUploadedFileForAgent.
    /// </summary>
    private DotNetObjectReference<Agents>? _selfRef;


    protected override void OnInitialized()
    {
        spawnProfile = Supervisor.ProfileIds.FirstOrDefault() ?? "";
        Hub.Changed += OnChanged;
        Slots.EnabledChanged += OnChanged;
        Hub.StreamChanged += OnStreamChanged;
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        // MULTIMODAL волна 5: Ctrl+V в композеры карточек — привязка один раз
        // (page-level ref живёт вместе с компонентом; перерисовка списка его
        // не сбрасывает, в отличие от per-element ссылок).
        _selfRef ??= DotNetObjectReference.Create(this);
        try
        {
            await JS.InvokeVoidAsync("chatPaste.attachPage", _selfRef);
        }
        catch
        {
            // JS недоступен — Ctrl+V не сработает, страница жива.
        }

        try
        {
            var stored = await JS.InvokeAsync<string[]>("getStoredSet", PinStorageKey);
            foreach (var id in stored)
            {
                pinned.Add(id);
            }
        }
        catch
        {
            // localStorage недоступен — пины не критичны
        }
    }

}
