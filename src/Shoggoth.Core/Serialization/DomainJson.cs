using System.Text.Json;
using System.Text.Json.Serialization;

namespace Shoggoth.Core.Serialization;

/// <summary>
/// JSON-опции доменной сериализации (payload'ы событий, профили).
/// Компактно — одна запись в строку (JSONL); enum'ы строками.
/// </summary>
public static class DomainJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };
}