using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Shoggoth.Core.Security;

namespace Shoggoth.Infrastructure.Llm;

// Фильтруем значения готового JSON, включая историю вызовов инструментов.
// Исходные сообщения и кэш определений инструментов остаются неизменными.
internal static class GatewayRedaction
{
    private static readonly Regex Credentials = new(
        """(?i)\b(?:sk-(?:or-v1-)?[a-z0-9_-]{16,}|gh[pousr]_[a-z0-9_]{20,}|github_pat_[a-z0-9_]{20,}|bearer\s+[a-z0-9_.~+/=-]{8,})""",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    private static readonly Regex AssignedSecret = new(
        """(?i)(\b(?:[a-z0-9_]*api[_-]?key|password|passwd|secret|access[_-]?token|refresh[_-]?token)["']?\s*[:=]\s*["']?)[^\s"',;}\]]{6,}""",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    public static void Scrub(JsonObject payload)
    {
        foreach (var field in new[] { "messages", "tools", "chat_template_kwargs" })
        {
            if (payload[field] is not { } value) continue;
            // JsonElement внутри JsonValue может содержать целую схему инструмента.
            var tree = JsonNode.Parse(value.ToJsonString());
            Visit(tree);
            payload[field] = tree;
        }
    }

    private static void Visit(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var child in obj.ToArray()) Visit(child.Value);
                break;
            case JsonArray array:
                for (int i = 0; i < array.Count; i++) Visit(array[i]);
                break;
            case JsonValue value when value.TryGetValue<string>(out var text):
                if (text.Contains("PRIVATE KEY-----", StringComparison.Ordinal))
                {
                    value.ReplaceWith(SecretRedactor.Placeholder);
                    return;
                }
                var clean = SecretRedactor.Redact(text);
                clean = Credentials.Replace(clean, SecretRedactor.Placeholder);
                clean = AssignedSecret.Replace(clean, "$1" + SecretRedactor.Placeholder);
                if (clean != text) value.ReplaceWith(clean);
                break;
        }
    }
}
