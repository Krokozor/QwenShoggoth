using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Shoggoth.Core.Tools;

/// <summary>
/// Строгий биндинг аргументов вызова тулзы в args-класс (TOOL_EXPANSION волна R,
/// порт QP BindParameters/Convert). Отличия от ручного ToolArguments (тихий default):
/// - битое значение бросает, а не подставляет default (урок QP: невалидный bool
///   тихо становился false, int — 0, т.е. max_bytes='abc' означало unbounded);
/// - контейнеры (массивы/словари) — JSON-декодер, а если модель прислала голое
///   значение без скобок — коллекция из одного элемента (msg_ids: 10 → [10];
///   обобщение D-3 ToolArguments.GetStringArray);
/// - JSON-null = параметр не задан (required → ошибка).
///
/// Биндинг — в ОТДЕЛЬНЫЙ args-объект на вызов, а не в свойства тулзы: экземпляры
/// тулз шарятся между параллельными агентами одного проекта (реестр per-project,
/// ходы на разных слотах) — мутация экземпляра была бы гонкой.
/// </summary>
public static class ToolBinding
{
    /// <summary>
    /// Заполнить <typeparamref name="TArgs"/> из разобранного JSON вызова.
    /// [ToolParameter]-свойства без атрибута игнорируются; отсутствующий
    /// обязательный параметр или битое значение → <see cref="InvalidOperationException"/>
    /// (реестр превратит в «Error: …» текст — агент видит и исправляет).
    /// </summary>
    public static TArgs Bind<TArgs>(JsonDocument document)
        where TArgs : class, new()
    {
        var args = new TArgs();
        foreach (var property in typeof(TArgs).GetProperties())
        {
            var attribute = property.GetCustomAttribute<ToolParameterAttribute>();
            if (attribute is null)
            {
                continue;
            }

            var jsonName = attribute.Name ?? ToolSchema.ToSnakeCase(property.Name);
            if (TryGetProperty(document, jsonName, out var value))
            {
                // Строка — как есть; любой другой узел — его raw-JSON (число →
                // "42", bool → "true", массив → "[…]" — Convert разбирает).
                var raw = value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : value.GetRawText();
                property.SetValue(args, Convert(raw ?? string.Empty, property.PropertyType));
            }
            else if (attribute.Required)
            {
                throw new InvalidOperationException($"missing required parameter '{jsonName}'");
            }
        }

        return args;
    }

    /// <summary>
    /// Свойство присутствует и не null (JSON-null = «не задан», как JsonNode
    /// в QP: node is not null).
    /// </summary>
    private static bool TryGetProperty(JsonDocument document, string name, out JsonElement value)
    {
        value = default;
        return document.RootElement.ValueKind == JsonValueKind.Object
            && document.RootElement.TryGetProperty(name, out value)
            && value.ValueKind != JsonValueKind.Null;
    }

    /// <summary>
    /// Строгий Convert (порт QP): невалидное значение бросает, а не подставляет
    /// default. Nullable — по базовому типу.
    /// </summary>
    private static object? Convert(string value, Type targetType)
    {
        var type = Nullable.GetUnderlyingType(targetType) ?? targetType;
        if (type == typeof(string))
        {
            return value;
        }

        if (type == typeof(bool))
        {
            if (value.Equals("true", StringComparison.OrdinalIgnoreCase) || value == "1")
            {
                return true;
            }

            if (value.Equals("false", StringComparison.OrdinalIgnoreCase) || value == "0")
            {
                return false;
            }

            throw new InvalidOperationException($"invalid boolean value '{value}'");
        }

        if (type == typeof(int))
        {
            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result)
                ? result
                : throw new InvalidOperationException($"invalid integer value '{value}'");
        }

        if (type == typeof(long))
        {
            return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result)
                ? result
                : throw new InvalidOperationException($"invalid integer value '{value}'");
        }

        if (type == typeof(double))
        {
            return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result)
                ? result
                : throw new InvalidOperationException($"invalid number value '{value}'");
        }

        if (type == typeof(float))
        {
            return float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result)
                ? result
                : throw new InvalidOperationException($"invalid number value '{value}'");
        }

        if (type.IsEnum)
        {
            // Enum.IsDefined отсекает «999» (TryParse числа прошёл бы).
            if (Enum.TryParse(type, value, ignoreCase: true, out var result) && Enum.IsDefined(type, result))
            {
                return result;
            }

            throw new InvalidOperationException($"invalid value '{value}' for enum '{type.Name}'");
        }

        if (type == typeof(object))
        {
            return TryParseJsonNode(value) ?? value;
        }

        if (IsJsonContainer(type))
        {
            return ConvertContainer(value, type);
        }

        return value;
    }

    /// <summary>
    /// Массивы/списки/словари: значение разбирается JSON-декодером. Если это не
    /// JSON (модель написала одно значение без скобок) — коллекция из одного
    /// элемента для массивов/списков, иначе null.
    /// </summary>
    private static object? ConvertContainer(string value, Type type)
    {
        try
        {
            var parsed = JsonSerializer.Deserialize(value, type);
            if (parsed is not null)
            {
                return parsed;
            }
        }
        catch (JsonException)
        {
            // голое значение — ниже fallback
        }

        return CreateSingleElementCollection(value, type);
    }

    private static object? CreateSingleElementCollection(string value, Type type)
    {
        if (type == typeof(string[]))
        {
            return new[] { value };
        }

        if (type == typeof(int[]))
        {
            // Модель могла прислать одно значение без скобок (msg_ids: 10 вместо [10]).
            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)
                ? new[] { id }
                : Array.Empty<int>();
        }

        if (type.IsGenericType && type.GetGenericArguments()[0] == typeof(string))
        {
            var definition = type.GetGenericTypeDefinition();
            // List<string> присваивается и List<>, и интерфейсным типам
            // (IReadOnlyList/IEnumerable/ICollection/IList); HashSet — отдельно
            // (Activator для интерфейсов не работает).
            if (definition == typeof(List<>)
                || definition == typeof(IReadOnlyList<>)
                || definition == typeof(IEnumerable<>)
                || definition == typeof(ICollection<>)
                || definition == typeof(IList<>))
            {
                return new List<string> { value };
            }

            if (definition == typeof(HashSet<>))
            {
                return new HashSet<string> { value };
            }
        }

        return null;
    }

    private static bool IsJsonContainer(Type type) =>
        type.IsArray
        || type.IsGenericType && type.GetGenericTypeDefinition() is var definition
           && (definition == typeof(List<>)
               || definition == typeof(IReadOnlyList<>)
               || definition == typeof(IEnumerable<>)
               || definition == typeof(HashSet<>)
               || definition == typeof(Dictionary<,>)
               || definition == typeof(IDictionary<,>));

    private static JsonNode? TryParseJsonNode(string value)
    {
        try
        {
            return JsonNode.Parse(value);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}