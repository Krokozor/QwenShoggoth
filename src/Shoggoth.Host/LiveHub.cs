using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Todo;

namespace Shoggoth.Host;

/// <summary>Вопрос агента человеку (ask_director без директора) — для баннера UI.</summary>
public sealed record AttentionItem(string Question, DateTimeOffset At, bool Dismissed);

/// <summary>
/// Тулз, исполняющийся прямо сейчас (TOOL_VISIBILITY волна 3): имя, аргументы,
/// живой вывод (чанки ToolOutputEvent) и момент старта (таймер UI).
/// </summary>
public sealed record LiveTool(string Name, string? ArgumentsJson, string Output, DateTimeOffset StartedAt);

/// <summary>
/// Хаб live-обновлений UI (DESIGN.md §10): агрегирует события канбана, супервайзера
/// и ходов агентов; компоненты подписываются на <see cref="Changed"/> и перерисовываются
/// (InvokeAsync(StateHasChanged) — события приходят из фоновых потоков wake-цикла).
/// Видимость отказов (P0): вопросы агентов человеку копятся в <see cref="Attention"/>
/// и показываются баннером, а не теряются.
/// </summary>
public sealed class LiveHub : IDisposable
{
    private const int RecentEventsCap = 50;
    private const int AttentionCap = 20;

    private readonly object _gate = new();
    private readonly Dictionary<AgentId, List<AgentEvent>> _recent = new();
    private readonly Dictionary<AgentId, StreamState> _streams = new();
    private readonly Dictionary<AgentId, DateTime> _lastStreamRaise = new();
    private readonly List<AttentionItem> _attention = new();
    private readonly AgentSupervisor _supervisor;
    private readonly KanbanService _kanban;
    private readonly TodoService _todos;

    public event Action? Changed;

    /// <summary>Появился/скрыт вопрос агенту человеку.</summary>
    public event Action? AttentionChanged;

    /// <summary>Пришёл фрагмент стрима (токен/размышление) — для живого чата.</summary>
    public event Action<AgentId>? StreamChanged;

    /// <summary>Троттлинг живого стрима: не чаще раза в 100 мс на агента.</summary>
    private static readonly TimeSpan StreamThrottle = TimeSpan.FromMilliseconds(100);

    private sealed class StreamState
    {
        public System.Text.StringBuilder Content { get; } = new();
        public System.Text.StringBuilder Reasoning { get; } = new();

        // ── Живой тулз (TOOL_VISIBILITY волна 3) ─────────────────────────────
        // Ставится на ToolCallStarted, снимается на ToolCallFinished; живёт
        // в буфере хода: чистится вместе с ним на завершении хода (W3-1).

        public string? CurrentToolName { get; set; }
        public string? CurrentToolArgs { get; set; }

        /// <summary>Живой вывод текущего тулза (чанки ToolOutputEvent).</summary>
        public System.Text.StringBuilder ToolOutput { get; } = new();

        /// <summary>Момент старта текущего тулза (таймер UI).</summary>
        public DateTimeOffset? ToolStartedAt { get; set; }
    }

    public LiveHub(AgentSupervisor supervisor, KanbanService kanban, TodoService todos)
    {
        _supervisor = supervisor;
        _kanban = kanban;
        _todos = todos;
        _supervisor.OnAgentEvent += OnAgentEvent;
        _supervisor.SessionsChanged += OnSessionsChanged;
        _supervisor.OnHumanAttention += OnHumanAttention;
        _supervisor.TurnEnded += OnTurnEnded;
        _supervisor.CompactionChanged += OnCompactionChanged;
        _kanban.Changed += RaiseChanged;
        // TODO-план агента изменился (тулза или правка человека) — страницы
        // перерисовываются и перечитывают план (AGENT_TODO.md).
        _todos.Changed += OnTodoChanged;
    }

    private void OnTodoChanged(AgentId agentId) => RaiseChanged();

    /// <summary>
    /// Компакция контекста: старт/превью/конец — страницы перерисовываются
    /// (панель «сжатие…», баннер «история сжата»). Троттлинг превью — на
    /// стороне супервайзера (~100 мс), здесь только ретрансляция.
    /// </summary>
    private void OnCompactionChanged(AgentId agentId) => RaiseChanged();

    private void OnTurnEnded(AgentId agentId)
    {
        // W3-1: ход завершился любым исходом — чистим live-буфер. Ход, упавший
        // с исключением или отменённый, не эмитит AgentDone/Error, и буфер иначе
        // прилипал бы к UI и дописывался следующим ходом.
        ClearStream(agentId);
        RaiseChanged();
    }

