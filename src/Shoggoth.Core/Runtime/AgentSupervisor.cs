using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Compaction;
using Shoggoth.Core.Concurrency;
using Shoggoth.Core.Events;
using Shoggoth.Core.Git;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Storage;
using Shoggoth.Core.Tools;
using TaskStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Core.Runtime;

/// <summary>Сессия агента: профиль + разговор + inbox + состояние хода.</summary>
public sealed class AgentSession
{
    public required Agent Agent { get; init; }

    /// <summary>
    /// Профиль агента. Подтягивается в начале каждого хода из реестра
    /// (DESIGN §16.1: правка в UI действует со СЛЕДУЮЩЕГО хода, волна 2, P3-22).
    /// </summary>
    public required AgentProfile Profile { get; set; }

    public List<ChatMessage> Conversation { get; init; } = [];

    public Queue<InboxMessage> Inbox { get; } = new();

    public MessageIdState MessageIds { get; init; } = new();

    /// <summary>Порядковый номер спавна (переизбрание директора, волна 2, P1-2).</summary>
    internal long SpawnOrder;

    private int _running;

    /// <summary>Ход идёт (гвард «один ход на агента», DESIGN.md §16.1).</summary>
    public bool Running => Volatile.Read(ref _running) != 0;

    /// <summary>
    /// Атомарный вход в ход (Interlocked): второй конкурентный вызов получает false —
    /// гвард «один ход на агента» не check-then-act, а compare-and-swap.
    /// </summary>
    internal bool TryBeginTurn() => Interlocked.CompareExchange(ref _running, 1, 0) == 0;

    internal void EndTurn() => Volatile.Write(ref _running, 0);

    /// <summary>
    /// Агента убили во время хода: ход не имеет права возвращать сессию в Idle
    /// и персистить состояние (иначе убитый агент «восстаёт» после рестарта).
    /// Читается/пишется под lock (см. AgentSupervisor.Kill / RunTurnAsync finally).
    /// </summary>
    internal bool Killed;

    /// <summary>
    /// Сериализация inbox-операций (Send / dequeue в ходе / RouteTerminal):
    /// очередь и её персистентность в сторе меняются атомарно.
    /// </summary>
    internal readonly object InboxGate = new();

    /// <summary>
    /// Сериализация мутаций разговора (AgentLoop, dequeue inbox, компакция)
    /// и снимков для читателей (волна 2, P1-3). Порядок локов: InboxGate →
    /// ConversationGate (обратного порядка нигде нет).
    /// </summary>
    internal readonly object ConversationGate = new();

    /// <summary>
    /// Снимок разговора для читателей (UI/тулзы): под тем же локом, что и
    /// мутации, иначе перечисление List падает на конкурентной мутации
    /// (волна 2, P1-3).
    /// </summary>
    public IReadOnlyList<ChatMessage> ConversationSnapshot()
    {
        lock (ConversationGate)
        {
            return Conversation.ToList();
        }
    }

    /// <summary>Worktree агента (git-сегрегация, §9.1); null — не настроен.</summary>
    public string? WorkDir { get; set; }

    /// <summary>
    /// Оверрайд усилия размышления для этой сессии (QP: комбо у ввода).
    /// Null — берётся из профиля. Персистится в state.json.
    /// </summary>
    public string? ReasoningEffortOverride { get; set; }

    /// <summary>Последний отчёт (report_done).</summary>
    public string? LastReport { get; set; }

    /// <summary>
    /// Ошибка последнего хода (null — ошибок нет). Видимость отказов (P0):
    /// UI показывает бейдж, ошибка не глотается молча.
    /// </summary>
    public string? LastError { get; set; }

    public DateTimeOffset? LastErrorAt { get; set; }

    /// <summary>
    /// Endpoint, реально использованный последним ходом (id). Ставится в
    /// ResolveLlm; НЕ персистится (сбрасывается при рестарте, как токены).
    /// UI показывает фолбэк: если отличается от эффективного пиннинга
    /// (Agent.ServerId ?? Profile.ServerId) — пиннутый сервер лёг/недоступен,
    /// ходы уходят на доступный (CHAT_SLOTS, волна 1).
    /// </summary>
    public string? LastServerId { get; set; }

    /// <summary>
    /// Накопленный расход токенов (статистика сессии; сбрасывается при рестарте).
    /// </summary>
    public long PromptTokens { get; set; }

    public long CompletionTokens { get; set; }

    // — Компакция контекста (DESIGN §16.5): видимость для UI ————————

    private int _compacting;

    /// <summary>Идёт компакция (ручная или автоматическая) — UI показывает «сжатие…».</summary>
    public bool Compacting => Volatile.Read(ref _compacting) != 0;

    internal void SetCompacting(bool value) => Volatile.Write(ref _compacting, value ? 1 : 0);

    /// <summary>Стадия компакции («Суммаризация» / «Объединение слоёв») — для UI.</summary>
    public string? CompactionStage { get; set; }

    /// <summary>
    /// Живое превью компакции: стримящаяся сводка сегмента (паттерн QP
    /// CompactionPreview). Null — компакция не идёт / превью ещё не начато.
    /// </summary>
    public string? CompactionPreview { get; set; }

    /// <summary>Время последней успешной компакции (null — не было).</summary>
    public DateTimeOffset? LastCompactedAt { get; set; }

    /// <summary>Число успешных компакций за жизнь сессии.</summary>
    public int CompactionCount { get; set; }
}

/// <summary>
/// Итог хода (DESIGN.md §16.1): частичная статистика несётся и при отмене/ошибке —
/// это данные для постмортема.
/// </summary>
public sealed class TurnOutcome
{
    /// <summary>Ход не стартовал: агент занят.</summary>
    public bool Busy { get; set; }

    public bool Canceled { get; set; }

    public string? Error { get; set; }

    /// <summary>Какая терминальная тулза вызвана (report_done / ask_director / send_message).</summary>
    public string? TerminalTool { get; set; }

    public string? TerminalArguments { get; set; }

    /// <summary>Финальный текст, если модель закончила текстом (не терминальной тулзой).</summary>
    public string? FinalText { get; set; }

    public int Iterations { get; set; }

    public int ToolCalls { get; set; }

    /// <summary>Токены этого хода (из Final-чанков, DESIGN.md §16.1).</summary>
    public int PromptTokens { get; set; }

    public int CompletionTokens { get; set; }

    public TimeSpan Duration { get; set; }
}

/// <summary>Исход компакции контекста (для ручной кнопки UI и автоматической).</summary>
public enum CompactionOutcome
{
    /// <summary>Разговор сжат: слои памяти обновлены, история заменена.</summary>
    Compacted,

    /// <summary>Сжимать нечего: разговор короче порога или сводка пуста.</summary>
    NothingToCompact,

    /// <summary>Компакция упала (ход не ломается; история и бэкап целы, §16.5).</summary>
    Failed,

    /// <summary>Компакция не настроена (нет стора/опций — тесты, прямой запуск).</summary>
    NotConfigured,
}

/// <summary>
/// Супервайзер агентов (DESIGN.md §3.3, §4): spawn/kill, исполнение ходов,
/// маршрутизация терминальных тулз, inbox, персистентность и восстановление
/// после рестарта (§8.3). Директор — обычный агент с профилем "director"
/// (первый заспавненный получает роль). Ходы запускаются явно
/// (RunTurnAsync/RunUntilIdleAsync) — фоновый цикл и wake-каналы подключит Host.
/// </summary>
public sealed class AgentSupervisor
{
    private readonly IToolRegistry _tools;
    private readonly IEventLog _events;
    private readonly KanbanService _kanban;
    private readonly SlotManager _slots;
    private readonly IAgentStore? _store;
    private readonly CompactionOptions? _compaction;
    private readonly GitWorkspace? _gitWorkspace;
    private readonly ToolLimitsOptions? _toolLimits;
    private readonly HostRuntimeOptions? _hostOptions;
    private readonly MultimodalOptions? _multimodal;
    private readonly ContextCompactor _compactor = new();
    private readonly AgentLoop _loop = new();
    private readonly Channel<AgentId> _wakeQueue = Channel.CreateUnbounded<AgentId>();
    private readonly RefCountedGates _turnGates = new();
    private readonly ConcurrentDictionary<AgentId, CancellationTokenSource> _turnCts = new();

    // Сессии и профили читаются из UI-потоков, wake-задач и тулз одновременно —
    // только конкурентные коллекции (иначе гонки и «collection was modified»).
    private ConcurrentDictionary<string, AgentProfile> _profiles = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<AgentId, AgentSession> _sessions = new();

    // Порядок спавна — для детерминированного переизбрания директора (P1-2).
    private long _spawnCounter;

