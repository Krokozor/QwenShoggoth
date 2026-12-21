namespace Shoggoth.Host;

/// <summary>
/// Единый реестр ключей localStorage «Пространства» (Фаза 0
/// WORKSPACE_DECOMPOSE). До этого ключи жили в трёх местах: методы
/// DraftKey/ChatLockKey в Workspace.razor, AgentChat.razor и
/// Agents.razor, константы в workspace.js и зеркало UI_PREFS_KEY.
/// Переименование в одном месте молча ломало другую сторону (JS читает
/// замок и драфты, C# пишет). Теперь C#-сторона берёт ключи только
/// отсюда; JS-сторона — из workspace.js, а значения зафиксированы
/// тестами WorkspaceStorageKeysTests.
///
/// Ключи, которыми владеет JS (пишет workspace.js, C# трогает только
/// через window.workspace.*), продублированы здесь как документация —
/// чтобы контракт был виден в одном файле, а не размазан по grep.
/// </summary>
public static class WorkspaceStorageKeys
{
    // ── Общий C# ↔ JS: замок скролла чата ноды (общий с AgentChat) ───────
    public static string ChatLock(string agentId) => "shoggoth.chat.lock." + agentId;

    // ── Общий C# ↔ JS: черновик композера ноды/чата ──────────────────────
    public static string Draft(string agentId) => "shoggoth.chat.draft." + agentId;

    // ── Только C#: режим виджета «Канбан» в рельсе (compact/detailed) ────
    public const string KanbanMode = "shoggoth.rail.kanban-mode-v1";

    // ── Только JS (workspace.js): раскладка нод и снапшот для «Отменить» ──
    public const string Layout = "shoggoth.workspace-layout-v1";
    public const string LayoutPrev = "shoggoth.workspace-layout-prev-v1";

    // ── Только JS (workspace.js): пресеты и режимы канвы ──────────────────
    public const string EdgeStyle = "shoggoth.workspace-edge-style-v1";
    public const string SpawnStyle = "shoggoth.workspace-spawn-v1";
    public const string AnimEnabled = "shoggoth.workspace-anim-v1";
    public const string SquirmEco = "shoggoth.workspace-squirm-eco-v1";
    public const string Background = "shoggoth.workspace-bg-v1";
    public const string NodeSep = "shoggoth.workspace-sep-v1";

    // ── Только JS (workspace.js): зеркало UiPrefs.StorageKey ──────────────
    public const string UiPrefsMirror = "shoggoth.ui-prefs-v1";
}
