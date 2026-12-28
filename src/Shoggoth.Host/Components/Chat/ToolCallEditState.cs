namespace Shoggoth.Host.Components.Chat;

/// <summary>
/// Состояние одного tool-вызова в инлайн-редакторе сообщения: редактируемые
/// аргументы (raw JSON, как уходит модели) и пометка удаления. Владелец —
/// страница чата / нода workspace (инициализируется из Message.ToolCalls при
/// «правка»); MessageView — тонкая проекция.
/// </summary>
public sealed class ToolCallEditState
{
    public string ArgumentsJson { get; set; } = "";

    /// <summary>Вызов помечен на удаление (вместе с его tool-результатом).</summary>
    public bool Remove { get; set; }
}