    private void OnSessionsChanged()
    {
        PruneDeadAgents();
        RaiseChanged();
    }

    /// <summary>
    /// Убрать буферы агентов, которых больше нет в сессиях (убиты): иначе
    /// _recent/_streams/_lastStreamRaise растут всю жизнь процесса.
    /// </summary>
    private void PruneDeadAgents()
    {
        lock (_gate)
        {
            var alive = new HashSet<AgentId>(_supervisor.Sessions.Select(s => s.Agent.Id));

            foreach (var key in _recent.Keys.ToList())
            {
                if (!alive.Contains(key))
                {
                    _recent.Remove(key);
                }
            }

            foreach (var key in _streams.Keys.ToList())
            {
                if (!alive.Contains(key))
                {
                    _streams.Remove(key);
                }
            }

            foreach (var key in _lastStreamRaise.Keys.ToList())
            {
                if (!alive.Contains(key))
                {
                    _lastStreamRaise.Remove(key);
                }
            }
        }
    }

    private void OnHumanAttention(string question)
    {
        lock (_gate)
        {
            _attention.Add(new AttentionItem(question, DateTimeOffset.UtcNow, false));
            if (_attention.Count > AttentionCap)
            {
                _attention.RemoveAt(0);
            }
        }

        RaiseChanged();
        AttentionChanged?.Invoke();
    }

    /// <summary>Вопросы агентов человеку (неотклонённые — для баннера).</summary>
    public IReadOnlyList<AttentionItem> Attention
    {
        get { lock (_gate) return _attention.ToList(); }
    }

    public void DismissAttention(DateTimeOffset at)
    {
        lock (_gate)
        {
            // W3-11: dismiss по метке времени (стабильный идентификатор) — индекс
            // съезжает при переполнении капа (RemoveAt(0)), и ✕ из старого рендера
            // dismiss-ил бы не тот вопрос.
            for (var i = 0; i < _attention.Count; i++)
            {
                if (_attention[i].At == at)
                {
                    _attention[i] = _attention[i] with { Dismissed = true };
                    break;
                }
            }
        }

        AttentionChanged?.Invoke();
    }

    public void ClearAttention()
    {
        lock (_gate)
        {
            _attention.Clear();
        }

        AttentionChanged?.Invoke();
    }

    private void OnAgentEvent(AgentId agentId, AgentEvent agentEvent)
    {
        // Расход на генерацию слишком шумный для ленты — суммарное видно в списке.
        if (agentEvent is TokenUsageEvent)
        {
            return;
        }

        // Живой стрим: токены и размышления копятся в буфер хода (UI_PLAN §A3).
        switch (agentEvent)
        {
            case TokenEvent token:
                AppendStream(agentId, token.Text, reasoning: false);
                break;
            case ReasoningEvent reasoning:
                AppendStream(agentId, reasoning.Text, reasoning: true);
                break;
            case ToolCallStartedEvent started:
                // Живой статус тулза (паттерн QP TurnViewViewModel.OnToolStarted:
                // пузырёк «выполняется...» с момента старта). Волна 3: имя +
                // аргументы + момент старта (таймер) — данные уже в событии.
                SetCurrentTool(agentId, started.Name, started.ArgumentsJson);
                break;
            case ToolOutputEvent output:
                // Живая консоль (волна 3): чанки вывода текущего тулза.
                AppendToolOutput(agentId, output.Chunk);
                break;
            case ToolCallFinishedEvent:
                ClearCurrentTool(agentId);
                break;
            case AgentDoneEvent or AgentErrorEvent:
                // Ход закончился: буфер очищается — финал уже в истории разговора.
                ClearStream(agentId);
                break;
        }

        lock (_gate)
        {
            // Токены/размышления в ленту событий не кладём — они живут в стриме.
            // Чанки живого вывода тулза (волна 3) — тем более: кольцо на 50
            // событий заполнилось бы одним болтливым shell-вызовом.
            if (agentEvent is TokenEvent or ReasoningEvent or ToolOutputEvent)
            {
                return;
            }

            if (!_recent.TryGetValue(agentId, out var list))
            {
                _recent[agentId] = list = [];
            }

            list.Add(agentEvent);
            if (list.Count > RecentEventsCap)
            {
                list.RemoveAt(0);
            }
        }

        RaiseChanged();
    }

    private void AppendStream(AgentId agentId, string text, bool reasoning)
    {
        StreamState? state;
        lock (_gate)
        {
            state = GetOrCreateStream(agentId);
            (reasoning ? state.Reasoning : state.Content).Append(text);

            if (!TryThrottleStreamRaise(agentId))
            {
                return;
            }
        }

        StreamChanged?.Invoke(agentId);
    }

