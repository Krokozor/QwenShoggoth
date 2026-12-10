using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Compaction;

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

    public string? ServerId { get; set; }

    /// <summary>Приоритет на серверные слоты (восстанавливается при рестарте, §5.2).</summary>
    public int SlotPriority { get; set; }

    /// <summary>
    /// Per-сессия оверрайд усилия размышления (QP-паттерн: комбо у ввода).
    /// Null — значение из профиля. Write-through в state.json.
    /// </summary>
    public string? ReasoningEffortOverride { get; set; }

    /// <summary>Кто заспавнил агента (id; null — корень иерархии).</summary>
    public string? SpawnedBy { get; set; }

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
    AgentStateRecord? LoadState(string agentId);

    IReadOnlyList<AgentStateRecord> LoadAllStates();

    void SaveState(AgentStateRecord record);

    IReadOnlyList<ChatMessage> LoadHistory(string agentId);

    void SaveHistory(string agentId, IReadOnlyList<ChatMessage> messages);

    IReadOnlyList<InboxMessage> LoadInbox(string agentId);

    void SaveInbox(string agentId, IReadOnlyList<InboxMessage> messages);

    AgentLayers? LoadLayers(string agentId);

    void SaveLayers(string agentId, AgentLayers layers);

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
}