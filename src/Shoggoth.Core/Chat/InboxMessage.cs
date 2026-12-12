namespace Shoggoth.Core.Chat;

/// <summary>
/// Сообщение в inbox агента (DESIGN.md §7). Живёт в agents/<id>/inbox.jsonl;
/// при начале хода выгребается в conversation как user-сообщение.
/// </summary>
public sealed record InboxMessage(string Text, string From, DateTimeOffset ReceivedAt)
{
    /// <summary>Связь с вопросом при восстановлении после записи inbox до подтверждения в журнале.</summary>
    public Guid? DecisionId { get; init; }

    /// <summary>Стабильный идентификатор доставки. У старых записей отсутствует.</summary>
    public Guid? DeliveryId { get; init; }

    /// <summary>
    /// Вложения (MULTIMODAL волна 2): картинки, приложенные к сообщению.
    /// Null — текстовое сообщение (старый inbox.jsonl читается как null).
    /// Прокидывается в <see cref="ChatMessage.Attachments"/> при конвертации
    /// (ToUserChatMessage). В inbox.jsonl хранится ссылкой, не base64.
    /// </summary>
    public List<ChatAttachment>? Attachments { get; init; }
}