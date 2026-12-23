using Shoggoth.Host;
using Xunit;

namespace Shoggoth.Host.Tests;

/// <summary>
/// CHAT_VISUALS волна 3: дифф файловых тулз из структурированных аргументов
/// (FileToolDiff). Экранирование — аргументы приходят от модели, разметка наша.
/// </summary>
public class FileToolDiffTests
{
    [Fact]
    public void EditFile_RendersOldRedNewGreen()
    {
        var args = """{"path":"src/a.cs","old_string":"line1\nline2","new_string":"line1\nline2 changed"}""";
        Assert.True(FileToolDiff.TryRender("edit_file", args, out var html));
        Assert.Contains("file-diff-old", html);
        Assert.Contains("file-diff-new", html);
        Assert.Contains("- line1", html);
        Assert.Contains("+ line2 changed", html);
        Assert.Contains("src/a.cs", html);
    }

    [Fact]
    public void WriteFile_RendersContentGreen()
    {
        var args = """{"path":"b.txt","content":"hello\nworld"}""";
        Assert.True(FileToolDiff.TryRender("write_file", args, out var html));
        Assert.DoesNotContain("file-diff-old", html);
        Assert.Contains("+ hello", html);
        Assert.Contains("+ world", html);
    }

    [Fact]
    public void OtherTools_False()
    {
        Assert.False(FileToolDiff.TryRender("shell", """{"command":"ls"}""", out _));
    }

    [Fact]
    public void BrokenJson_False()
    {
        Assert.False(FileToolDiff.TryRender("edit_file", "{not json", out _));
    }

    [Fact]
    public void MissingParams_False()
    {
        Assert.False(FileToolDiff.TryRender("edit_file", """{"path":"a.cs"}""", out _));
        Assert.False(FileToolDiff.TryRender("write_file", """{"path":"a.cs"}""", out _));
    }

    [Fact]
    public void EscapesHtml()
    {
        var args = """{"path":"<b>.cs","content":"<script>alert(1)</script>"}""";
        Assert.True(FileToolDiff.TryRender("write_file", args, out var html));
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.Contains("&lt;b&gt;.cs", html);
    }

    [Fact]
    public void Crlf_Normalized()
    {
        var args = """{"path":"a.cs","content":"one\r\ntwo"}""";
        Assert.True(FileToolDiff.TryRender("write_file", args, out var html));
        Assert.Contains("+ one\n+ two", html);
    }

    [Fact]
    public void TrailingNewline_NoStrayEmptyPlusLine()
    {
        // Контент оканчивается на "\n" — хвостовой пустой элемент Split'а не
        // строка, лишней «+ »-строки в диффе быть не должно.
        var args = """{"path":"a.cs","content":"line1\nline2\n"}""";
        Assert.True(FileToolDiff.TryRender("write_file", args, out var html));
        Assert.Contains("<pre class=\"file-diff-new\">+ line1\n+ line2</pre>", html);
    }
}