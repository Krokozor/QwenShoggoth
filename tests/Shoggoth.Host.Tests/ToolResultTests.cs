using Shoggoth.Core.Tools.Shell;
using Shoggoth.Host;

namespace Shoggoth.Host.Tests;

/// <summary>
/// Утилиты рендера результатов тулзов. Тулзы возвращают результат работы как
/// текст — UI показывает текст как есть, без парсинга «успех/фейл» (волна 5
/// SCRIPT_BUNDLES, 2026-12-26: удалён ToolResult.Classify).
/// </summary>
public class ToolResultTests
{
    [Fact]
    public void DetachedExitLabel_MissingCodeIsUnknown()
    {
        Assert.Equal("вышел, код неизвестен", ToolResult.DetachedExitLabel(null));
    }

    [Theory]
    [InlineData(-1, "неизвестен")]
    [InlineData(0, "0")]
    [InlineData(7, "7")]
    [InlineData(-2, "-2")]
    public void DetachedExit_LabelAndNotificationAgree(int code, string expected)
    {
        var exit = new DetachedExit(new("worker"), 42, "task", code, "task.log", default, default);
        Assert.Equal($"вышел, код {expected}", ToolResult.DetachedExitLabel(code));
        Assert.Equal($"pid 42 (task): код выхода {expected}. Лог: task.log", ToolResult.FormatDetachedExit(exit));
    }

    [Fact]
    public void FirstLine_ForTooltip()
    {
        Assert.Equal("exit code: 0", ToolResult.FirstLine("exit code: 0\nBUILD SUCCESS"));
        Assert.Null(ToolResult.FirstLine(""));
        Assert.Null(ToolResult.FirstLine(null));

        var longLine = new string('y', 200);
        var first = ToolResult.FirstLine(longLine);
        Assert.NotNull(first);
        Assert.Equal(121, first!.Length); // 120 + «…»
        Assert.EndsWith("…", first);
    }
}
