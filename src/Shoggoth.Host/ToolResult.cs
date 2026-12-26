using Shoggoth.Core.Tools.Shell;

namespace Shoggoth.Host;

/// <summary>
/// Утилиты для рендера результатов тулзов. Тулзы возвращают результат работы
/// как текст — UI показывает текст как есть, без парсинга «успех/фейл».
/// (Волна 5 SCRIPT_BUNDLES, 2026-12-26: удалён ToolResult.Classify — парсинг
/// текста для цветовой кодировки был противоречием политике «тулз возвращает
/// текст, UI показывает текст».)
/// </summary>
public static class ToolResult
{
    public static string DetachedExitLabel(int? code) => $"вышел, код {DetachedExitCode(code)}";

    public static string FormatDetachedExit(DetachedExit exit) =>
        $"pid {exit.Pid} ({exit.Command}): код выхода {DetachedExitCode(exit.ExitCode)}. Лог: {exit.LogPath}";

    /// <summary>DetachedProcessManager сохраняет -1, когда код выхода недоступен.</summary>
    private static string DetachedExitCode(int? code) =>
        code is null or -1 ? "неизвестен" : code.Value.ToString();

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
