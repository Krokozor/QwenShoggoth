using System.Collections.Concurrent;
using Shoggoth.Core.Agents;

namespace Shoggoth.Host;

/// <summary>
/// CHAT_VISUALS волна 4: серверные счётчики профайлера чата. Страница чата
/// (AgentChat.NoteRender) репортит сюда hub-события и время рендера; виджет
/// «Чат» на релсе workspace читает снимок (Components/Rail/ChatProfilerWidget).
///
/// Синглтон — живёт сколько хост; счётчики per-agent. Без блокировок сверх
/// ConcurrentDictionary: репортёры — разные circuit'ы страниц чата, читатель —
/// рендер workspace; потерянные/перетёкшие инкременты косметичны.
/// </summary>
public sealed class ChatProfilerService
{
    private readonly ConcurrentDictionary<AgentId, Counters> _counters = new();

    /// <summary>Отчёт страницы чата: одно hub-событие = одно измерение рендера.</summary>
    public void NoteRender(AgentId agentId, long elapsedMs)
    {
        _counters.AddOrUpdate(
            agentId,
            _ => new Counters(1, elapsedMs, elapsedMs),
            (_, old) => new Counters(old.Events + 1, elapsedMs, Math.Max(old.MaxMs, elapsedMs)));
    }

    /// <summary>Снимок для виджета: id агента → счётчики.</summary>
    public IReadOnlyDictionary<AgentId, Counters> Snapshot() => _counters;

    public sealed record Counters(int Events, long LastMs, long MaxMs);
}