    public AgentSupervisor(
        IToolRegistry tools,
        IEventLog events,
        KanbanService kanban,
        SlotManager slots,
        IAgentStore? store = null,
        CompactionOptions? compactionOptions = null,
        GitWorkspace? gitWorkspace = null,
        ToolLimitsOptions? toolLimits = null,
        HostRuntimeOptions? hostOptions = null,
        MultimodalOptions? multimodal = null)
    {
        _tools = tools;
        _events = events;
        _kanban = kanban;
        _slots = slots;
        _store = store;
        _compaction = compactionOptions;
        _gitWorkspace = gitWorkspace;
        _toolLimits = toolLimits;
        _hostOptions = hostOptions;
        _multimodal = multimodal;
    }

    /// <summary>
    /// D-8 (волна 4): исключение подписчика публичного события не ломает вызывающий
    /// критический путь — фиксируем в журнале событий и идём дальше.
    /// </summary>
    private void OnEventError(Exception ex)
    {
        try
        {
            _events.Append(new DomainEvent
            {
                Type = DomainEventTypes.SystemEventError,
                PayloadJson = JsonSerializer.Serialize(
                    new { error = ex.Message }, DomainJson.Options),
                Actor = Actors.System,
            });
        }
        catch
        {
            // Сам журнал сломан — события не должны бросать повторно.
        }
    }

    /// <summary>Срабатывает на каждое событие каждого хода агентов (UI/харнесс).</summary>
    public event Action<AgentId, AgentEvent>? OnAgentEvent;

    /// <summary>Состав сессий изменился (spawn/kill/send/assign/конец хода) — для live-UI.</summary>
    public event Action? SessionsChanged;

    /// <summary>Агенту нужен человек (ask_director, когда директора нет).</summary>
    public event Action<string>? OnHumanAttention;

    /// <summary>
    /// Ход агента завершился ЛЮБЫМ исходом (успех/ошибка/отмена) — для очистки
    /// live-буферов UI (волна 3, W3-1): ход, упавший с исключением или отменённый,
    /// не эмитит AgentDone/Error, и буфер стрима иначе прилипает к следующему ходу.
    /// </summary>
    public event Action<AgentId>? TurnEnded;

    /// <summary>
    /// Состояние компакции изменилось (старт / порция превью / конец) — UI
    /// перерисовывает панель «сжатие…» и баннер «история сжата». Превью
    /// троттлится до ~10 раз в секунду на агента (сам супервайзер).
    /// </summary>
    public event Action<AgentId>? CompactionChanged;

    /// <summary>Компакция настроена (стор + опции) — кнопка «Сжать» в UI.</summary>
    public bool CompactionEnabled => _store is not null && _compaction is not null;

    public AgentId? DirectorId { get; private set; }

    // Сериализация мутаций DirectorId: Spawn-назначение vs Kill-сброс+переизбрание
    // (волна 3, W3-7) — иначе интерливинг оставляет двух «директоров».
    private readonly object _directorLock = new();

    /// <summary>
    /// Поточные связи агент→агент (CHAT_STYLE_EDGES волна 4): рёбра-потоки
    /// графа /workspace. Пишется из Send (отправитель «agent:{id}»),
    /// читается Workspace.razor. В памяти — иерархия персистится в state.json,
    /// поток сообщений — эфемерная визуализация.
    /// </summary>
    public AgentLinkTracker Links { get; } = new();

    // Пауза перепроверки inbox, когда агента занял прямой ход (M-1).
    private static readonly TimeSpan BusyRetryDelay = TimeSpan.FromMilliseconds(200);

    // Снимки, а не живые виды: перечисление UI/тулз не должно падать на
    // конкурентной мутации (spawn/kill из wake-задач).
    public IReadOnlyCollection<AgentSession> Sessions => _sessions.Values.ToList();

    public IReadOnlyCollection<string> ProfileIds => _profiles.Keys.ToList();

    public void RegisterProfile(AgentProfile profile) => _profiles[profile.Id] = profile;

    /// <summary>Все зарегистрированные профили (UI: каталог тулз, форма спавна).</summary>
    public IReadOnlyDictionary<string, AgentProfile> Profiles => _profiles;

    /// <summary>Полная замена профилей (горячая перезагрузка из конфига).</summary>
    public void SyncProfiles(IEnumerable<AgentProfile> profiles)
    {
        // Атомарная подмена: читатели видят либо старый, либо новый полный набор.
        var next = new ConcurrentDictionary<string, AgentProfile>(StringComparer.Ordinal);
        foreach (var profile in profiles)
        {
            next[profile.Id] = profile;
        }

        _profiles = next;
    }

    public bool UnregisterProfile(string profileId) => _profiles.TryRemove(profileId, out _);

    public AgentId Spawn(
        string profileId,
        string name,
        bool persistent = false,
        string? taskId = null,
        int slotPriority = 0,
        AgentId? spawnedBy = null,
        string? serverId = null)
    {
        if (!_profiles.TryGetValue(profileId, out var profile))
        {
            throw new InvalidOperationException($"Профиль '{profileId}' не зарегистрирован");
        }

        // D-19 (волна 4): task_id валидируется по доске — иначе агент получает
        // CurrentTaskId на несуществующую задачу (тулза рапортует директору
        // «задача T-X», а карточки нет, assignee нет и worktree нет).
        // Единая точка для всех путей: тулза, API, бутстрап.
        if (!string.IsNullOrWhiteSpace(taskId) && _kanban.Find(taskId) is null)
        {
            throw new InvalidOperationException($"Задача {taskId} не найдена на доске");
        }

        // CHAT_SLOTS (волна 1): пиннинг сервера валидируется по конфигу —
        // иначе агент получает ServerId на удалённый endpoint и молча
        // фолбэчится на весь ход (образ D-19: отказ до мутации памяти).
        if (!string.IsNullOrWhiteSpace(serverId) &&
            !_slots.Endpoints.Any(e => e.Id == serverId))
        {
            throw new InvalidOperationException(
                $"Endpoint '{serverId}' не найден в конфигурации серверов");
        }

        // AgentId — 32 бита: коллизия маловероятна, но молча перезаписать
        // сессию дороже, чем перепроверить.
        AgentId id;
        do
        {
            id = AgentId.New();
        }
        while (_sessions.ContainsKey(id));

        var session = new AgentSession
        {
            Agent = new Agent
            {
                Id = id,
                Name = name,
                ProfileId = profileId,
                Persistent = persistent,
                CurrentTaskId = taskId,
                SlotPriority = slotPriority,
                SpawnedBy = spawnedBy,
                ServerId = string.IsNullOrWhiteSpace(serverId) ? null : serverId,
            },
            Profile = profile,
        };
        session.SpawnOrder = Interlocked.Increment(ref _spawnCounter);

        if (!string.IsNullOrWhiteSpace(profile.SystemPrompt))
        {
            session.Conversation.Add(new ChatMessage
            {
                Id = session.MessageIds.Next++,
                Role = ChatRole.System,
                Content = profile.SystemPrompt,
            });
        }

        // Персист ДО мутации памяти (волна 3, W3-6): IO-сбой записи не оставляет
        // агента «в памяти, но не на диске» (после рестарта он бы исчез).
        _store?.SaveState(ToRecord(session));

        _sessions[id] = session;
        SafeEvents.Invoke(SessionsChanged, OnEventError);
        _events.Append(new DomainEvent
        {
            Type = DomainEventTypes.AgentSpawned,
            PayloadJson = JsonSerializer.Serialize(
                new { id = id.Value, name, profileId, persistent, taskId, slotPriority, spawnedBy = spawnedBy?.Value, serverId },
                DomainJson.Options),
            Actor = Actors.System,
        });

        if (profileId == DefaultProfiles.Director)
        {
            lock (_directorLock)
            {
                if (DirectorId is null)
                {
                    DirectorId = id;
                }
            }
        }

        return id;
    }

    public async Task<bool> Kill(AgentId id, CancellationToken cancellationToken = default)
    {
        if (!_sessions.TryGetValue(id, out var session))
        {
            return false;
        }

        // Сначала флаг убитости, потом отмена хода (волна 2, P3-10): ход,
        // стартующий одновременно, проверяет Killed под тем же локом после
        // регистрации CTS — CancelTurn уже не может промахнуться мимо хода.
        lock (session)
        {
            session.Killed = true;
            session.Agent.State = AgentState.Dead;
        }

        // Останавливаем идущий ход: иначе LLM-вызовы продолжают жечь токены,
        // worktree удаляется из-под работающего хода, а finally хода
        // воскресил бы сессию в Idle на диске (см. RunTurnAsync).
        CancelTurn(id);

        // CancelTurn — лишь запрос отмены: ход мог быть в середине git-тулзы.
        // Ждём фактической остановки (ограниченно), чтобы не удалять worktree
        // из-под живого хода (волна 2, P3-11).
        await WaitForTurnEndAsync(session, TimeSpan.FromSeconds(5));

        // Персист Dead ДО удаления из памяти (волна 3, W3-6): IO-сбой не должен
        // оставлять state.json со старым состоянием — иначе убитый агент
        // «воскрешается» при следующем рестарте. Под тем же локом, что и finally
        // хода: Dead не будет перетёрт ни записью хода, ни наоборот.
        if (_store is not null)
        {
            lock (session)
            {
                _store.SaveState(ToRecord(session));
            }
        }

        _sessions.TryRemove(id, out _);

        // Директор убит — сбрасываем и переизбираем (волна 2, P1-2; лок W3-7):
        // иначе ask_director воркеров уходит в мёртвую сессию и теряется молча.
        lock (_directorLock)
        {
            if (DirectorId == id)
            {
                DirectorId = null;
                ReelectDirector();
            }
        }

        SafeEvents.Invoke(SessionsChanged, OnEventError);

        // Уборка worktree: ветки сохраняются (работа остаётся в git), каталог снимается.
        if (_gitWorkspace is not null && session.WorkDir is not null)
        {
            await TryRemoveWorktreeAsync(session, cancellationToken);
        }

        _events.Append(new DomainEvent
        {
            Type = DomainEventTypes.AgentKilled,
            PayloadJson = JsonSerializer.Serialize(
                new { id = id.Value, name = session.Agent.Name }, DomainJson.Options),
            Actor = Actors.System,
        });
        return true;
    }

