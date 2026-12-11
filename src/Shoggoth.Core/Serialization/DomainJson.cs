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

    /// <summary>
    /// Те же правила, что и <see cref="Options"/>, но с отступами — для
    /// читаемых экспортов (воркфлоу-шаблоны и т.п.). Держать в синхроне с
    /// <see cref="Options"/>: расхождение enum-конвертера сломало бы
    /// совместимость wire-формата экспорта и хранилища.
    /// </summary>
    public static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };
}