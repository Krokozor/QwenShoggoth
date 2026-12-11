using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Shoggoth.Core.Tools;

/// <summary>
/// Хелперы разбора аргументов тулз (JSON). Битый JSON бросает JsonException —
/// реестр превратит его в "Error: ..." текст (§16.6).
///
/// Строгость (урок QP, 2026-12-09; порт в легаси-тулзы): параметр ПРИСУТСТВУЕТ,
/// но значение не разбирается → исключение (реестр → "Error: ..." — модель видит
/// и исправляет вызов). Тихий fallback на мусоре скрывал ошибку от модели:
/// max_bytes='abc' означало unbounded, detach='yes' — синхронный shell.
/// Отсутствующий параметр (или JSON-null) → fallback/false — как раньше.
/// Семантика парсинга совпадает с <see cref="ToolBinding"/> (строка "10" → 10;
/// "abc"/10.5/true для int → исключение), чтобы один и тот же мусор не то
/// принимался, то отвергался в зависимости от тулзы.
/// </summary>
public static class ToolArguments
{
    public static JsonDocument Parse(string argumentsJson) =>
        JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);

    public static string? GetString(JsonDocument document, string property) =>
        document.RootElement.ValueKind == JsonValueKind.Object
        && document.RootElement.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>
    /// Целое: отсутствует/null → fallback; невалидное значение → исключение
    /// (см. класс-док: строгость вместо тихого дефолта).
    /// </summary>
    public static int GetInt(JsonDocument document, string property, int fallback = 0) =>
        TryGetProperty(document, property, out var value) ? ParseInt(value, property) : fallback;

    /// <summary>
    /// Целое с проверкой присутствия: отличает «модель не передала параметр»
    /// (false, без исключения) от «передала явно» (true). Невалидное значение —
    /// исключение (shell timeout: 'abc' больше не молча превращается в дефолт).
    /// </summary>
    public static bool TryGetInt(JsonDocument document, string property, out int value)
    {
        if (TryGetProperty(document, property, out var element))
        {
            value = ParseInt(element, property);
            return true;
        }

        value = 0;
        return false;
    }

    /// <summary>
    /// Булево: отсутствует/null → fallback; невалидное значение → исключение.
    /// Принимаются true/false, строки "true"/"false"/"1"/"0" (без учёта
    /// регистра) и числа 1/0 — как в <see cref="ToolBinding"/>.
    /// </summary>
    public static bool GetBool(JsonDocument document, string property, bool fallback = false) =>
        TryGetProperty(document, property, out var value) ? ParseBool(value, property) : fallback;

    public static IReadOnlyList<string>? GetStringArray(JsonDocument document, string property)
    {
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty(property, out var value))
        {
            return null;
        }

        // D-3 (волна 4): модели регулярно сериализуют один путь строкой
        // ("paths": "src/Foo.cs") — принимаем её как массив из одного элемента.
        // Иначе null означал бы «пути не заданы» → git add -A, и коммит молча
        // захватил бы всё, что лежит в worktree.
        if (value.ValueKind == JsonValueKind.String)
        {
            var single = value.GetString();
            return string.IsNullOrWhiteSpace(single) ? null : [single];
        }

        if (value.ValueKind == JsonValueKind.Array)
        {
            var result = new List<string>();
            foreach (var item in value.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    result.Add(item.GetString()!);
                }
            }

            return result;
        }

        return null;
    }

    /// <summary>Свойство присутствует и не null (JSON-null = «не задан», как в ToolBinding).</summary>
    private static bool TryGetProperty(JsonDocument document, string property, out JsonElement value)
    {
        value = default;
        return document.RootElement.ValueKind == JsonValueKind.Object
            && document.RootElement.TryGetProperty(property, out value)
            && value.ValueKind != JsonValueKind.Null;
    }

    private static int ParseInt(JsonElement value, string property)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            return number;
        }

        // Строка «10» — модель часто кавычит числа; мусор — исключение.
        if (value.ValueKind == JsonValueKind.String
            && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture,
                out var parsed))
        {
            return parsed;
        }

        throw Invalid(property, value, "целое число");
    }

    private static bool ParseBool(JsonElement value, string property)
    {
        if (value.ValueKind == JsonValueKind.True)
        {
            return true;
        }

        if (value.ValueKind == JsonValueKind.False)
        {
            return false;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            if (number == 1)
            {
                return true;
            }

            if (number == 0)
            {
                return false;
            }
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString();
            if (text is not null)
            {
                if (text.Equals("true", StringComparison.OrdinalIgnoreCase) || text == "1")
                {
                    return true;
                }

                if (text.Equals("false", StringComparison.OrdinalIgnoreCase) || text == "0")
                {
                    return false;
                }
            }
        }

        throw Invalid(property, value, "true/false");
    }

    private static InvalidOperationException Invalid(string property, JsonElement value, string expected) =>
        new($"неверное значение параметра '{property}': ожидалось {expected}, получено {Describe(value)}");

    private static string Describe(JsonElement value) =>
        value.ValueKind switch
        {
            JsonValueKind.String => Quote(Truncate(value.GetString() ?? "")),
            JsonValueKind.Number => Truncate(value.GetRawText()),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Array => "массив",
            JsonValueKind.Object => "объект",
            _ => value.ValueKind.ToString(),
        };

    private static string Truncate(string text) => text.Length <= 40 ? text : text[..40] + "…";

    private static string Quote(string text) => $"'{text}'";
}
