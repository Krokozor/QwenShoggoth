using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Compaction;
using Shoggoth.Core.Todo;

namespace Shoggoth.Core.Storage;

/// <summary>
/// Персистентное состояние агента (agents/<id>/state.json, DESIGN.md §8.2).
/// </summary>
public sealed class AgentStateRecord
{
    public required string Id { get; set; }

    public string Name { get; set; } = "";

    public string ProfileId { get; set; } = "";

    public bool Persistent { get; set; }

    public string? CurrentTaskId { get; set; }

    /// <summary>
    /// Версия формата state.json (миграции при эволюции схемы).
    /// Текущий формат — 1; чтение более старой версии — default-значения.
    /// </summary>
    public int Version { get; set; } = 1;

    /// <summary>
    /// Приоритеты серверов (SERVER_PREFERENCE): упорядоченный список Id
    /// endpoint'ов (порядок = приоритет). Null — наследовать профиль; пусто —
    /// «авто» на уровне ноды; непусто — whitelist (ждёт, если все легли).
    /// </summary>
    public List<string>? ServerPreference { get; set; }

    /// <summary>
    /// Легаси-пин (старый state.json): одиночный Id сервера. Мигрирует в
    /// <see cref="ServerPreference"/> при чтении; новые записи не пишут.
    /// </summary>
    public string? ServerId { get; set; }

    /// <summary>Эффективный приоритет с миграцией легаси-пина (чтение старого state.json).</summary>
    public List<string>? EffectiveServerPreference =>
        ServerPreference ?? (ServerId is { } legacy ? [legacy] : null);

    /// <summary>
    /// Рабочая директория агента (cwd для shell/git-тулз). Пин директора
    /// (set_workdir) либо worktree задачи. Null — рантайм откатывается к
    /// дефолтной рабочей папке хоста (корень репозитория), чтобы shell не
    /// умирал с «у агента нет рабочей директории». Write-through в state.json.
    /// </summary>
    public string? WorkDir { get; set; }

    /// <summary>True — Git управляет каталогом. Null — старое состояние без признака.</summary>
    public bool? UsesTaskWorktree { get; set; }

    /// <summary>Приоритет на серверные слоты (восстанавливается при рестарте, §5.2).</summary>
    public int SlotPriority { get; set; }

    /// <summary>
    /// Per-сессия оверрайд усилия размышления (QP-паттерн: комбо у ввода).
    /// Null — значение из профиля. Write-through в state.json.
    /// </summary>
    public string? ReasoningEffortOverride { get; set; }

    /// <summary>
    /// Горячий оверрайд параметров семплера (set_agent_sampling): null-поля —
    /// значения профиля. Null — оверрайда нет. Write-through в state.json
    /// (паттерн <see cref="ReasoningEffortOverride"/>), переживает рестарт.
    /// </summary>
    public Agents.AgentSamplingOverride? SamplingOverride { get; set; }

    /// <summary>
    /// Тогл «кому уходит конечный ответ» (DIRECTOR_PROTOCOL, волна 2): true —
    /// на юзер-ходах финальный текст остаётся в чате (юзер — принимающий),
    /// false (default) — уходит спавнеру. Write-through в state.json.
    /// </summary>
    public bool FinalAnswerToUser { get; set; }

    /// <summary>Кто заспавнил агента (id; null — корень иерархии).</summary>
    public string? SpawnedBy { get; set; }

    /// <summary>
    /// Оверрайд системного промпта ноды (TEAM_SETUP): null — промпт из профиля.
    /// Write-through в state.json; при восстановлении подставляется в system-
    /// сообщение вместо <see cref="Agents.AgentProfile.SystemPrompt"/>.
    /// </summary>
    public string? SystemPromptOverride { get; set; }

    /// <summary>
    /// Защита от удаления (TEAM_SETUP): true — тулза kill_agent отклоняет убийство.
    /// Write-through в state.json.
    /// </summary>
    public bool Locked { get; set; }

    /// <summary>
    /// Активные полки инструментов (TOOL_SHELVES): имена групп, тулзы которых
    /// рекламируются агенту. Write-through в state.json (паттерн WorkDir).
    /// При восстановлении неизвестные имена игнорируются (ShelfCatalog.Normalize).
    /// </summary>
    public List<string> ActiveShelves { get; set; } = [];

    /// <summary>
    /// Полки, помеченные на staged-деактивацию (TOOL_SHELVES §3.6): остаются в
    /// ActiveShelves до ближайшей ЕСТЕСТВЕННОЙ смены промпта (компакция/смена
    /// сервера/реставр), тогда снимаются батчем (FlushPendingShelves). Пере-
    /// активация отменяет пометку. Write-through в state.json.
    /// </summary>
    public List<string> PendingShelves { get; set; } = [];

    public AgentState State { get; set; } = AgentState.Idle;

    /// <summary>
    /// Порядок спавна (монотонный счётчик процесса). Персистится, чтобы
    /// переизбрание директора после рестарта было детерминированным
    /// (волна 3, W3-5): иначе у всех восстановленных сессий порядок == 0.
    /// </summary>
    public long SpawnOrder { get; set; }

