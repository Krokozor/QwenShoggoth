using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Shoggoth.Core.Llm;

public sealed record RequestDifference(long Number, string Difference, bool ServerChanged, int? CachedTokens);

/// <summary>Session-local comparison of the last two outgoing bodies. No message text, URLs or headers survive.</summary>
public sealed class RequestDiagnostics
{
    private sealed record Part(string Name, string Hash, Part[]? Content = null);
    private sealed record Snapshot(string Endpoint, Part[] Settings, Part[] Messages, Part[] Tools);
    private readonly object _gate = new();
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private Snapshot? _previous;
    private long _number;
    private bool _enabled;
    private RequestDifference? _last;

    public RequestDifference? Last { get { lock (_gate) return _last; } }
    public bool Enabled
    {
        get { lock (_gate) return _enabled; }
        set
        {
            lock (_gate)
            {
                _enabled = value;
                if (!value) { _last = null; _previous = null; }
            }
        }
    }

    public long? Sent(string? server, string body)
    {
        lock (_gate)
        {
            if (!_enabled) return null;
            var current = Capture(server, body);
            var difference = _previous == null ? "Первый запрос в этой серии" : Compare(_previous, current);
            _last = new(++_number, difference, _previous != null && _previous.Endpoint != current.Endpoint, null);
            _previous = current;
            return _number;
        }
    }

    public void Usage(long number, int? cached)
    {
        lock (_gate)
        {
            if (_last?.Number == number) _last = _last with { CachedTokens = cached };
        }
    }

    private string Hash(string value) =>
        Convert.ToHexString(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(value)));

    private Snapshot Capture(string? server, string body)
    {
        using var wire = JsonDocument.Parse(body);
        var settings = new List<Part>();
        var messages = new List<Part>();
        var tools = new List<Part>();
        foreach (var field in wire.RootElement.EnumerateObject())
        {
            if (field.NameEquals("messages"))
            {
                foreach (var message in field.Value.EnumerateArray())
                {
                    var n = messages.Count + 1;
                    var system = message.GetProperty("role").GetString() == "system";
                    var label = system ? $"Системное сообщение {n}" : $"Сообщение {n}";
                    Part[]? pieces = null;
                    if (message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                    {
                        pieces = content.EnumerateArray().Select((part, index) =>
                        {
                            var name = part.GetProperty("type").GetString() == "image_url"
                                ? $"Вложение в сообщении {n}, часть {index + 1}"
                                : $"Текст сообщения {n}, часть {index + 1}";
                            return new Part(name, Hash(part.GetRawText()));
                        }).ToArray();
                    }
                    messages.Add(new(label, Hash(message.GetRawText()), pieces));
                }
            }
            else if (field.NameEquals("tools"))
            {
                foreach (var tool in field.Value.EnumerateArray())
                    tools.Add(new($"Инструмент {tools.Count + 1}", Hash(tool.GetRawText())));
            }
            else settings.Add(new(field.Name, Hash(field.Value.GetRawText())));
        }
        return new(Hash(server ?? ""), settings.ToArray(), messages.ToArray(), tools.ToArray());
    }

    private static string Compare(Snapshot previous, Snapshot current)
    {
        var settings = FirstDifference(previous.Settings, current.Settings, "параметр");
        if (settings != null) return settings;
        var messages = FirstDifference(previous.Messages, current.Messages, "сообщение");
        if (messages != null) return messages;
        return FirstDifference(previous.Tools, current.Tools, "инструмент") ?? "Тело запроса совпадает";
    }

    private static string? FirstDifference(Part[] before, Part[] after, string unit)
    {
        var shared = Math.Min(before.Length, after.Length);
        for (var i = 0; i < shared; i++)
        {
            if (before[i].Name == after[i].Name && before[i].Hash == after[i].Hash) continue;
            if (before[i].Content is {} oldParts && after[i].Content is {} newParts)
            {
                var count = Math.Min(oldParts.Length, newParts.Length);
                for (var index = 0; index < count; index++)
                    if (oldParts[index].Hash != newParts[index].Hash)
                        return newParts[index].Name;
                if (oldParts.Length > count) return oldParts[count].Name + " · удаление";
                if (newParts.Length > count) return newParts[count].Name + " · добавление";
            }
            return "Первое различие — " + after[i].Name;
        }
        var message = unit == "сообщение";
        if (after.Length > shared) return $"{(message ? "Добавлено" : "Добавлен")} {unit} {shared + 1}";
        if (before.Length > shared) return $"{(message ? "Удалено" : "Удалён")} {unit} {shared + 1}";
        return null;
    }
}