    /// <summary>
    /// Ждёт фактической остановки хода (CancelTurn — лишь запрос отмены).
    /// Ограничен таймаутом: уборка best-effort и не должна висеть вечно
    /// (волна 2, P3-11).
    /// </summary>
    private static async Task WaitForTurnEndAsync(AgentSession session, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (session.Running && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(50);
        }
    }

    /// <summary>
    /// Переизбрание директора после убийства (волна 2, P1-2): самый старый
    /// живой агент с профилем director. Если не осталось — DirectorId остаётся
    /// null: ask_director уходит человеку (RouteTerminal), а новый
    /// Spawn("director") займёт роль.
    /// </summary>
    private void ReelectDirector()
    {
        var candidate = _sessions.Values
            .Where(session => session.Agent.ProfileId == DefaultProfiles.Director)
            .OrderBy(session => session.SpawnOrder)
            .FirstOrDefault();
        if (candidate is not null)
        {
            DirectorId = candidate.Agent.Id;
        }
    }

    private async Task TryRemoveWorktreeAsync(AgentSession session, CancellationToken cancellationToken)
    {
        if (_gitWorkspace is null)
        {
            return;
        }

        try
        {
            if (session.Agent.CurrentTaskId is not { } taskId)
            {
                return;
            }

            var card = _kanban.Find(taskId);

            // Новое finding (верификация волны 4): карточка исчезла — репозиторий
            // задачи неизвестен. ResolveRepo(null) вернул бы первый (дефолтный),
            // и в мультирепо-сетапе уборка ушла бы не туда. Единственный репозиторий
            // воркспейса — однозначный случай, чистим в нём; иначе пропуск со
            // следом в журнале.
            RepoConfig? repo;
            if (card is not null)
            {
                repo = _gitWorkspace.ResolveRepo(card.Repo);
            }
            else
            {
                repo = _gitWorkspace.Repos.Count == 1 ? _gitWorkspace.Repos.First() : null;
                if (repo is null)
                {
                    _events.Append(new DomainEvent
                    {
                        Type = DomainEventTypes.WorktreeCleanupSkipped,
                        PayloadJson = JsonSerializer.Serialize(
                            new
                            {
                                task = taskId,
                                agent = session.Agent.Id.Value,
                                reason = "card_not_found_multi_repo",
                            },
                            DomainJson.Options),
                        Actor = Actors.System,
                    });
                    return;
                }
            }

            if (repo is null)
            {
                return;
            }

            var result = await _gitWorkspace.RemoveWorktreeAsync(
                repo, taskId, session.Agent.Id.Value, cancellationToken);
            _events.Append(new DomainEvent
            {
                Type = result.Success
                    ? DomainEventTypes.WorktreeRemoved
                    : DomainEventTypes.WorktreeRemoveFailed,
                PayloadJson = JsonSerializer.Serialize(
                    new { task = taskId, agent = session.Agent.Id.Value, output = result.Combined },
                    DomainJson.Options),
                Actor = Actors.System,
            });
        }
        catch (Exception)
        {
            // уборка best-effort: kill не должен падать из-за неё
        }
    }

    /// <summary>
    /// Положить сообщение в inbox агента (DESIGN.md §7). Сначала файл (источник
    /// истины), потом зеркало в сессии — при крахе сообщение не потеряется.
    /// Разбуживание — явным ходом.
    /// </summary>
    /// <param name="wake">
    /// Ставить ли агента в очередь пробуждения. false — когда вызывающий сразу
    /// сам исполняет ход (DelegateTaskTool/Diagnostics): иначе wake-цикл гонится
    /// с прямым ходом, и проигравший гонку убивает агента посреди обработки
    /// (волна 3, W3-4).
    /// </param>
    public void Send(
        AgentId id,
        string text,
        string from = Actors.Human,
        bool wake = true,
        IReadOnlyList<ChatAttachment>? attachments = null)
    {
        var session = GetSession(id);
        var message = new InboxMessage(text, from, DateTimeOffset.UtcNow)
        {
            Attachments = attachments is { Count: > 0 } ? [.. attachments] : null,
        };

        // CHAT_STYLE_EDGES (волна 4): ребро-поток в графе, если отправитель —
        // агент. Формат «agent:{id}» задаёт ToolContext.Actor; «human»/
        // «runtime» ребра не рисуют (человек — не нода графа).
        var senderAgentId = Actors.ParseAgentId(from);
        if (senderAgentId is not null)
        {
            Links.Record(senderAgentId, id.Value, message.ReceivedAt);
        }

        // Очередь и её персистентность меняются атомарно (иначе гонка с dequeue
        // хода: сообщение могло бы потеряться или продублироваться).
        lock (session.InboxGate)
        {
            session.Inbox.Enqueue(message);
            PersistInbox(session);
        }

        // Waiting (DESIGN §4.4): сообщение в inbox, ход ещё не стартовал — UI
        // показывает «ждёт». Ход под тем же lock(session) ставит Running, конец
        // хода — Idle; из Running/Dead не трогаем (гонки нет: переход только из
        // Idle, а TryBeginTurn+Running идут под тем же локом).
        lock (session)
        {
            if (session.Agent.State == AgentState.Idle)
            {
                session.Agent.State = AgentState.Waiting;
            }
        }

        SafeEvents.Invoke(SessionsChanged, OnEventError);
        _events.Append(new DomainEvent
        {
            Type = DomainEventTypes.MessageEnqueued,
            PayloadJson = JsonSerializer.Serialize(
                new
                {
                    to = id.Value,
                    from,
                    text,
                    // MULTIMODAL (волна 2): пути вложений в payload (для
                    // observability; сами байты в событии не дублируем).
                    attachments = attachments is { Count: > 0 }
                        ? attachments.Select(a => a.Path).ToArray()
                        : null,
                },
                DomainJson.Options),
            Actor = from,
        });

        if (wake)
        {
            Wake(id);
        }
    }

    /// <summary>Записать очередь inbox в стор (вызывается под InboxGate).</summary>
    private void PersistInbox(AgentSession session)
    {
        if (_store is not null)
        {
            _store.SaveInbox(session.Agent.Id.Value, session.Inbox.ToList());
        }
    }

    /// <summary>
    /// Конвертация inbox-сообщения в user-сообщение разговора (вызывается под
    /// InboxGate; добавление в разговор — под ConversationGate у вызывающего).
    /// </summary>
    private static ChatMessage ToUserChatMessage(AgentSession session, InboxMessage message) => new()
    {
        Id = session.MessageIds.Next++,
        Role = ChatRole.User,
        // Префикс в контенте остаётся: его видит МОДЕЛЬ (кто написал).
        // CHAT_STYLE_EDGES (волна 2): From дублируется структурно — для UI
        // (подпись «user» / «от {имя}» вместо парсинга текста).
        Content = $"[сообщение от {message.From}] {message.Text}",
        From = message.From,
        Timestamp = DateTimeOffset.UtcNow,
        // MULTIMODAL (волна 2): вложения из inbox → в разговор (ссылки, не
        // base64). Клиент инлайнит их в запрос, если у endpoint'а есть зрение.
        Attachments = message.Attachments is { Count: > 0 } ? [.. message.Attachments] : null,
    };

    /// <summary>
    /// «Отправить при следующей возможности» (QP-паттерн QueuedMessageProvider):
    /// достать ОДНО сообщение из inbox и конвертировать в user-сообщение
    /// разговора. Вызывается агентным циклом на границе итераций (после
    /// инструментов предыдущей, перед следующим вызовом модели). Порядок локов:
    /// InboxGate → ConversationGate (документированный порядок сессии).
    /// Null — inbox пуст, инжектировать нечего.
    /// </summary>
    private ChatMessage? DequeueInboxMessage(AgentSession session)
    {
        lock (session.InboxGate)
        {
            if (!session.Inbox.TryDequeue(out var message))
            {
                return null;
            }

            var chatMessage = ToUserChatMessage(session, message);
            lock (session.ConversationGate)
            {
                session.Conversation.Add(chatMessage);
            }

            PersistInbox(session);
            return chatMessage;
        }
    }

