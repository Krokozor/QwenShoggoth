namespace Shoggoth.Core.Runtime;

/// <summary>
/// Связь агент→агент (CHAT_STYLE_EDGES волна 4): кто кому отправил сообщение.
/// </summary>
/// <param name="FromAgentId">Id агента-отправителя.</param>
/// <param name="ToAgentId">Id агента-получателя.</param>
/// <param name="LastAt">Момент последней отправки (дедупликация по паре).</param>
public sealed record AgentLink(string FromAgentId, string ToAgentId, DateTimeOffset LastAt);

/// <summary>
/// Поточные связи агентов для рёбер-потоков графа /workspace
/// (CHAT_STYLE_EDGES волна 4, открытый вопрос №1 WORKSPACE_V2: рёбра —
/// иерархия спавна И поток сообщений). Иерархия персистится в state.json
/// (SpawnedBy), а поток — живёт в памяти: граф — эфемерная визуализация,
/// история сообщений персистится в inbox.jsonl и не требует дублей здесь.
///
/// Пишется из AgentSupervisor.Send (единственная точка входа межагентной
/// почты, DESIGN §7): отправитель «agent:{id}» → запись связи. Читаются
/// Workspace.razor (data-flow-in/data-flow-fresh на нодах → workspace.js
/// рисует тонкие рёбра; свежие — пульс).
///
/// Поточная безопасность: lock на запись/чтение (Send приходит из wake-
/// потоков и тулз-контекстов). Кап — от разрастания на долгоживущем хосте.
/// </summary>
public sealed class AgentLinkTracker
{
    private const int Cap = 500;

    private readonly object _gate = new();
    private readonly List<AgentLink> _links = [];

    /// <summary>
    /// Записать связь from→to: существующая пара обновляется (LastAt),
    /// новая добавляется. Пустые id и self-link игнорируются.
    /// </summary>
    public void Record(string fromAgentId, string toAgentId, DateTimeOffset at)
    {
        if (string.IsNullOrEmpty(fromAgentId) || string.IsNullOrEmpty(toAgentId)
            || fromAgentId == toAgentId)
        {
            return;
        }

        lock (_gate)
        {
            var index = _links.FindIndex(
                l => l.FromAgentId == fromAgentId && l.ToAgentId == toAgentId);
            if (index >= 0)
            {
                _links[index] = _links[index] with { LastAt = at };
            }
            else
            {
                _links.Add(new AgentLink(fromAgentId, toAgentId, at));
            }

            if (_links.Count > Cap)
            {
                // Вытесняем старейшую по LastAt (свежие связи важнее).
                var oldest = 0;
                for (var i = 1; i < _links.Count; i++)
                {
                    if (_links[i].LastAt < _links[oldest].LastAt)
                    {
                        oldest = i;
                    }
                }

                _links.RemoveAt(oldest);
            }
        }
    }

    /// <summary>Снимок всех связей (порядок записи).</summary>
    public IReadOnlyList<AgentLink> List()
    {
        lock (_gate)
        {
            return _links.ToList();
        }
    }

    /// <summary>
    /// Свежие связи (LastAt в окне от now) — для пульса «щупальце дёргается,
    /// когда рой передаёт мысль» (workspace.js: .ws-edge-fresh).
    /// </summary>
    public IReadOnlyList<AgentLink> Fresh(TimeSpan window, DateTimeOffset now)
    {
        lock (_gate)
        {
            return _links.Where(l => now - l.LastAt <= window && now - l.LastAt >= TimeSpan.Zero).ToList();
        }
    }
}