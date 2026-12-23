using System.Text.RegularExpressions;
using Shoggoth.Core.Tools.Shell;

namespace Shoggoth.Host;

/// <summary>Статус результата тулза для рендера карточки (TOOL_VISIBILITY волна 1).</summary>
public enum ToolResultStatus
{
    Ok,
    Error,
    Cancelled,
    Timeout,
}

/// <summary>
/// Классификация результата тулза по конвенциям кодовой базы: реестр и тулзы
/// возвращают провал текстом («Error: ...», IToolRegistry.cs:46-60); отмена —
/// «(отменено)» (AgentLoop.cs:242); shell репортит код выхода первой
/// строкой («exit code: N» — ShellTool). Провалы видно
/// сразу, успех свёрнут («честность провалов», steal-list §4.1).
/// </summary>
public static class ToolResult
{
    /// <summary>«exit code: N» (shell) — первой строкой.</summary>
    private static readonly Regex ExitCodeRegex = new(
        @"^(?:exit code:|exit)\s+(-?\d+)", RegexOptions.Compiled);

    public static ToolResultStatus Classify(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return ToolResultStatus.Ok;
        }

        var trimmed = content.Trim();
        if (trimmed == "(отменено)")
        {
            return ToolResultStatus.Cancelled;
        }

        var firstLine = trimmed.Split('\n')[0].Trim();
        if (firstLine.StartsWith("Error:", StringComparison.Ordinal))
        {
            return firstLine.Contains("таймаут", StringComparison.OrdinalIgnoreCase)
                ? ToolResultStatus.Timeout
                : ToolResultStatus.Error;
        }

        var match = ExitCodeRegex.Match(firstLine);
        if (match.Success
            && int.TryParse(match.Groups[1].Value, out var code)
            && code != 0)
        {
            return ToolResultStatus.Error;
        }

        return ToolResultStatus.Ok;
    }

    public static string DetachedExitLabel(int? code) => $"вышел, код {DetachedExitCode(code)}";

    public static string FormatDetachedExit(DetachedExit exit) =>
        $"pid {exit.Pid} ({exit.Command}): код выхода {DetachedExitCode(exit.ExitCode)}. Лог: {exit.LogPath}";

    /// <summary>DetachedProcessManager сохраняет -1, когда код выхода недоступен.</summary>
    private static string DetachedExitCode(int? code) =>
        code is null or -1 ? "неизвестен" : code.Value.ToString();

    public static string Label(ToolResultStatus status) => status switch
    {
        ToolResultStatus.Ok => "готово",
        ToolResultStatus.Error => "ошибка",
        ToolResultStatus.Cancelled => "отменено",
        ToolResultStatus.Timeout => "таймаут",
        _ => "",
    };

    /// <summary>CSS-класс статуса на карточку. Ok — «tool-ok» (зелёный чип в
    /// строке вызова); на пузыре результата класс инертен — правила
    /// .tool-call.tool-ok нет.</summary>
    public static string CssClass(ToolResultStatus status) => status switch
    {
        ToolResultStatus.Ok => "tool-ok",
        ToolResultStatus.Error => "tool-error",
        ToolResultStatus.Cancelled => "tool-cancelled",
        ToolResultStatus.Timeout => "tool-timeout",
        _ => "",
    };

    /// <summary>Первая строка результата — в title-тултип карточки (обрезка 120).</summary>
    public static string? FirstLine(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        var line = content.Trim().Split('\n')[0].Trim();
        if (line.Length == 0)
        {
            return null;
        }

        return line.Length <= 120 ? line : line[..120] + "…";
    }
}