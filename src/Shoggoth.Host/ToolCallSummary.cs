using System.Text.Json;
using Shoggoth.Core.Tools;

namespace Shoggoth.Host;

/// <summary>
/// Читаемый саммари аргументов tool-вызова для summary карточки
/// (TOOL_VISIBILITY волна 1): «→ shell(git status)» вместо голого «→ shell».
/// Эвристика по имени тулзы: ключевой аргумент (command/path/pattern/…);
/// дефолт — первый непустой строковый/числьный аргумент. Обрезка 60 символов.
/// </summary>
public static class ToolCallSummary
{
    public const int MaxLength = 60;

    /// <summary>
    /// Ключевые аргументы тулзы (приоритет: берётся первый непустой).
    /// Имена — из реестра тулз (ToolDefinition.Name).
    /// </summary>
    private static readonly Dictionary<string, string[]> KeyArguments = new(StringComparer.OrdinalIgnoreCase)
    {
        [ToolNames.Shell] = ["command"],
        [ToolNames.PtyStart] = ["command"],
        [ToolNames.PtySend] = ["pid"],
        [ToolNames.PtyRead] = ["pid"],
        [ToolNames.ReadFile] = ["path"],
        [ToolNames.WriteFile] = ["path"],
        [ToolNames.EditFile] = ["path"],
        [ToolNames.Grep] = ["pattern"],
        [ToolNames.SpawnAgent] = ["name", "profile_id"],
        [ToolNames.DelegateTask] = ["task"],
        [ToolNames.CreateTask] = ["title"],
        [ToolNames.MoveTask] = ["task_id", "status"],
        [ToolNames.AssignTask] = ["task_id", "agent"],
        [ToolNames.SendToAgent] = ["agent", "text"],
        [ToolNames.KillAgent] = ["agent"],
        [ToolNames.AgentStatus] = ["agent"],
        [ToolNames.ReadAgent] = ["agent"],
        [ToolNames.SetSlotPriority] = ["agent"],
        [ToolNames.SetAgentSampling] = ["agent"],
        [ToolNames.PinFile] = ["path"],
        [ToolNames.UnpinFile] = ["path"],
        [ToolNames.GitDiff] = ["target"],
        [ToolNames.GitLog] = ["count"],
        [ToolNames.GitCommit] = ["message"],
        [ToolNames.MergeBranch] = ["task_id"],
        [ToolNames.WebFetch] = ["url"],
    };

    public static string Summarize(string toolName, string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return "";
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(argumentsJson);
        }
        catch (JsonException)
        {
            // Битый JSON — тулза сама отчитается ошибкой; саммари не нужно.
            return "";
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return "";
            }

            // 1. Ключевой аргумент этого тулза.
            if (KeyArguments.TryGetValue(toolName, out var keys))
            {
                foreach (var key in keys)
                {
                    if (doc.RootElement.TryGetProperty(key, out var prop)
                        && TryFormat(prop, out var text)
                        && !string.IsNullOrWhiteSpace(text))
                    {
                        return Truncate(text);
                    }
                }
            }

            // 2. Дефолт: первый непустой строковый/числьный аргумент.
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (TryFormat(prop.Value, out var text) && !string.IsNullOrWhiteSpace(text))
                {
                    return Truncate(text);
                }
            }

            return "";
        }
    }

    private static bool TryFormat(JsonElement element, out string text)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                text = element.GetString() ?? "";
                return true;
            case JsonValueKind.Number:
                text = element.GetRawText();
                return true;
            default:
                text = "";
                return false;
        }
    }

    /// <summary>Переводы строк в пробелы (summary — одна строка) + обрезка.</summary>
    private static string Truncate(string text)
    {
        text = text.Replace('\r', ' ').Replace('\n', ' ');
        return text.Length <= MaxLength ? text : text[..MaxLength] + "…";
    }
}