    /// <summary>Следующий свободный id сообщения (монотонный, §16.16).</summary>
    public int NextMessageId { get; set; } = 1;

    public string? LastReport { get; set; }

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Персистентное хранилище агента (DESIGN.md §8.2): state.json, history.jsonl,
/// inbox.jsonl, layers.json. Единственный писатель — рантайм (§8.1).
/// Битые файлы → default, следующая запись исправляет (§16.16).
/// </summary>
public interface IAgentStore
{
    /// <summary>
    /// Хранилище закрыто (проект удаляется — <c>ProjectRegistry.DeleteAsync</c>
    /// глушит персист до удаления каталогов): записи — no-op или ошибка,
    /// чтобы запоздалый персист восставил удалённый каталог проекта.
    /// </summary>
    bool IsClosed { get; }

    AgentStateRecord? LoadState(string agentId);

    IReadOnlyList<AgentStateRecord> LoadAllStates();

    void SaveState(AgentStateRecord record);

    IReadOnlyList<ChatMessage> LoadHistory(string agentId);

    void SaveHistory(string agentId, IReadOnlyList<ChatMessage> messages);

    /// <summary>
    /// Дописать сообщения в конец истории (fast path, O(новых)). Вызывающий
    /// гарантирует, что сообщения — ПРОДОЛЖЕНИЕ уже сохранённого (сколько
    /// сохранено — знает вызывающий, см. AgentSession.HistoryPersistedCount).
    /// Полный переписывающий <see cref="SaveHistory"/> остаётся для surgery
    /// (правка/откат/реролл) и компакции — редких операций, заменяющих разговор.
    /// </summary>
    void AppendHistory(string agentId, IReadOnlyList<ChatMessage> messages);

    IReadOnlyList<InboxMessage> LoadInbox(string agentId);

    void SaveInbox(string agentId, IReadOnlyList<InboxMessage> messages);

    AgentLayers? LoadLayers(string agentId);

    void SaveLayers(string agentId, AgentLayers layers);

    /// <summary>
    /// TODO-план агента (agents/&lt;id&gt;/todo.json, AGENT_TODO.md). Null — файла
    /// нет (плана нет; пустой план не создаётся). Битый файл → карантин + null
    /// (поведение JsonFileStore).
    /// </summary>
    TodoList? LoadTodo(string agentId);

    /// <summary>
    /// Сохранить TODO-план. Пустой список (0 пунктов) УДАЛЯЕТ файл:
    /// «нет файла — нет списка» (правило QP TodoStore).
    /// </summary>
    void SaveTodo(string agentId, TodoList list);

    /// <summary>Бэкап истории перед компакцией (§16.5: без бэкапа не сжимаем).</summary>
    void BackupHistory(string agentId);

    /// <summary>
    /// Абсолютный путь внутри каталога агента (agents/&lt;id&gt;/&lt;relativePath&gt;):
    /// логи detach-процессов, артефакты. Каталог не создаётся — создатель отвечает.
    /// </summary>
    string ResolveAgentPath(string agentId, string relativePath);

    /// <summary>
    /// Сохранить артефакт вывода тулзы (attachments/&lt;auto&gt;.txt) и вернуть
    /// абсолютный путь. Используется автокаппингом AgentLoop и grep-тулзой.
    /// </summary>
    string SaveAttachment(string agentId, string content);

    /// <summary>
    /// Сохранить загруженное вложение (картинку, MULTIMODAL волна 2) в
    /// agents/&lt;id&gt;/uploads/ и вернуть путь ОТНОСИТЕЛЬНО data-root
    /// (agents/&lt;id&gt;/uploads/&lt;file&gt;) — он идёт в ChatAttachment.Path и
    /// резолвится клиентом (data-root → байты). В отличие от SaveAttachment
    /// (абсолютный путь для тега &lt;attachment&gt;), здесь нужен относительный:
    /// portable history.jsonl + единый resolver.
    /// </summary>
    string SaveUpload(string agentId, string fileName, byte[] content);

    /// <summary>
    /// Путь вложения по data-root-относительному пути (тот, что вернул
    /// SaveUpload) — абсолютный на диске. Нужен стриминговым загрузкам,
    /// которые сохраняют файл вне byte[] (большие вложения из буфера).
    /// </summary>
    string ResolveUploadPath(string agentId, string dataRelativePath);

    /// <summary>
    /// Прочитать байты файла под data-root (путь ОТНОСИТЕЛЬНО data-root, напр.
    /// agents/&lt;id&gt;/uploads/&lt;file&gt;). Null — файла нет. Песочница:
    /// JsonFileStore.Resolve отсекает traversal вне корня. Используется data-
    /// эндпоинтом для отдачи картинок в UI (MULTIMODAL волна 2).
    /// </summary>
    byte[]? ReadDataFile(string dataRootRelativePath);
}