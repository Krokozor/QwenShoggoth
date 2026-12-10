using System.Text.Json;

namespace Shoggoth.Core.Tools;

/// <summary>Хелперы разбора аргументов тулз (JSON). Битый JSON бросает JsonException —
/// реестр превратит его в "Error: ..." текст (§16.6).</summary>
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

    public static int GetInt(JsonDocument document, string property, int fallback = 0) =>
        document.RootElement.ValueKind == JsonValueKind.Object
        && document.RootElement.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var number)
            ? number
            : fallback;

    /// <summary>
    /// Целое с проверкой присутствия: отличает «модель не передала параметр»
    /// от «передала явно» (shell timeout: -1 = без таймаута — явный запрос,
    /// а не дефолт из настроек).
    /// </summary>
    public static bool TryGetInt(JsonDocument document, string property, out int value)
    {
        value = 0;
        if (document.RootElement.ValueKind == JsonValueKind.Object
            && document.RootElement.TryGetProperty(property, out var v)
            && v.ValueKind == JsonValueKind.Number
            && v.TryGetInt32(out var parsed))
        {
            value = parsed;
            return true;
        }

        return false;
    }

    public static bool GetBool(JsonDocument document, string property, bool fallback = false) =>
        document.RootElement.ValueKind == JsonValueKind.Object
        && document.RootElement.TryGetProperty(property, out var value)
        && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : fallback;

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
}