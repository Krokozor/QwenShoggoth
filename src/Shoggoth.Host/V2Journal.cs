using Shoggoth.Core.BoardV2;
using Shoggoth.Core.Events;

namespace Shoggoth.Host;

/// <summary>
/// Русские формулировки событий журнала карточки V2 для UI. Типы событий в
/// journal.jsonl — английские (машиный формат, его читают тулзы и агенты), но
/// журнал карточки смотрит человек, поэтому здесь маппинг type/actor →
/// человекочитаемый текст. Формат хранения не трогаем.
/// </summary>
public static class V2Journal
{
    /// <summary>Событие целиком: «статус: бэклог → в работе», «создана» и т.п.</summary>
    public static string Describe(JournalEntry entry) => entry.Type switch
    {
        "card.created" => "создана",
        "status_changed" => $"статус: {Status(entry.From)} → {Status(entry.To)}",
        "assigned" => $"назначен исполнитель {Agent(entry.Agent)}",
        "unassigned" => "назначение снято",
        "description_version_created" => $"создана версия описания {entry.Version}",
        "description_version_selected" => $"активная версия описания: {entry.Version}",
        "title_changed" => $"заголовок: «{entry.From ?? "—"}» → «{entry.To ?? "—"}»",
        "attachment_added" => $"добавлено вложение: {entry.File}",
        "attachment_removed" => $"убрано вложение: {entry.File}",
        "todo_item_added" => $"добавлен пункт todo: {entry.Reason}",
        "todo_item_closed" => $"закрыт пункт todo: {entry.Reason}",
        "card.deleted" => "удалена",
        _ => entry.Type,
    };

    /// <summary>Актор человеческим языком: «человек», «директор», «агент …».</summary>
    public static string Actor(string actor) => actor switch
    {
        Actors.Human => "человек",
        Actors.Director => "директор",
        Actors.Runtime => "система",
        Actors.Background => "фоновая задача",
        _ when actor.StartsWith(Actors.AgentPrefix, StringComparison.Ordinal) =>
            $"агент {actor[Actors.AgentPrefix.Length..]}",
        _ => actor,
    };

    private static string Status(string? status) => status switch
    {
        "Backlog" => "бэклог",
        "InProgress" => "в работе",
        "Review" => "ревью",
        "Done" => "готово",
        "Cancelled" => "отменено",
        _ => status ?? "—",
    };

    private static string Agent(string? agentId) =>
        string.IsNullOrWhiteSpace(agentId) ? "—" : agentId;
}