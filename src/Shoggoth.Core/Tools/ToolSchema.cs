using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Shoggoth.Core.Llm;

namespace Shoggoth.Core.Tools;

/// <summary>
/// Генерация <see cref="ToolDefinition"/> из атрибутов (TOOL_EXPANSION волна R,
/// порт QP CreateDefinition): <see cref="ToolAttribute"/> на классе тулзы +
/// [ToolParameter]-свойства вложенного класса <c>Args</c>. Схема строится кодом —
/// ручная JSON-строка (класс багов ToolSchemaTests: опечатка в скобке роняет
/// КАЖДЫЙ ход на BuildPayload) становится невозможна для тулз с [Tool].
/// </summary>
public static class ToolSchema
{
    /// <summary>
    /// ToolDefinition для тулзы <typeparamref name="TTool"/>: имя/описание из
    /// [Tool], схема — из [ToolParameter]-свойств вложенного <c>Args</c>.
    /// Без [Tool] или без Args — исключение (ошибка регистрации, не тихий default).
    /// </summary>
    public static ToolDefinition From<TTool>() => From(typeof(TTool));

    /// <summary>
    /// Неgeneric-форма <see cref="From{TTool}"/>: обход всех [Tool]-тулз
    /// рефлексией (guard-тесты конвенции описаний, документация).
    /// </summary>
    public static ToolDefinition From(Type toolType)
    {
        var tool = toolType.GetCustomAttribute<ToolAttribute>()
            ?? throw new InvalidOperationException($"тулза {toolType.Name} без атрибута [Tool]");
        var argsType = toolType.GetNestedType("Args")
            ?? throw new InvalidOperationException($"тулза {toolType.Name} без вложенного класса Args");

        var properties = new JsonObject();
        var required = new JsonArray();

        foreach (var property in argsType.GetProperties())
        {
            var parameter = property.GetCustomAttribute<ToolParameterAttribute>();
            if (parameter is null)
            {
                continue;
            }

            var jsonName = parameter.Name ?? ToSnakeCase(property.Name);
            properties[jsonName] = new JsonObject
            {
                ["type"] = JsonTypeOf(property.PropertyType),
                ["description"] = parameter.Description,
            };
            if (parameter.Required)
            {
                required.Add(jsonName);
            }
        }

        var parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
        };
        if (required.Count > 0)
        {
            parameters["required"] = required;
        }

        return new ToolDefinition
        {
            Name = tool.Name,
            Description = tool.Description,
            ParametersJsonSchema = parameters.ToJsonString(),
            // Сентинел атрибута (int.MaxValue = «не задан») → null в определении.
            Order = tool.Order == int.MaxValue ? null : tool.Order,
            // Core → null (экономия места в определениях; null = всегда рекламируется).
            Group = tool.Group == ToolGroup.Core ? null : tool.Group,
        };
    }

    /// <summary>
    /// Wire-имя параметра по умолчанию: PascalCase → snake_case (единая функция
    /// для схемы и биндера — имена не разъезжаются).
    /// </summary>
    internal static string ToSnakeCase(string name)
    {
        var builder = new StringBuilder(name.Length);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c))
            {
                if (i > 0)
                {
                    builder.Append('_');
                }

                builder.Append(char.ToLowerInvariant(c));
            }
            else
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    /// <summary>Тип свойства → JSON-тип схемы (порт QP JsonTypeOf; Nullable — по базовому типу).</summary>
    private static string JsonTypeOf(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        if (underlying == typeof(int) || underlying == typeof(long)
            || underlying == typeof(short) || underlying == typeof(byte))
        {
            return "integer";
        }

        if (underlying == typeof(double) || underlying == typeof(float) || underlying == typeof(decimal))
        {
            return "number";
        }

        if (underlying == typeof(bool))
        {
            return "boolean";
        }

        if (underlying != typeof(string) && typeof(System.Collections.IEnumerable).IsAssignableFrom(underlying))
        {
            return "array";
        }

        return "string";
    }
}