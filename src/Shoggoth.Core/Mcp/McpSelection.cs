using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Shoggoth.Core.Mcp;

/// <summary>Локальная проекция массива объектов из structuredContent одного ответа tools/call.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed class McpSelection
{
    internal const string Argument = "_shoggoth_select";

    [JsonPropertyName("array")] public required string ArrayName { get; init; }
    [JsonPropertyName("where")] public JsonObject? Where { get; init; }
    [JsonPropertyName("fields")] public string[]? Fields { get; init; }
    [JsonPropertyName("group_by")] public string? GroupBy { get; init; }
    [JsonPropertyName("limit")] public int Limit { get; init; } = 20;

    // Никогда не заменяем собственный аргумент сервера или схему в общем каталоге.
    internal static JsonObject? ExtendSchema(JsonNode? original)
    {
        if (original is not JsonObject schema || schema["properties"] is not JsonObject properties ||
            properties.ContainsKey(Argument)) return null;

        var copy = (JsonObject)schema.DeepClone();
        copy["properties"]![Argument] = JsonNode.Parse("""
            {
              "type":"object","required":["array"],"additionalProperties":false,
              "description":"Локальная выборка из массива объектов structuredContent. array — ключ массива. where — равенства полей. fields — столбцы или group_by — подсчёт по строковому полю. limit — максимум строк или групп, по умолчанию 20.",
              "properties":{
                "array":{"type":"string","minLength":1},
                "where":{"type":"object","maxProperties":8},
                "fields":{"type":"array","items":{"type":"string"},"minItems":1,"maxItems":16,"uniqueItems":true},
                "group_by":{"type":"string","minLength":1},
                "limit":{"type":"integer","minimum":1,"maximum":100}
              }
            }
            """);
        return copy;
    }

    internal static McpSelection Parse(JsonNode? node)
    {
        var selection = node?.Deserialize<McpSelection>() ?? throw new JsonException("Ожидался объект выборки");
        if (string.IsNullOrWhiteSpace(selection.ArrayName) || selection.Limit is < 1 or > 100 ||
            selection.Where?.Count > 8 || selection.GroupBy is not null && string.IsNullOrWhiteSpace(selection.GroupBy))
            throw new JsonException("Проверьте array, where, group_by и limit (1–100)");

        if (selection.Fields is { } fields && (selection.GroupBy is not null || fields.Length is < 1 or > 16 ||
            fields.Any(string.IsNullOrWhiteSpace) || fields.Distinct().Count() != fields.Length))
            throw new JsonException("Укажите 1–16 различных fields или group_by");

        return selection;
    }

    internal string Format(JsonObject result, Func<string, string>? save)
    {
        string? path = null;
        if (save is not null)
        {
            try
            {
                path = save(result.ToJsonString());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return $"Error: MCP-вызов выполнен, не удалось сохранить исходный результат: {ex.Message}";
            }
        }

        string Failed(string reason) => "Error: MCP-вызов выполнен, выборка невозможна: " + reason +
            (path is null ? "" : $"\n<attachment path=\"{path}\">");

        if (result["structuredContent"] is not JsonObject content || content[ArrayName] is not JsonArray rows)
            return Failed($"нет массива structuredContent.{ArrayName}");
        if (rows.Count > 10_000) return Failed("более 10 000 строк, сузьте запрос к источнику");

        var output = new JsonArray();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var matched = 0;
        foreach (var node in rows)
        {
            if (node is not JsonObject row) return Failed("элемент массива не является объектом");
            if (Where is not null)
            {
                if (Where.Any(pair => !row.ContainsKey(pair.Key))) return Failed("нет поля фильтра");
                if (!Where.All(pair => JsonNode.DeepEquals(row[pair.Key], pair.Value))) continue;
            }

            matched++;
            if (GroupBy is not null)
            {
                if (row[GroupBy] is not JsonValue key || !key.TryGetValue<string>(out var value))
                    return Failed($"нет строкового поля {GroupBy}");
                counts[value] = counts.GetValueOrDefault(value) + 1;
                continue;
            }

            // Проверяем и строки за пределами превью, чтобы не выдать неполный результат за полный.
            if (Fields is not null && Fields.Any(field => !row.ContainsKey(field)))
                return Failed("нет запрошенного поля");
            if (output.Count == Limit) continue;

            if (Fields is null)
                output.Add(row.DeepClone());
            else
                output.Add(new JsonObject(Fields.Select(field =>
                    KeyValuePair.Create(field, row[field]?.DeepClone()))));
        }

        var summary = new JsonObject { ["matched"] = matched, ["attachment"] = path };
        if (GroupBy is null)
        {
            summary["rows"] = output;
            summary["truncated"] = matched > Limit;
        }
        else
        {
            summary["groups"] = JsonSerializer.SerializeToNode(counts.Take(Limit).ToDictionary());
            summary["truncated"] = counts.Count > Limit;
        }

        return summary.ToJsonString();
    }
}