    /// <summary>Поставить агента в очередь пробуждения (wake-цикл крутит ходы).</summary>
    public void Wake(AgentId id) => _wakeQueue.Writer.TryWrite(id);

    /// <summary>
    /// Wake-цикл: потребляет очередь пробуждений, крутит агентов до простоя.
    /// Каждое пробуждение — независимая задача; сериализация на агента — через
    /// _turnGates. Параллелизм между агентами не ограничен (ограничит SlotManager).
    /// </summary>
    public async Task RunWakeLoopAsync(CancellationToken cancellationToken = default)
    {
        await foreach (var id in _wakeQueue.Reader.ReadAllAsync(cancellationToken))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await RunUntilIdleAsync(id, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    // shutdown — штатно
                }
                catch (Exception)
                {
                    // Ошибка пробуждения не убивает цикл. Состояние персистентно;
                    // следующее событие (Send/assign/wake) снова разбудит агента.
                }
            }, CancellationToken.None);
        }
    }

    public AgentSession GetSession(AgentId id) =>
        _sessions.TryGetValue(id, out var session)
            ? session
            : throw new InvalidOperationException($"Агент {id} не найден");

    /// <summary>
    /// Сессия по id без исключения (волна 2, P3-23): UI проверяет живость
    /// агента перед действием, между рендером и кликом его могли убить.
    /// </summary>
    public AgentSession? FindSession(AgentId id) =>
        _sessions.TryGetValue(id, out var session) ? session : null;

    /// <summary>Агент жив — точное совпадение id (волна 2, P2-8).</summary>
    public bool IsAgentAlive(AgentId id) => _sessions.ContainsKey(id);

    /// <summary>
    /// Провести один ход: inbox → conversation, цикл агента, маршрутизация терминалов,
    /// компакция при необходимости, персистентность. Гвард «один ход на агента»:
    /// второй вызов во время Running → Busy (паттерн QP, §16.1).
    /// </summary>
    public async Task<TurnOutcome> RunTurnAsync(AgentId id, CancellationToken cancellationToken = default)
    {
        var session = GetSession(id);
        if (!session.TryBeginTurn())
        {
            return new TurnOutcome { Busy = true };
        }

        var stopwatch = Stopwatch.StartNew();
        var outcome = new TurnOutcome();

        // Отмена хода (P1): внешний токен + внутренний CTS для CancelTurn.
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _turnCts[id] = linkedCts;

        // Kill между TryBeginTurn и регистрацией CTS был невидим для CancelTurn
        // (волна 2, P3-10): проверяем Killed под тем же локом, что и Kill. Либо
        // CancelTurn catches зарегистрированный CTS, либо мы здесь видим Killed.
        lock (session)
        {
            if (session.Killed)
            {
                _turnCts.TryRemove(id, out _);
                session.EndTurn();
                return new TurnOutcome { Canceled = true };
            }

            session.Agent.State = AgentState.Running;
        }

        try
        {
            // Профиль подтягивается в начале хода (DESIGN §16.1: правка в UI
            // действует со СЛЕДУЮЩЕГО хода, волна 2, P3-22).
            if (_profiles.TryGetValue(session.Agent.ProfileId, out var currentProfile)
                && !ReferenceEquals(currentProfile, session.Profile))
            {
                session.Profile = currentProfile;
            }

            // Inbox → conversation как user-сообщения (паттерн QP «отправить при
            // следующей возможности», §16.1). Под InboxGate: Send и dequeue
            // не должны перепутаться (иначе потеря/дубли сообщения). Мутация
            // разговора — под ConversationGate (волна 2, P1-3).
            lock (session.InboxGate)
            {
                while (session.Inbox.TryDequeue(out var message))
                {
                    lock (session.ConversationGate)
                    {
                        session.Conversation.Add(ToUserChatMessage(session, message));
                    }
                }

                PersistInbox(session);
            }

            var (llm, llmModel, llmServerId, llmVision) = ResolveLlm(session);
            var request = new AgentLoopRequest
            {
                Conversation = session.Conversation,
                ConversationGate = session.ConversationGate,
                MessageIds = session.MessageIds,
                Llm = llm,
                Model = llmModel,
                // CHAT_STYLE_EDGES (волна 2): слот хода — для подписи сообщений.
                ServerId = llmServerId,
                // MULTIMODAL (волна 1): зрение endpoint'а хода — разрешает ли
                // слот картинки (иначе вложения деградируют в заглушку).
                AllowImages = llmVision,
                Tools = BuildToolDefinitions(session),
                ToolRegistry = _tools,
                // Политика профиля применяется при исполнении тулз (H-1), а не
                // только при их рекламировании в промпте.
                Profile = session.Profile,
                Context = new ToolContext
                {
                    AgentId = session.Agent.Id,
                    TaskId = session.Agent.CurrentTaskId,
                    WorkDir = session.WorkDir,
                    // Артефакты и пути данных агента (автокаппинг вывода, detach-логи).
                    // Null без стора — тесты/прямой запуск цикла.
                    SaveAttachment = _store is null
                        ? null
                        : content => _store.SaveAttachment(session.Agent.Id.Value, content),
                    ResolveAgentPath = _store is null
                        ? null
                        : relative => _store.ResolveAgentPath(session.Agent.Id.Value, relative),
                },
                ToolOutputCaps = _toolLimits?.AutoCap,
                MaxIterations = session.Profile.Limits.MaxTurns,
                MaxToolCalls = session.Profile.Limits.MaxToolCallsPerTurn,
                Temperature = session.Profile.Limits.Temperature,
                MaxTokens = session.Profile.Limits.MaxTokens,
                TopP = session.Profile.Limits.TopP,
                TopK = session.Profile.Limits.TopK,
                PresencePenalty = session.Profile.Limits.PresencePenalty,
                FrequencyPenalty = session.Profile.Limits.FrequencyPenalty,
                RepetitionPenalty = session.Profile.Limits.RepetitionPenalty,
                MinP = session.Profile.Limits.MinP,
                Seed = session.Profile.Limits.Seed,
                // Оверрайд сессии (комбо у ввода) приоритетнее профиля.
                ReasoningEffort = session.ReasoningEffortOverride ?? session.Profile.Limits.ReasoningEffort,
                EnableThinking = session.Profile.Limits.EnableThinking,
                PreserveThinking = session.Profile.Limits.PreserveThinking,

                // Волна 3 (QP-паттерны): снапшот промпта — только при включённой
                // настройке (дефолт выкл, промпт жжёт память); очередь — inbox
                // вливается в разговор на границах итераций («отправить при
                // следующей возможности»), а не только на входе хода.
                SavePrompts = _hostOptions?.SavePrompts ?? false,
                QueuedMessageProvider = () => DequeueInboxMessage(session),

                // Живая консоль (TOOL_VISIBILITY волна 3): чанки вывода тулз —
                // тем же путём, что события генератора (SafeEvents.Invoke →
                // OnAgentEvent). Генератор не трогаем: он заблокирован на
                // ExecuteAsync, чанки идут мимо него из потоков чтения пайпов.
                ToolOutputSink = (callId, chunk) => SafeEvents.Invoke(
                    OnAgentEvent, id, new ToolOutputEvent(callId, chunk), OnEventError),
            };

            // Overflow-retry строго один (DESIGN §16.1, волна 2, P2-5): 400 с
            // сигнатурой переполнения контекста → принудительная компакция →
            // повтор цикла. Флаг исключает зацикливание.
            var overflowRetried = false;
            while (true)
            {
                try
                {
                    await foreach (var agentEvent in _loop.RunAsync(request, linkedCts.Token))
                    {
                        switch (agentEvent)
                        {
                            case AssistantMessageEvent:
                                outcome.Iterations++;
                                break;
                            case ToolCallStartedEvent:
                                outcome.ToolCalls++;
                                break;
                            case TokenUsageEvent usage:
                                outcome.PromptTokens += usage.Usage.PromptTokens;
                                outcome.CompletionTokens += usage.Usage.CompletionTokens;
                                session.PromptTokens += usage.Usage.PromptTokens;
                                session.CompletionTokens += usage.Usage.CompletionTokens;
                                break;
                            case AgentDoneEvent done:
                                outcome.FinalText = done.FinalText;
                                break;
                            case TerminalToolCalledEvent terminal:
                                outcome.TerminalTool = terminal.Name;
                                outcome.TerminalArguments = terminal.ArgumentsJson;
                                RouteTerminal(session, terminal);
                                break;
                            case AgentErrorEvent error:
                                outcome.Error ??= error.Message;
                                break;
                        }

                        SafeEvents.Invoke(OnAgentEvent, id, agentEvent, OnEventError);
                    }

                    break;
                }
                catch (LlmHttpStatusException ex) when (ex.IsContextOverflow && !overflowRetried)
                {
                    overflowRetried = true;
                    await ForceCompactAsync(session, linkedCts.Token);
                }
            }

            // Компакция после хода (ошибки компакции ход не ломают, §16.5).
            // linkedCts — чтобы CancelTurn/Kill прерывали и её.
            await MaybeCompactAsync(session, linkedCts.Token);
        }
        catch (OperationCanceledException) when (!linkedCts.IsCancellationRequested)
        {
            // Таймаут HttpClient (TaskCanceledException) — не отмена пользователя
            // (волна 2, P3-13): фиксируем как ошибку, UI покажет бейдж, а не
            // «кто-то нажал отмену».
            outcome.Error = "Таймаут запроса к LLM-серверу";
        }
        catch (OperationCanceledException)
        {
            outcome.Canceled = true;
        }
        catch (Exception ex)
        {
            outcome.Error = ex.Message;
        }
        finally
        {
            // W3-1: чистим live-буфер UI ДО EndTurn — пока ход ещё помечен
            // идущим, новый не стартует и не успеет дописать стрим, который мы
            // сейчас очистим. Ход, упавший с исключением/отменой, не эмитит
            // AgentDone/Error, и без этого буфер прилип бы к следующему ходу.
            // D-8 (волна 4): порядок «TurnEnded первым» сохранён осознанно (его
            // требует W3-1), а риск «исключение подписчика сорвёт EndTurn и
            // персистентность» закрыт изоляцией SafeEvents.
            SafeEvents.Invoke(TurnEnded, id, OnEventError);

            _turnCts.TryRemove(id, out _);
            session.EndTurn();

            // Убитый во время хода — не возвращаем сессию в Idle (Kill уже
            // записал Dead); решение о записи состояния принимается под локом
            // в момент SaveState ниже.
            lock (session)
            {
                if (!session.Killed)
                {
                    session.Agent.State = AgentState.Idle;
                }
            }

            // Видимость отказов (P0): ошибка хода оседает на сессии — UI показывает бейдж.
            if (outcome.Error is not null)
            {
                session.LastError = outcome.Error;
                session.LastErrorAt = DateTimeOffset.UtcNow;
            }
            else
            {
                session.LastError = null;
                session.LastErrorAt = null;
            }

            if (_store is not null)
            {
                _store.SaveHistory(id.Value, session.ConversationSnapshot());
                lock (session)
                {
                    // Флаг Killed проверяется под локом в момент записи:
                    // если агента убили между сбросом Running и этой строкой —
                    // Dead на диске не перетирается.
                    if (!session.Killed)
                    {
                        _store.SaveState(ToRecord(session));
                    }
                }
            }

            outcome.Duration = stopwatch.Elapsed;
            SafeEvents.Invoke(SessionsChanged, OnEventError);
        }

        return outcome;
    }

    /// <summary>
    /// «Продолжить» (▶, паттерн QP MessageCommandsViewModel.ContinueAsync):
    /// провести один ход по ТЕКУЩЕМУ разговору без новых user-сообщений.
    /// Если последнее сообщение — assistant, модель продолжает его текст
    /// (prefill-семантика OpenAI-совместимых серверов: разговор, обрывающийся
    /// на assistant, продолжением и является); если user/tool — обычный ответ.
    /// Занятой агент → Busy (тот же гвард «один ход на агента», §16.1).
    /// </summary>
    public Task<TurnOutcome> ContinueTurnAsync(AgentId id, CancellationToken cancellationToken = default) =>
        RunTurnAsync(id, cancellationToken);

    /// <summary>
    /// Отменить текущий ход агента (P1: кнопка «отменить ход» в UI).
    /// Возвращает true, если запрос отмены отправлен.
    /// </summary>
    public bool CancelTurn(AgentId id)
    {
        if (!_turnCts.TryGetValue(id, out var cts))
        {
            return false;
        }

        try
        {
            cts.Cancel();
            return true;
        }
        catch (ObjectDisposedException)
        {
            // Ход уже завершился — отмена не нужна.
            return false;
        }
    }

    /// <summary>
    /// Крутить ходы, пока inbox непуст (семантика директора, DESIGN.md §4.5:
    /// очередь обрабатывается, пока не пуста). Сериализация на агента через
    /// семафор: конкурентные пробуждения не конфликтуют. Если inbox пуст на
    /// входе — ходы не крутятся.
    /// </summary>
    public async Task RunUntilIdleAsync(AgentId id, CancellationToken cancellationToken = default)
    {
        // D-11 (волна 4): рефнкаунтерный гейт — запись убирается из словаря,
        // когда последний пользователь агента вышел (словарь не растёт с числом
        // спавнов, включая dry-run'ы Diagnostics).
        var gate = _turnGates.Acquire(id.Value);
        await gate.WaitAsync(cancellationToken);
        try
        {
            while (true)
            {
                // Агент мог быть убит, пока ждали шлюз — тогда молча выходим.
                if (!_sessions.TryGetValue(id, out var session))
                {
                    break;
                }

                int pending;
                lock (session.InboxGate)
                {
                    pending = session.Inbox.Count;
                }

                if (pending == 0)
                {
                    break;
                }

                var outcome = await RunTurnAsync(id, cancellationToken);
                if (outcome.Busy)
                {
                    // Агента занял прямой ход (DelegateTaskTool/Diagnostics): wake
                    // не потерян — ждём и перепроверяем inbox. Иначе сообщение,
                    // пришедшее во время прямого хода, зависнет до следующего
                    // внешнего события (M-1). Гейт удерживается — конкурентный
                    // wake-цикл этого агента встанет в очередь и добьёт работу.
                    await Task.Delay(BusyRetryDelay, cancellationToken);
                    continue;
                }

                if (outcome.Error is not null || outcome.Canceled)
                {
                    break;
                }
            }
        }
        finally
        {
            _turnGates.Release(id.Value, gate);
        }
    }

    /// <summary>
    /// Назначить задачу агенту: CurrentTaskId + канбан + worktree (если настроен
    /// git-воркспейс) + уведомление (со wake).
    /// </summary>
    public async Task AssignTask(
        AgentId id,
        string taskId,
        string actor = Actors.Human,
        CancellationToken cancellationToken = default)
    {
        var session = GetSession(id);
        var card = _kanban.Find(taskId)
            ?? throw new InvalidOperationException($"Задача {taskId} не найдена");

        session.Agent.CurrentTaskId = taskId;
        _store?.SaveState(ToRecord(session));
        SafeEvents.Invoke(SessionsChanged, OnEventError);
        _kanban.Assign(taskId, id, actor);

        if (_gitWorkspace is not null)
        {
            var repo = _gitWorkspace.ResolveRepo(card.Repo);
            if (repo is not null)
            {
                var result = await _gitWorkspace.EnsureWorktreeAsync(
                    repo, taskId, id.Value, cancellationToken);
                session.WorkDir = result.Success
                    ? _gitWorkspace.GetWorktreePath(taskId, id.Value)
                    : null;
                _events.Append(new DomainEvent
                {
                    Type = result.Success
                        ? DomainEventTypes.WorktreeReady
                        : DomainEventTypes.WorktreeFailed,
                    PayloadJson = JsonSerializer.Serialize(
                        new { task = taskId, agent = id.Value, output = result.Combined },
                        DomainJson.Options),
                    Actor = actor,
                });
            }
        }

        Send(id, $"Назначена задача {taskId}: {card.Title}. Статус: {card.Status}.", from: actor);
    }

    /// <summary>
    /// Восстановление сессий после рестарта (DESIGN.md §8.3): state.json → сессии,
    /// history.jsonl → разговоры, inbox.jsonl → inbox. Running → Idle (сирота
    /// сбрасывается). Профили должны быть зарегистрированы ДО вызова.
    /// Возвращает число восстановленных сессий.
    /// </summary>
    public int RestoreSessions()
    {
        if (_store is null)
        {
            return 0;
        }

        var restored = 0;

        // Детерминированный порядок: директор — самый старый (первый заспавненный),
        // иначе выбор зависел от порядка перечисления каталогов ФС.
        // D-22 (волна 4): сортировка по SpawnOrder — тому же правилу, что и
        // ReelectDirector; UpdatedAt пишется при КАЖДОМ SaveState и отражает
        // «кто дольше не сохранялся», а не порядок спавна (при двух директорах
        // правила расходились). Legacy-записи без SpawnOrder (== 0) — первыми,
        // внутри группы по UpdatedAt.
        foreach (var record in _store.LoadAllStates()
                     .OrderBy(r => r.SpawnOrder)
                     .ThenBy(r => r.UpdatedAt)
                     .ThenBy(r => r.Id, StringComparer.Ordinal))
        {
            if (record.State == AgentState.Dead)
            {
                continue;
            }

            if (!_profiles.TryGetValue(record.ProfileId, out var profile))
            {
                // D-18 (волна 4): пропуск не молчаливый — след в журнале событий
                // (иначе сессия навсегда остаётся сиротой в state.json, а UI пуст).
                _events.Append(new DomainEvent
                {
                    Type = DomainEventTypes.AgentRestoreSkipped,
                    PayloadJson = JsonSerializer.Serialize(
                        new
                        {
                            agent = record.Id,
                            name = record.Name,
                            profileId = record.ProfileId,
                        },
                        DomainJson.Options),
                    Actor = Actors.System,
                });
                continue;
            }

            var conversation = _store.LoadHistory(record.Id).ToList();
            if (conversation.Count == 0 && !string.IsNullOrWhiteSpace(profile.SystemPrompt))
            {
                conversation.Add(new ChatMessage
                {
                    Id = 1,
                    Role = ChatRole.System,
                    Content = profile.SystemPrompt,
                });
            }

            var session = new AgentSession
            {
                Agent = new Agent
                {
                    Id = new AgentId(record.Id),
                    Name = record.Name,
                    ProfileId = record.ProfileId,
                    Persistent = record.Persistent,
                    CurrentTaskId = record.CurrentTaskId,
                    ServerId = record.ServerId,
                    SlotPriority = record.SlotPriority,
                    SpawnedBy = record.SpawnedBy is null
                        ? null
                        : new AgentId(record.SpawnedBy),
                    State = AgentState.Idle, // сирота: сброс в idle (§8.3)
                },
                Profile = profile,
                Conversation = conversation,
                ReasoningEffortOverride = record.ReasoningEffortOverride,
                MessageIds = new MessageIdState
                {
                    Next = Math.Max(
                        record.NextMessageId,
                        conversation.Count > 0 ? conversation.Max(m => m.Id) + 1 : 1),
                },
                LastReport = record.LastReport,
            };

            foreach (var message in _store.LoadInbox(record.Id))
            {
                session.Inbox.Enqueue(message);
            }

            // WorkDir пересчитывается детерминированно (путь — конвенция, §9.1);
            // если worktree на диске отсутствует — агент работает без него.
            if (session.Agent.CurrentTaskId is { } restoredTaskId && _gitWorkspace is not null)
            {
                var worktreePath = _gitWorkspace.GetWorktreePath(
                    restoredTaskId, session.Agent.Id.Value);
                session.WorkDir = Directory.Exists(worktreePath) ? worktreePath : null;
            }

            // Порядок спавна восстанавливается из record (W3-5): иначе после
            // рестарта у всех сессий SpawnOrder == 0 и переизбрание директора
            // (ReelectDirector) становится недетерминированным.
            session.SpawnOrder = record.SpawnOrder;
            _sessions[session.Agent.Id] = session;

            // D-6 (волна 4): восстановленный inbox должен быть обработан, а не
            // лежать мёртвым грузом до внешнего события. Wake безопасен и до
            // запуска wake-цикла: _wakeQueue — unbounded Channel, запись буферизуется.
            if (session.Inbox.Count > 0)
            {
                Wake(session.Agent.Id);
            }

            if (record.ProfileId == DefaultProfiles.Director)
            {
                lock (_directorLock)
                {
                    if (DirectorId is null)
                    {
                        DirectorId = session.Agent.Id;
                    }
                }
            }

            restored++;
        }

        // Счётчик спавна продолжает с макс. восстановленного порядка (W3-5):
        // новые спавны не получат «меньший» порядок, чем восстановленные.
        foreach (var session in _sessions.Values)
        {
            _spawnCounter = Math.Max(_spawnCounter, session.SpawnOrder);
        }

        return restored;
    }

    private (ILlmClient Client, string? Model, string ServerId, bool Vision) ResolveLlm(AgentSession session)
    {
        var pinned = session.Agent.ServerId ?? session.Profile.ServerId;
        var (endpoint, client) =
            _slots.ResolveWithEndpoint(pinned, session.Agent.SlotPriority, session.Agent.Id.Value);

        // CHAT_SLOTS (волна 1): честный фолбэк. Пиннутый endpoint упал/недоступен —
        // ход уходит на доступный. Событие slot.fallback пишется ТОЛЬКО при смене
        // LastServerId (иначе каждый ход при лежащем сервере засорял бы журнал):
        // первый фолбэк на X — событие; повторный фолбэк на тот же X — тишина;
        // смена цели фолбэка (X→Y) — снова событие.
        var previous = session.LastServerId;
        session.LastServerId = endpoint.Id;
        if (pinned is not null && endpoint.Id != pinned && previous != endpoint.Id)
        {
            _events.Append(new DomainEvent
            {
                Type = DomainEventTypes.SlotFallback,
                PayloadJson = JsonSerializer.Serialize(
                    new
                    {
                        agent = session.Agent.Id.Value,
                        pinned,
                        actual = endpoint.Id,
                    },
                    DomainJson.Options),
                Actor = Actors.System,
            });
        }

        // D-10 (волна 4): пустая модель (одномодельный сервер) — не отправляем.
        // CHAT_STYLE_EDGES (волна 2): endpoint.Id третьим элементом — цепляется
        // к assistant-сообщениям (пер-сообщенческая подпись «модель@слот»).
        // MULTIMODAL (волна 1): endpoint.Vision четвёртым — разрешает ли слот
        // картинки (прокидывается в AgentLoopRequest.AllowImages).
        return (
            client,
            string.IsNullOrWhiteSpace(endpoint.Model) ? null : endpoint.Model,
            endpoint.Id,
            endpoint.Vision);
    }

    /// <summary>
    /// Изменить приоритет агента на серверные слоты (горячо, DESIGN.md §5.2).
    /// Возвращает false, если агент не найден.
    /// </summary>
    public bool SetSlotPriority(AgentId id, int priority)
    {
        if (!_sessions.TryGetValue(id, out var session))
        {
            return false;
        }

        session.Agent.SlotPriority = priority;
        _store?.SaveState(ToRecord(session));
        SafeEvents.Invoke(SessionsChanged, OnEventError);
        return true;
    }

    /// <summary>
    /// Пиннинг чата на endpoint сервера (горячо, CHAT_SLOTS волна 1):
    /// null — авто (профильный ServerId либо любой доступный по приоритету).
    /// Валидация: endpoint должен быть в конфигурации (SlotManager.Endpoints) —
    /// иначе пиннинг вёл бы к постоянному тихому фолбэку. Write-through в
    /// state.json (поле ServerId в рекорде уже есть) + домен-событие.
    /// Возвращает false, если агент не найден.
    /// </summary>
    public bool SetServerPin(AgentId id, string? serverId)
    {
        if (!_sessions.TryGetValue(id, out var session))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(serverId) &&
            !_slots.Endpoints.Any(e => e.Id == serverId))
        {
            throw new InvalidOperationException(
                $"Endpoint '{serverId}' не найден в конфигурации серверов");
        }

        session.Agent.ServerId = string.IsNullOrWhiteSpace(serverId) ? null : serverId;
        _store?.SaveState(ToRecord(session));
        SafeEvents.Invoke(SessionsChanged, OnEventError);
        _events.Append(new DomainEvent
        {
            Type = DomainEventTypes.AgentServerPinned,
            PayloadJson = JsonSerializer.Serialize(
                new { agent = id.Value, serverId = session.Agent.ServerId },
                DomainJson.Options),
            Actor = Actors.System,
        });
        return true;
    }

    private IReadOnlyList<ToolDefinition> BuildToolDefinitions(AgentSession session)
    {
        var profile = session.Profile;
        var definitions = new List<ToolDefinition>();
        foreach (var definition in _tools.Definitions)
        {
            if (ToolPolicy.IsRegistryAllowed(profile, definition.Name))
            {
                definitions.Add(definition);
            }
        }

        // Терминальные тулзы — примитивы коммуникации: рекламируются всегда,
        // кроме явно запрещённых DeniedTools (AllowedTools их не фильтрует).
        foreach (var definition in TerminalTools.Definitions)
        {
            if (ToolPolicy.IsTerminalAllowed(profile, definition.Name))
            {
                definitions.Add(definition);
            }
        }

        return definitions;
    }

    /// <summary>Маршрутизация терминальных тулз (DESIGN.md §4.3, §7).</summary>
    private void RouteTerminal(AgentSession session, TerminalToolCalledEvent called)
    {
        var actor = Actors.Agent(session.Agent.Id.Value);
        switch (called.Name)
        {
            case TerminalTools.ReportDone:
                session.LastReport = ExtractString(called.ArgumentsJson, "result");
                _events.Append(new DomainEvent
                {
                    Type = DomainEventTypes.AgentReportDone,
                    PayloadJson = JsonSerializer.Serialize(
                        new { agent = session.Agent.Id.Value, report = session.LastReport },
                        DomainJson.Options),
                    Actor = actor,
                });
                if (session.Agent.CurrentTaskId is { } taskId)
                {
                    // W3-14: задачу могли закрыть, пока агент работал — report_done
                    // не должен ронять ход недопустимым переходом Done → Review.
                    // Отчёт всё равно остаётся в LastReport и событии выше.
                    var card = _kanban.Find(taskId);
                    if (card is not null &&
                        KanbanService.IsTransitionAllowed(card.Status, TaskStatus.Review))
                    {
                        // D-19 (волна 4): если у карточки нет исполнителя, отчитавшийся
                        // агент — фактический исполнитель; без назначения последующий
                        // approve упал бы с «нет исполнителя — мерджить нечего».
                        if (card.Assignee is null)
                        {
                            _kanban.Assign(taskId, session.Agent.Id, actor);
                        }

                        _kanban.Move(taskId, TaskStatus.Review, actor);
                    }
                }
                break;

            case TerminalTools.AskDirector:
                var question = ExtractString(called.ArgumentsJson, "question");
                if (question is null)
                {
                    break;
                }

                if (DirectorId is { } directorId && directorId != session.Agent.Id)
                {
                    EnqueueToAgent(directorId, new InboxMessage(question, actor, DateTimeOffset.UtcNow));
                    _events.Append(new DomainEvent
                    {
                        Type = DomainEventTypes.AgentAskedDirector,
                        PayloadJson = JsonSerializer.Serialize(
                            new { agent = session.Agent.Id.Value, question }, DomainJson.Options),
                        Actor = actor,
                    });
                }
                else
                {
                    // Сам агент — директор (или директора нет): вопрос человеку.
                    SafeEvents.Invoke(OnHumanAttention, question, OnEventError);
                    _events.Append(new DomainEvent
                    {
                        Type = DomainEventTypes.AgentNeedsHuman,
                        PayloadJson = JsonSerializer.Serialize(
                            new { agent = session.Agent.Id.Value, question }, DomainJson.Options),
                        Actor = actor,
                    });
                }
                break;

            case TerminalTools.SendMessage:
                var to = ExtractString(called.ArgumentsJson, "to");
                var text = ExtractString(called.ArgumentsJson, "text");
                if (to is null || text is null)
                {
                    break;
                }

                // M-11: пустой/пробельный reference не должен матчить первого
                // попавшегося агента — FindAgent("") → StartsWith("") истина для всех.
                if (string.IsNullOrWhiteSpace(to))
                {
                    break;
                }

                var target = FindAgent(to);
                if (target is null)
                {
                    break; // неизвестный получатель — молча пропускаем (инцидент позже)
                }

                EnqueueToAgent(
                    target.Agent.Id,
                    new InboxMessage(text, actor, DateTimeOffset.UtcNow));
                _events.Append(new DomainEvent
                {
                    Type = DomainEventTypes.AgentSentMessage,
                    PayloadJson = JsonSerializer.Serialize(
                        new { from = session.Agent.Id.Value, to = target.Agent.Id.Value, text },
                        DomainJson.Options),
                    Actor = actor,
                });
                break;
        }
    }

    /// <summary>
    /// Положить сообщение в inbox цели: под InboxGate (гонка с Send/dequeue),
    /// с персистентностью (иначе сообщение теряется при рестарте — в отличие
    /// от Send) и с пробуждением цели.
    /// </summary>
    private void EnqueueToAgent(AgentId target, InboxMessage message)
    {
        if (!_sessions.TryGetValue(target, out var session))
        {
            return; // получатель убит — сообщению некуда
        }

        lock (session.InboxGate)
        {
            session.Inbox.Enqueue(message);
            PersistInbox(session);
        }

        SafeEvents.Invoke(SessionsChanged, OnEventError);
        Wake(target);
    }

    /// <summary>Поиск агента по id (точному или префиксу) либо по имени.</summary>
    public AgentSession? FindAgent(string reference)
    {
        foreach (var session in _sessions.Values)
        {
            if (string.Equals(session.Agent.Id.Value, reference, StringComparison.OrdinalIgnoreCase)
                || string.Equals(session.Agent.Name, reference, StringComparison.OrdinalIgnoreCase))
            {
                return session;
            }
        }

        foreach (var session in _sessions.Values)
        {
            if (session.Agent.Id.Value.StartsWith(reference, StringComparison.OrdinalIgnoreCase))
            {
                return session;
            }
        }

        return null;
    }

    /// <summary>
    /// Минимальная компакция L1/L2/L3 (§16.5): бэкап → слоистый конвейер →
    /// перезапись разговора. Ошибки наружу не бросаются — компакция не ломает ход.
    /// </summary>
    private async Task MaybeCompactAsync(AgentSession session, CancellationToken cancellationToken)
    {
        if (_store is null || _compaction is null)
        {
            return;
        }

        var snapshot = session.ConversationSnapshot();
        // MULTIMODAL (волна 4): картинки учитываются в оценке токенов (иначе
        // «текст маленький, картинок много» никогда не триггерит компакцию).
        var imageTokens = _multimodal?.ImageTokenEstimate ?? 1024;
        if (ContextCompactor.EstimateTokens(snapshot, imageTokens) < _compaction.MaxEstimatedTokens)
        {
            return;
        }

        await CompactCoreAsync(session, cancellationToken);
    }

    /// <summary>
    /// Принудительная компакция для overflow-retry (DESIGN §16.1, волна 2, P2-5):
    /// сервер отказал с «context exceeded» — сжимаем разговор и повторяем ход.
    /// </summary>
    private Task<CompactionOutcome> ForceCompactAsync(AgentSession session, CancellationToken cancellationToken) =>
        _store is null || _compaction is null
            ? Task.FromResult(CompactionOutcome.NotConfigured)
            : CompactCoreAsync(session, cancellationToken);

    /// <summary>
    /// Ручная компакция из UI («Сжать контекст»). Занимает слот хода
    /// (TryBeginTurn): пока идёт компакция, RunTurnAsync вернёт Busy — цикл
    /// не мутирует разговор, пока сводка строится по снимку. Автоматическая
    /// компакция после хода (MaybeCompactAsync) от этого не зависит: она
    /// вызывается изнутри хода, когда слот уже занят этим же ходом.
    /// </summary>
    public Task<(bool Ok, string Message)> CompactNowAsync(AgentId agentId) =>
        CompactManualAsync(agentId, full: false);

    /// <summary>
    /// Ручная «суммаризовать весь контекст» из UI (QP-паттерн): тот же слоистый
    /// конвейер, но граница — конец разговора: вся история после system уходит
    /// в слои, в чате остаётся только system-промпт с блоком слоёв.
    /// MinMessagesToCompact не применяется — режим явный.
    /// </summary>
    public Task<(bool Ok, string Message)> CompactAllNowAsync(AgentId agentId) =>
        CompactManualAsync(agentId, full: true);

    private async Task<(bool Ok, string Message)> CompactManualAsync(AgentId agentId, bool full)
    {
        if (_store is null || _compaction is null)
        {
            return (false, "Компакция не настроена");
        }

        var session = FindSession(agentId);
        if (session is null)
        {
            return (false, "Агент не найден");
        }

        if (!session.TryBeginTurn())
        {
            return (false, "Агент занят: компакция возможна в простое (иначе — автоматически после хода)");
        }

        try
        {
            var outcome = await CompactCoreAsync(session, CancellationToken.None, full);
            return outcome switch
            {
                CompactionOutcome.Compacted => (true, full
                    ? "Весь контекст суммаризован: сводка сохранена в слои памяти"
                    : "Разговор сжат: сводка сохранена в слои памяти"),
                CompactionOutcome.NothingToCompact => (false, full
                    ? "Сжимать нечего: в разговоре нет сообщений после system"
                    : "Сжимать нечего: разговор короче порога"),
                CompactionOutcome.Failed => (false, "Компакция не удалась: история цела, см. журнал"),
                _ => (false, "Компакция не настроена"),
            };
        }
        finally
        {
            session.EndTurn();
        }
    }

    private async Task<CompactionOutcome> CompactCoreAsync(
        AgentSession session,
        CancellationToken cancellationToken,
        bool full = false)
    {
        if (_store is null || _compaction is null)
        {
            return CompactionOutcome.NotConfigured;
        }

        var agentId = session.Agent.Id.Value;
        session.SetCompacting(true);
        session.CompactionStage = full ? "Суммаризация всего контекста" : "Суммаризация";
        session.CompactionPreview = "";
        RaiseCompactionChanged(session.Agent.Id);

        // Превью стрима (паттерн QP CompactionPreview): сводка сегмента печатается
        // в UI по мере генерации; троттлинг ~100 мс, чтобы не топить circuit.
        var lastRaise = DateTime.MinValue;
        void OnSummaryDelta(string? delta)
        {
            session.CompactionPreview = (session.CompactionPreview ?? "") + delta;
            var now = DateTime.UtcNow;
            if (now - lastRaise < TimeSpan.FromMilliseconds(100))
            {
                return;
            }

            lastRaise = now;
            RaiseCompactionChanged(session.Agent.Id);
        }

        // Конвейер делает до двух LLM-вызовов: сводка сегмента, затем слияние
        // старых слоёв. Превью стримим только сводку — слияние короткое и
        // служебное; для него достаточно стадии.
        var summarizeCall = 0;
        try
        {
            var layers = _store.LoadLayers(agentId) ?? new AgentLayers();
            var result = await _compactor.CompactAsync(
                session.ConversationSnapshot().ToList(),
                layers,
                session.Profile.SystemPrompt,
                (prompt, ct) =>
                {
                    summarizeCall++;
                    if (summarizeCall == 1)
                    {
                        return SummarizeAsync(session, prompt, ct, OnSummaryDelta);
                    }

                    session.CompactionStage = "Объединение слоёв";
                    session.CompactionPreview = null;
                    RaiseCompactionChanged(session.Agent.Id);
                    return SummarizeAsync(session, prompt, ct);
                },
                _compaction,
                full,
                cancellationToken);
            if (result is null)
            {
                return CompactionOutcome.NothingToCompact;
            }

            // Без бэкапа не сжимаем (§16.5).
            _store.BackupHistory(agentId);
            _store.SaveLayers(agentId, result.Layers);

            // In-place замена разговора (ссылки на список остаются валидными) —
            // под ConversationGate: читатели берут снимки (волна 2, P1-3).
            lock (session.ConversationGate)
            {
                session.Conversation.Clear();
                foreach (var message in result.Conversation)
                {
                    session.Conversation.Add(message);
                }
            }

            _store.SaveHistory(agentId, session.ConversationSnapshot());
            session.LastCompactedAt = DateTimeOffset.UtcNow;
            session.CompactionCount++;
            _events.Append(new DomainEvent
            {
                Type = DomainEventTypes.ContextCompacted,
                PayloadJson = JsonSerializer.Serialize(new { agent = agentId }, DomainJson.Options),
                Actor = Actors.System,
            });
            return CompactionOutcome.Compacted;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Ошибка компакции — не ломаем ход (бэкап/история целы, §16.5).
            return CompactionOutcome.Failed;
        }
        finally
        {
            session.SetCompacting(false);
            session.CompactionStage = null;
            session.CompactionPreview = null;
            RaiseCompactionChanged(session.Agent.Id);
        }
    }

    private void RaiseCompactionChanged(AgentId agentId)
    {
        try
        {
            CompactionChanged?.Invoke(agentId);
        }
        catch (Exception)
        {
            // Подписчик UI упал — компакция продолжается (культура D-8).
        }
    }

    // — Хирургия истории (QP-паттерны: правка / откат / реролл) ——————————

    /// <summary>
    /// Оверрайд усилия размышления сессии (QP: комбо у ввода, write-through).
    /// Null — значение из профиля. Действует со следующего хода.
    /// </summary>
    public void SetReasoningEffort(AgentId agentId, string? effort)
    {
        var session = FindSession(agentId);
        if (session is null)
        {
            return;
        }

        session.ReasoningEffortOverride = effort;
        _store?.SaveState(ToRecord(session));
    }

    /// <summary>
    /// Правка сообщения (QP EditMessageWindow): человек правит контент и мысли.
    /// Только когда агент не в ходе (иначе цикл мутирует разговор параллельно).
    /// ID не переиспользуются (§16.16) — правка не трогает структуру.
    /// </summary>
    public bool EditMessage(AgentId agentId, int messageId, string content, string? reasoning)
    {
        var session = FindSession(agentId);
        if (session is null || session.Running)
        {
            return false;
        }

        lock (session.ConversationGate)
        {
            var message = session.Conversation.FirstOrDefault(m => m.Id == messageId);
            if (message is null)
            {
                return false;
            }

            message.Content = content;
            message.Reasoning = string.IsNullOrWhiteSpace(reasoning) ? null : reasoning;
        }

        _store?.SaveHistory(agentId.Value, session.ConversationSnapshot());
        return true;
    }

    /// <summary>
    /// Откат от сообщения (QP ChatLog.RemoveFrom): удалить сообщение и всё после.
    /// Группа tool_calls не рвётся: если цель — tool-ответ, откат идёт до
    /// assistant-сообщения, чьи вызовы он закрывает (иначе в разговоре остались
    /// висячие tool_calls — сервер отклонит). System не удаляется. ID счётчик
    /// не откатывается (§16.16: ID не переиспользуются).
    /// </summary>
    public bool TruncateFrom(AgentId agentId, int messageId)
    {
        var session = FindSession(agentId);
        if (session is null || session.Running)
        {
            return false;
        }

        lock (session.ConversationGate)
        {
            var index = session.Conversation.FindIndex(m => m.Id == messageId);
            if (index < 0)
            {
                return false;
            }

            // Хвост не может начинаться с tool-ответа — поднимаемся к владельцу
            // группы вызовов.
            while (index > 0 && session.Conversation[index].Role == ChatRole.Tool)
            {
                index--;
            }

            // System — основание разговора, не удаляется (инвариант QP ChatLog).
            if (index == 0 && session.Conversation[0].Role == ChatRole.System)
            {
                return false;
            }

            session.Conversation.RemoveRange(index, session.Conversation.Count - index);
        }

        _store?.SaveHistory(agentId.Value, session.ConversationSnapshot());
        return true;
    }

    /// <summary>
    /// Реролл последнего assistant-сообщения (QP: rollback + regenerate):
    /// срезать его (и всё после) и провести ход по текущему разговору.
    /// </summary>
    public async Task<(bool Ok, string Message)> RerollLastAsync(AgentId agentId)
    {
        var session = FindSession(agentId);
        if (session is null)
        {
            return (false, "Агент не найден");
        }

        if (session.Running)
        {
            return (false, "Агент занят: реролл возможен в простое");
        }

        int targetId;
        int removedCount;
        lock (session.ConversationGate)
        {
            var index = -1;
            for (var i = session.Conversation.Count - 1; i >= 0; i--)
            {
                if (session.Conversation[i].Role == ChatRole.Assistant)
                {
                    index = i;
                    break;
                }
            }

            if (index < 0)
            {
                return (false, "Нет assistant-сообщения для реролла");
            }

            targetId = session.Conversation[index].Id;
            removedCount = session.Conversation.Count - index;
        }

        if (!TruncateFrom(agentId, targetId))
        {
            return (false, "Откат не выполнен: агент занят или сообщение не найдено");
        }

        var outcome = await ContinueTurnAsync(agentId);
        if (outcome.Error is not null)
        {
            return (false, $"Реролл: ход завершился ошибкой: {outcome.Error}");
        }

        // Честность: если после ответа человек успел написать сообщение,
        // оно срезается вместе с ответом — статус должен это говорить.
        return removedCount > 1
            ? (true,
                $"Реролл выполнен: срезано {removedCount} сообщений (ответ и всё после него), сгенерировано заново")
            : (true, "Реролл выполнен: сообщение сгенерировано заново");
    }

    /// <summary>
    /// Одиночный LLM-вызов для сервисных нужд (суммаризация компакции).
    /// <paramref name="onDelta"/> — стриминг текста наружу (живое превью UI);
    /// вызывается на каждый контент-чанк, исключения глотать не нужно.
    /// </summary>
    private async Task<string> SummarizeAsync(
        AgentSession session,
        string prompt,
        CancellationToken cancellationToken,
        Action<string?>? onDelta = null)
    {
        // Служебный вызов (суммаризация компакции): id слота не нужен —
        // сообщение не пришивается к истории агента. Vision не нужен — промпт
        // суммаризации текстовый (вложений нет).
        var (client, model, _, _) = ResolveLlm(session);
        var request = new LlmRequest
        {
            Messages = [new ChatMessage { Role = ChatRole.User, Content = prompt }],
            Model = model,
            Temperature = session.Profile.Limits.Temperature,
            MaxTokens = 2048,
        };

        var text = new StringBuilder();
        await foreach (var chunk in client.StreamAsync(request, cancellationToken))
        {
            if (chunk.Kind == LlmChunkKind.ContentDelta)
            {
                text.Append(chunk.Text);
                onDelta?.Invoke(chunk.Text);
            }
        }

        return text.ToString();
    }

    private static AgentStateRecord ToRecord(AgentSession session) => new()
    {
        Id = session.Agent.Id.Value,
        Name = session.Agent.Name,
        ProfileId = session.Agent.ProfileId,
        Persistent = session.Agent.Persistent,
        CurrentTaskId = session.Agent.CurrentTaskId,
        ServerId = session.Agent.ServerId,
        SlotPriority = session.Agent.SlotPriority,
        ReasoningEffortOverride = session.ReasoningEffortOverride,
        SpawnedBy = session.Agent.SpawnedBy?.Value,
        State = session.Agent.State,
        SpawnOrder = session.SpawnOrder,
        NextMessageId = session.MessageIds.Next,
        LastReport = session.LastReport,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private static string? ExtractString(string argumentsJson, string property)
    {
        try
        {
            using var document = JsonDocument.Parse(
                string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty(property, out var value)
                   && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}