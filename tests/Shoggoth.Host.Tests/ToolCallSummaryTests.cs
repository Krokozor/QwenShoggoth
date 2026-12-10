using Shoggoth.Host;

namespace Shoggoth.Host.Tests;

/// <summary>
/// Читаемый саммари аргументов тулза для summary карточки (TOOL_VISIBILITY
/// волна 1): ключевой аргумент по имени тулзы, дефолт — первый строковый,
/// обрезка 60 символов, битый JSON не ломает рендер.
/// </summary>
public class ToolCallSummaryTests
{
    [Theory]
    [InlineData("shell", """{"command":"git status"}""", "git status")]
    [InlineData("read_file", """{"path":"src/foo.cs"}""", "src/foo.cs")]
    [InlineData("write_file", """{"path":"a.txt","content":"data"}""", "a.txt")]
    [InlineData("edit_file", """{"path":"a.txt","old_string":"x","new_string":"y"}""", "a.txt")]
    [InlineData("grep", """{"pattern":"class\\s+\\w+"}""", @"class\s+\w+")]
    [InlineData("pty_start", """{"command":"python app.py"}""", "python app.py")]
    public void KeyArgument_Extracted(string tool, string json, string expected)
    {
        Assert.Equal(expected, ToolCallSummary.Summarize(tool, json));
    }

    [Fact]
    public void SpawnAgent_PrefersName_ThenProfileId()
    {
        Assert.Equal("worker-1", ToolCallSummary.Summarize("spawn_agent", """{"profile_id":"worker","name":"worker-1"}"""));
        Assert.Equal("worker", ToolCallSummary.Summarize("spawn_agent", """{"profile_id":"worker"}"""));
    }

    [Fact]
    public void Shell_ListAction_FallsBackToFirstArgument()
    {
        // action=list без command: дефолт — первый строковый аргумент.
        Assert.Equal("list", ToolCallSummary.Summarize("shell", """{"action":"list"}"""));
    }

    [Fact]
    public void IntegerArgument_Formatted()
    {
        Assert.Equal("42", ToolCallSummary.Summarize("pty_read", """{"pid":42}"""));
        Assert.Equal("5", ToolCallSummary.Summarize("git_log", """{"count":5}"""));
    }

    [Fact]
    public void UnknownTool_FirstStringArgument()
    {
        Assert.Equal("hello", ToolCallSummary.Summarize("mystery_tool", """{"text":"hello","n":1}"""));
    }

    [Fact]
    public void LongValue_TruncatedWithEllipsis()
    {
        var longValue = new string('x', 100);
        var result = ToolCallSummary.Summarize("shell", $$"""{"command":"{{longValue}}"}""");
        Assert.Equal(61, result.Length); // 60 + «…»
        Assert.EndsWith("…", result);
    }

    [Fact]
    public void Newlines_ReplacedWithSpaces()
    {
        // Summary — одна строка: переносы не ломают summary.
        var result = ToolCallSummary.Summarize("shell", """{"command":"line1\nline2"}""");
        Assert.Equal("line1 line2", result);
        Assert.DoesNotContain("\n", result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("не json")]
    public void DegenerateInput_ReturnsEmpty(string? json)
    {
        Assert.Equal("", ToolCallSummary.Summarize("shell", json));
    }

    [Fact]
    public void NumericKeyArgument_Formatted()
    {
        // Числовой ключевой аргумент (схема требует строку, но модель может
        // ошибиться) — форматируем как есть, рендер не ломается.
        Assert.Equal("123", ToolCallSummary.Summarize("shell", """{"command":123}"""));
    }

    [Fact]
    public void EmptyArguments_NoSummary()
    {
        Assert.Equal("", ToolCallSummary.Summarize("list_agents", "{}"));
        Assert.Equal("", ToolCallSummary.Summarize("list_agents", """{"x":null}"""));
    }

    [Fact]
    public void ToolName_CaseInsensitive()
    {
        Assert.Equal("git status", ToolCallSummary.Summarize("SHELL", """{"command":"git status"}"""));
    }
}