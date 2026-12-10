namespace Shoggoth.Core.Chat;

/// <summary>
/// Сообщение в inbox агента (DESIGN.md §7). Живёт в agents/<id>/inbox.jsonl;
/// при начале хода выгребается в conversation как user-сообщение.
/// </summary>
public sealed record InboxMessage(string Text, string From, DateTimeOffset ReceivedAt);