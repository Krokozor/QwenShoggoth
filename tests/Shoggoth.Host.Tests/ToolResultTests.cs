using Shoggoth.Core.Tools.Shell;
using Shoggoth.Host;

namespace Shoggoth.Host.Tests;

/// <summary>
/// Классификация результата тулза (TOOL_VISIBILITY волна 1): провалы видно
/// сразу («честность провалов»), успех свёрнут. Конвенции — из кодовой базы:
/// «Error: ...» (реестр/тулзы), «(отменено)» (AgentLoop), коды выхода
/// shell («exit code: N») и git-тулз («exit N»).
/// </summary>
public class ToolResultTests
{
    [Theory]
    [InlineData("Error: файл не найден: foo.cs", ToolResultStatus.Error)]
    [InlineData("Error: unknown tool 'x'", ToolResultStatus.Error)]
    [InlineData("exit code: 1\nTraceback...", ToolResultStatus.Error)]
    [InlineData("exit 128\nfatal: ...", ToolResultStatus.Error)]
    [InlineData("Error: мердж не удался (exit 1):\nконфликт", ToolResultStatus.Error)]
    public void Failures_ClassifiedAsError(string content, ToolResultStatus expected)
    {
        Assert.Equal(expected, ToolResult.Classify(content));
    }

    [Fact]
    public void Timeout_DistinguishedFromPlainError()
    {
        // Shell-таймаут: «Error: таймаут Ns — процесс убит» — отдельный статус.
        Assert.Equal(
            ToolResultStatus.Timeout,
            ToolResult.Classify("Error: таймаут 30s — процесс убит"));
    }

    [Fact]
    public void Cancelled_ExactMarker()
    {
        Assert.Equal(ToolResultStatus.Cancelled, ToolResult.Classify("(отменено)"));
        // С хвостом пробелов — тоже (Trim в Classify).
        Assert.Equal(ToolResultStatus.Cancelled, ToolResult.Classify("  (отменено)  "));
        // Похожий текст — НЕ отмена.
        Assert.Equal(ToolResultStatus.Ok, ToolResult.Classify("задача (отменено) выполнена"));
    }

    [Theory]
    [InlineData("exit code: 0", ToolResultStatus.Ok)]
    [InlineData("exit code: 0\nBUILD SUCCESS", ToolResultStatus.Ok)]
    [InlineData("exit 0 (пустой вывод)", ToolResultStatus.Ok)]
    [InlineData("exit 0\nout.txt", ToolResultStatus.Ok)]
    [InlineData("все хорошо", ToolResultStatus.Ok)]
    [InlineData("", ToolResultStatus.Ok)]
    [InlineData(null, ToolResultStatus.Ok)]
    [InlineData("   ", ToolResultStatus.Ok)]
    public void Success_StaysOk(string? content, ToolResultStatus expected)
    {
        Assert.Equal(expected, ToolResult.Classify(content));
    }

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

    [Theory]
    [InlineData(ToolResultStatus.Ok, "готово")]
    [InlineData(ToolResultStatus.Error, "ошибка")]
    [InlineData(ToolResultStatus.Cancelled, "отменено")]
    [InlineData(ToolResultStatus.Timeout, "таймаут")]
    public void Label_Russian(ToolResultStatus status, string expected)
    {
        Assert.Equal(expected, ToolResult.Label(status));
    }

    [Theory]
    [InlineData(ToolResultStatus.Ok, "tool-ok")]
    [InlineData(ToolResultStatus.Error, "tool-error")]
    [InlineData(ToolResultStatus.Cancelled, "tool-cancelled")]
    [InlineData(ToolResultStatus.Timeout, "tool-timeout")]
    public void CssClass_Mapping(ToolResultStatus status, string expected)
    {
        Assert.Equal(expected, ToolResult.CssClass(status));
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

    [Fact]
    public void Classify_OnlyFirstLineMatters()
    {
        // «exit code: 0» первой строкой — успех, даже если дальше есть «Error».
        Assert.Equal(ToolResultStatus.Ok, ToolResult.Classify("exit code: 0\nError: внутри вывода"));
    }
}