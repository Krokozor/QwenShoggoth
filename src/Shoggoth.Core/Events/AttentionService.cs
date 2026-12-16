using System.Text.Json;
using Shoggoth.Core.Board;
using Shoggoth.Core.Notifications;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Storage;

namespace Shoggoth.Core.Events;

/// <summary>Вид сигнала внимания (USER_ATTENTION).</summary>
public enum AttentionSignalKind
{
    /// <summary>Агент закончил ход и дал финальный ответ (agent.final_report).</summary>
    FinalReport,

    /// <summary>Агент задал вопрос человеку (decision.asked) — ждёт ответа.</summary>
    Question,

    /// <summary>Ход агента упал с ошибкой (agent.turn_failed).</summary>
    Failure,
}

/// <summary>Элемент внимания: «агент X в момент T сказал/спросил Y».</summary>
public sealed record AttentionItem(
    string AgentId,
    AttentionSignalKind Kind,
    DateTimeOffset Ts,
    string Snippet);

/// <summary>
/// Кольцевой буфер сигналов внимания (USER_ATTENTION, волна 1): хук на
/// agent.final_report и decision.asked; UI (маркер ноды, колокольчик) читает
/// <see cref="Items"/> и сверяет с seen-состоянием браузера. Буфер не
/// персистится сам — при старте <see cref="Restore"/> накатывает историю из
/// журнала событий (events.jsonl append-only, переживает рестарт хоста).
/// </summary>
public sealed class AttentionService
{
    /// <summary>Размер кольцевой буфера: хвост, а не архив.</summary>
    public const int Cap = 50;

    private const int SnippetMax = 140;

    private readonly object _gate = new();
    private readonly List<AttentionItem> _items = [];

    /// <summary>Подписчики (UI-хаб) — на новое значение буфера.</summary>
    public event Action? Changed;

    public IReadOnlyList<AttentionItem> Items
    {
        get { lock (_gate) return _items.ToArray(); }
    }

    /// <summary>Глобальный сервис нотификаций (NOTIFICATIONS.md): живые сигналы
    /// внимания зеркалятся сюда (панель уведомлений). Опционально — если не
    /// задан, зеркалирования нет (поведение как раньше).</summary>
    public NotificationService? Notifications { get; set; }

    /// <summary>Резолвит отображаемые данные агента (имя, цвет профиля) для
    /// зеркалирования в нотификации. Опционально: если не задан или агент не
    /// найден — source = id агента, цвет = null (UI возьмёт цвет важности).
    /// Ставится композиционным корнем (захватывает супервайзер проекта).</summary>
    public Func<string, (string Source, string? Color)?>? DisplayResolver { get; set; }

    /// <summary>Записать сигнал (живой путь: хуки супервайзера/канбана).</summary>
    /// <param name="timestamp">Время записанного события журнала; по умолчанию «сейчас».
    /// Живой путь обязан передавать Ts события: клиент сверяет его с seen-меткой,
    /// а восстановление берёт время из журнала — расхождение в 1 мс переворачивало
    /// «непрочитано» (issue #51).</param>
    public void Record(string agentId, AttentionSignalKind kind, string text, DateTimeOffset? timestamp = null)
        => Add(agentId, kind, timestamp ?? DateTimeOffset.UtcNow, text, notify: true);

    /// <summary>
    /// Восстановить буфер из журнала при старте: те же два типа событий, что
    /// и живой путь. Уведомление не поднимаем — подписчиков ещё нет, а
    /// порядок и время берутся из журнала (Ts события, не «сейчас»).
    /// </summary>
    public void Restore(IEventLog events)
    {
        foreach (var ev in events.Read())
        {
            try
            {
                switch (ev.Type)
                {
                    case DomainEventTypes.AgentFinalReport:
                    {
                        var p = JsonSerializer.Deserialize<FinalReportPayload>(
                            ev.PayloadJson, DomainJson.Options);
                        // Решение «показывать ли сигнал» хранится в самом событии
                        // (issue #51): restore не может вычислить его заново — к
                        // моменту восстановления состояние потомков уже другое.
                        // Старые записи без поля signal показываются как раньше.
                        if (p?.Agent is { } agent && p.Signal != false)
                        {
                            Add(agent, AttentionSignalKind.FinalReport, ev.Timestamp, p.Report ?? "", notify: false);
                        }

                        break;
                    }
                    case DomainEventTypes.DecisionAsked:
                    {
                        var d = JsonSerializer.Deserialize<HumanDecision>(
                            ev.PayloadJson, DomainJson.Options);
                        if (d is not null)
                        {
                            var snippet = d.Request?.Questions is { Length: > 0 } qs ? qs[0].Question : "";
                            Add(d.Agent, AttentionSignalKind.Question, ev.Timestamp, snippet, notify: false);
                        }

                        break;
                    }
                    case DomainEventTypes.AgentTurnFailed:
                    {
                        var p = JsonSerializer.Deserialize<TurnFailedPayload>(
                            ev.PayloadJson, DomainJson.Options);
                        if (p?.Agent is { } agent)
                        {
                            Add(agent, AttentionSignalKind.Failure, ev.Timestamp,
                                p.Error ?? "", notify: false);
                        }

                        break;
                    }
                }
            }
            catch (JsonException)
            {
                // Частично записанная строка журнала не должна ронять восстановление.
            }
        }
    }

    private void Add(string agentId, AttentionSignalKind kind, DateTimeOffset ts, string text, bool notify)
    {
        var snippet = Snippet(text);
        lock (_gate)
        {
            _items.Add(new AttentionItem(agentId, kind, ts, snippet));
            if (_items.Count > Cap)
            {
                _items.RemoveAt(0);
            }
        }

        if (notify)
        {
            Changed?.Invoke();
            MirrorToNotifications(agentId, kind, snippet);
        }
    }

    /// <summary>NOTIFICATIONS.md: живой сигнал внимания — в глобальную панель
    /// уведомлений. Маппинг важности: FinalReport → Info, Question → Warning,
    /// Failure → Error. Source/цвет — через <see cref="DisplayResolver"/> (имя
    /// агента, цвет профиля); фолбэк — id агента и цвет важности. Только живой
    /// путь (<see cref="Restore"/> зовёт Add с notify: false — история не засоряет
    /// панель при рестарте).</summary>
    private void MirrorToNotifications(string agentId, AttentionSignalKind kind, string snippet)
    {
        if (Notifications is null)
        {
            return;
        }

        try
        {
            var (source, color) = DisplayResolver?.Invoke(agentId) ?? (agentId, null);
            var severity = kind switch
            {
                AttentionSignalKind.Question => NotificationSeverity.Warning,
                AttentionSignalKind.Failure => NotificationSeverity.Error,
                _ => NotificationSeverity.Info,
            };
            Notifications.Post(source, severity, snippet, color, $"/agents/{agentId}/chat");
        }
        catch
        {
            // Нотификация не роняет продюсера (ход агента в супервайзере):
            // сигнал внимания уже записан, теряем только зеркало.
        }
    }

    // Сниппет — одна строка до 140 символов: колокольчик показывает «о чём»,
    // не разворачивая весь отчёт.
    private static string Snippet(string text)
    {
        var line = (text ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        return line.Length <= SnippetMax ? line : line[..SnippetMax] + "…";
    }

    private sealed record FinalReportPayload(string? Agent, string? Report, bool? Signal);

    private sealed record TurnFailedPayload(string? Agent, string? Error);
}
