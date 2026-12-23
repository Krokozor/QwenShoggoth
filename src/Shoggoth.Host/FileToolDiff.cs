using System.Text;
using System.Text.Json;
using Shoggoth.Core.Tools;

namespace Shoggoth.Host;

/// <summary>
/// CHAT_VISUALS волна 3: дифф файловых тулз из структурированных аргументов
/// вызова (решение владельца 2026-12-23: детекта нет — «что на что меняем»
/// уже лежит в аргументах). edit_file: old_string красным блоком, new_string
/// зелёным; write_file: content зелёным (полная перезапись).
///
/// Чистая функция — тестируется в Host.Tests (конвенция ChatStyle/AgentMarkdown).
/// Весь текст экранируется: аргументы приходят от модели, разметка — наша.
/// </summary>
public static class FileToolDiff
{
    /// <summary>
    /// Отрендерить вызов как дифф. False — для прочих тулз и непарсящихся
    /// аргументов (вызывающий деградирует в сырой JSON аргументов).
    /// </summary>
    public static bool TryRender(string toolName, string argumentsJson, out string html)
    {
        html = "";
        if (toolName != ToolNames.WriteFile && toolName != ToolNames.EditFile)
        {
            return false;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(argumentsJson);
        }
        catch (JsonException)
        {
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!TryGetString(root, "path", out var path))
            {
                return false;
            }

            var sb = new StringBuilder();
            sb.Append("<div class=\"file-diff\"><div class=\"file-diff-path\">")
              .Append(Escape(path))
              .Append("</div>");

            if (toolName == ToolNames.EditFile)
            {
                if (!TryGetString(root, "old_string", out var oldString)
                    || !TryGetString(root, "new_string", out var newString))
                {
                    return false;
                }

                sb.Append("<pre class=\"file-diff-old\">")
                  .Append(Escape(PrefixedLines(oldString, "- ")))
                  .Append("</pre><pre class=\"file-diff-new\">")
                  .Append(Escape(PrefixedLines(newString, "+ ")))
                  .Append("</pre>");
            }
            else
            {
                if (!TryGetString(root, "content", out var content))
                {
                    return false;
                }

                sb.Append("<pre class=\"file-diff-new\">")
                  .Append(Escape(PrefixedLines(content, "+ ")))
                  .Append("</pre>");
            }

            sb.Append("</div>");
            html = sb.ToString();
            return true;
        }
    }

    private static bool TryGetString(JsonElement root, string name, out string value)
    {
        value = "";
        return root.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.String
            && (value = property.GetString() ?? "") is not null;
    }

    /// <summary>Построчно с префиксом «- »/«+ »: дифф-вид из двух блоков.</summary>
    private static string PrefixedLines(string text, string prefix)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        // Пустой хвостовой элемент после последнего перевода строки — не строка:
        // иначе у любого контента, оканчивающегося на "\n" (почти любой файл),
        // в диффе появляется лишняя пустая «+ »-строка.
        if (lines.Length > 0 && lines[^1].Length == 0)
        {
            lines = lines[..^1];
        }
        return string.Join("\n", lines.Select(line => prefix + line));
    }

    private static string Escape(string text) => text
        .Replace("&", "&amp;")
        .Replace("<", "&lt;")
        .Replace(">", "&gt;");
}