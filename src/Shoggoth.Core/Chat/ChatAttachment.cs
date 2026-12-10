namespace Shoggoth.Core.Chat;

/// <summary>
/// Вложение сообщения (MULTIMODAL волна 1): картинка, приложенная человеком,
/// агентом или тулзой. В истории (history.jsonl / inbox.jsonl) хранится ТОЛЬКО
/// ссылкой — base64 в журнал не пишем (×1.37 к бинарю, нечитаемый журнал).
/// Байты для запроса к модели читает OpenAiLlmClient через resolver'а и
/// инлайнит data URL'ом на лету.
/// </summary>
public sealed class ChatAttachment
{
    /// <summary>
    /// Путь ОТНОСИТЕЛЬНО data-root: <c>agents/&lt;id&gt;/uploads/&lt;file&gt;</c>.
    /// Относительность — portable history.jsonl (переезд data-каталога не ломает
    /// старые сообщения) и единый resolver для клиента (data-root → байты).
    /// </summary>
    public required string Path { get; init; }

    /// <summary>MIME-тип (image/png, image/jpeg, …). Из whitelist загрузки.</summary>
    public required string Mime { get; init; }

    /// <summary>Размер в байтах (для UI-подписи и заглушки деградации).</summary>
    public long SizeBytes { get; init; }

    /// <summary>Подпись/оригинальное имя (опционально).</summary>
    public string? Caption { get; init; }
}