    /// <summary>
    /// Чанк живого вывода тулза (TOOL_VISIBILITY волна 3): копится в буфере
    /// хода, перерисовка — под тем же троттлингом, что и токен-стрим.
    /// </summary>
    private void AppendToolOutput(AgentId agentId, string chunk)
    {
        StreamState? state;
        lock (_gate)
        {
            state = GetOrCreateStream(agentId);
            state.ToolOutput.Append(chunk);

            if (!TryThrottleStreamRaise(agentId))
            {
                return;
            }
        }

        StreamChanged?.Invoke(agentId);
    }

    private StreamState GetOrCreateStream(AgentId agentId)
    {
        if (!_streams.TryGetValue(agentId, out var state) || state is null)
        {
            state = new StreamState();
            _streams[agentId] = state;
        }

        return state;
    }

    /// <summary>Троттлинг: true — пора поднять StreamChanged (не чаще раз в StreamThrottle на агента).</summary>
    private bool TryThrottleStreamRaise(AgentId agentId)
    {
        var now = DateTime.UtcNow;
        if (_lastStreamRaise.TryGetValue(agentId, out var last)
            && now - last < StreamThrottle)
        {
            return false;
        }

        _lastStreamRaise[agentId] = now;
        return true;
    }

    private void ClearStream(AgentId agentId)
    {
        lock (_gate)
        {
            _streams.Remove(agentId);
        }
    }

    /// <summary>
    /// Пометить тулз исполняющимся: имя + аргументы + момент старта (таймер),
    /// живой вывод обнуляется (предыдущий тулз уже отчитался). Буфер хода мог
    /// не существовать (тулз без предшествующего текста) — создаём.
    /// Отдельного StreamChanged не эмитим: OnAgentEvent в любом случае
    /// поднимает Changed (перерисовка страниц уже есть).
    /// </summary>
    private void SetCurrentTool(AgentId agentId, string toolName, string? argumentsJson)
    {
        lock (_gate)
        {
            var state = GetOrCreateStream(agentId);
            state.CurrentToolName = toolName;
            state.CurrentToolArgs = argumentsJson;
            state.ToolOutput.Clear();
            state.ToolStartedAt = DateTimeOffset.UtcNow;
        }
    }

    private void ClearCurrentTool(AgentId agentId)
    {
        lock (_gate)
        {
            if (_streams.TryGetValue(agentId, out var state) && state is not null)
            {
                state.CurrentToolName = null;
                state.CurrentToolArgs = null;
                state.ToolOutput.Clear();
                state.ToolStartedAt = null;
            }
        }
    }

    /// <summary>
    /// Тулз, исполняющийся прямо сейчас в живом ходе агента (null — тулз не
    /// исполняется): имя, аргументы, живой вывод, момент старта. Живой статус
    /// в чате — терминальный пузырёк «→ имя … выполняется».
    /// </summary>
    public LiveTool? GetCurrentTool(AgentId agentId)
    {
        lock (_gate)
        {
            if (!_streams.TryGetValue(agentId, out var state)
                || state?.CurrentToolName is not { } name)
            {
                return null;
            }

            return new LiveTool(
                name,
                state.CurrentToolArgs,
                state.ToolOutput.ToString(),
                state.ToolStartedAt ?? DateTimeOffset.UtcNow);
        }
    }

    /// <summary>
    /// Живой стрим текущего хода агента (null — ход не идёт / только что закончился).
    /// </summary>
    public (string Content, string Reasoning)? GetStream(AgentId agentId)
    {
        lock (_gate)
        {
            return _streams.TryGetValue(agentId, out var state)
                ? (state.Content.ToString(), state.Reasoning.ToString())
                : null;
        }
    }

    /// <summary>Последние события агента (кольцевой буфер, без токенов).</summary>
    public IReadOnlyList<AgentEvent> RecentEvents(AgentId agentId)
    {
        lock (_gate)
        {
            return _recent.TryGetValue(agentId, out var list)
                ? list.ToList()
                : [];
        }
    }

    private void RaiseChanged() => Changed?.Invoke();

    public void Dispose()
    {
        _supervisor.OnAgentEvent -= OnAgentEvent;
        _supervisor.SessionsChanged -= OnSessionsChanged;
        _supervisor.OnHumanAttention -= OnHumanAttention;
        _supervisor.TurnEnded -= OnTurnEnded;
        _supervisor.CompactionChanged -= OnCompactionChanged;
        _kanban.Changed -= RaiseChanged;
        _todos.Changed -= OnTodoChanged;
    }
}