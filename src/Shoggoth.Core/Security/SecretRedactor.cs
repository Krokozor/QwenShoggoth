using System.Text.Json;

namespace Shoggoth.Core.Security;

/// <summary>
/// Точечная цензура зарегистрированных credentials для логов и персистентного
/// транскрипта (порт QP Security/SecretRedactor, TOOL_EXPANSION волна S).
/// Позиция QP: секреты НЕ персистятся — transcript (chat.json у них, у нас
/// history.jsonl/inbox.jsonl/attachments) редактируется при записи; модель
/// видела секрет в контексте этого хода, но на диск он не попадает.
///
/// Регистрируются значения из конфигурации (host API-key, ключи endpoint'ов
/// servers.json). Замена — точная (Ordinal); длинные секреты редактируются
/// раньше коротких (иначе короткий подстрокой ломал бы длинный).
/// JSON-экранированный вариант считается дефолтным JsonSerializer'ом
/// (кавычка → \u0022, & → \u0026 и т.п.) — он совпадает с форматом сериализации
/// JsonFileStore/DomainJson (дефолтный JavaScriptEncoder): секрет внутри
/// JSONL-строки history/inbox ловится именно этим вариантом.
/// </summary>
public static class SecretRedactor
{
    public const string Placeholder = "<redacted>";

    private const int MinSecretLength = 8;

    private static readonly object Gate = new();

    private static SecretVariants[] _secrets = [];

    private sealed record SecretVariants(string Raw, string JsonEscaped);

    /// <summary>
    /// Зарегистрировать секрет. Пустые/короткие (&lt; 8 символов) значения
    /// игнорируются: короткая подстрока — ложные срабатывания по всему тексту.
    /// </summary>
    public static void Register(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length < MinSecretLength || value == Placeholder)
        {
            return;
        }

        lock (Gate)
        {
            if (_secrets.Any(secret => secret.Raw == value))
            {
                return;
            }

            var json = JsonSerializer.Serialize(value);
            var escaped = json.Length >= 2 ? json[1..^1] : value;
            _secrets = [.. _secrets, new SecretVariants(value, escaped)];
        }
    }

    /// <summary>
    /// Заменить все зарегистрированные секреты (raw и JSON-escaped) плейсхолдером.
    /// Null-вход → пустая строка; возврат никогда не null (писатели персиста
    /// принимают string без оговорок).
    /// </summary>
    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? string.Empty;
        }

        SecretVariants[] secrets;
        lock (Gate)
        {
            secrets = _secrets;
        }

        foreach (var secret in secrets.OrderByDescending(candidate => candidate.Raw.Length))
        {
            text = text.Replace(secret.Raw, Placeholder, StringComparison.Ordinal);
            if (secret.JsonEscaped != secret.Raw)
            {
                text = text.Replace(secret.JsonEscaped, Placeholder, StringComparison.Ordinal);
            }
        }

        return text;
    }

    /// <summary>Сброс реестра (тесты: глобальное состояние между классами).</summary>
    internal static void ClearForTests()
    {
        lock (Gate)
        {
            _secrets = [];
        }
    }
}