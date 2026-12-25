using System.Text.Json;
using Shoggoth.Host;
using Xunit;

namespace Shoggoth.Host.Tests;

/// <summary>
/// CHAT_VISUALS волна 3 (переписана 2026-12-25): настоящий построчный дифф
/// edit_file (FileToolDiff: LCS + hunks + контекст + номера строк + счётчик).
/// Экранирование — аргументы приходят от модели, разметка наша.
/// </summary>
public class FileToolDiffTests
{
    [Fact]
    public void EditFile_ShowsOnlyChangedLinesWithContext()
    {
        var args = """{"path":"src/a.cs","old_string":"line1\nline2\nline3","new_string":"line1\nline2 changed\nline3"}""";
        Assert.True(FileToolDiff.TryRender("edit_file", args, out var html));
        Assert.Contains("src/a.cs", html);
        Assert.Contains("@@ -1,3 +1,3 @@", html);
        Assert.Contains("<span class=\"fd-sign\">-</span><span class=\"fd-code\">line2</span>", html);
        Assert.Contains("<span class=\"fd-sign\">+</span><span class=\"fd-code\">line2 changed</span>", html);
        // Неизменённые строки — контекст, а не удаления.
        Assert.Contains("<span class=\"fd-sign\"> </span><span class=\"fd-code\">line1</span>", html);
        Assert.Contains("<span class=\"fd-sign\"> </span><span class=\"fd-code\">line3</span>", html);
        Assert.Contains(">+1<", html);
        Assert.Contains(">−1<", html);
    }

    [Fact]
    public void EditFile_TrimsCommonPrefixAndSuffix()
    {
        // Изменение в середине большого фрагмента: LCS-матрица считается по
        // середине, префикс/суффикс — контекст.
        var oldText = string.Join("\n", ["a1", "a2", "a3", "a4", "a5", "a6", "a7", "a8", "a9", "a10"]);
        var newText = string.Join("\n", ["a1", "a2", "a3", "a4", "b5", "a6", "a7", "a8", "a9", "a10"]);
        // Serialize — JSON-экранирование: литеральные переводы строк в строке
        // JSON недопустимы, интерполяция сырого текста ломает парсинг.
        var args = $$"""{"path":"f.cs","old_string":{{JsonSerializer.Serialize(oldText)}},"new_string":{{JsonSerializer.Serialize(newText)}}}""";
        Assert.True(FileToolDiff.TryRender("edit_file", args, out var html));
        Assert.Contains("@@ -2,7 +2,7 @@", html);
        Assert.DoesNotContain(">a1<", html); // слишком далеко от изменения — в контекст не попала
        Assert.Contains("<span class=\"fd-sign\">-</span><span class=\"fd-code\">a5</span>", html);
        Assert.Contains("<span class=\"fd-sign\">+</span><span class=\"fd-code\">b5</span>", html);
    }

    [Fact]
    public void EditFile_DistantChanges_SplitIntoHunks()
    {
        var oldLines = Enumerable.Range(1, 10).Select(i => $"L{i}").ToArray();
        var newLines = oldLines.ToArray();
        newLines[0] = "X1";
        newLines[8] = "X9";
        var args = $$"""{"path":"f.cs","old_string":{{JsonSerializer.Serialize(string.Join("\n", oldLines))}},"new_string":{{JsonSerializer.Serialize(string.Join("\n", newLines))}}}""";
        Assert.True(FileToolDiff.TryRender("edit_file", args, out var html));
        Assert.Contains("@@ -1,4 +1,4 @@", html);
        Assert.Contains("@@ -6,5 +6,5 @@", html);
        Assert.Equal(2, CountOccurrences(html, "<div class=\"file-diff-hunk\">"));
    }

    [Fact]
    public void EditFile_CloseChanges_MergeIntoOneHunk()
    {
        // Зазор 6 строк ≤ 2*Context — hunks сливаются (как в git unified).
        var oldLines = Enumerable.Range(1, 10).Select(i => $"L{i}").ToArray();
        var newLines = oldLines.ToArray();
        newLines[0] = "X1";
        newLines[7] = "X8";
        var args = $$"""{"path":"f.cs","old_string":{{JsonSerializer.Serialize(string.Join("\n", oldLines))}},"new_string":{{JsonSerializer.Serialize(string.Join("\n", newLines))}}}""";
        Assert.True(FileToolDiff.TryRender("edit_file", args, out var html));
        Assert.Equal(1, CountOccurrences(html, "<div class=\"file-diff-hunk\">"));
        Assert.Contains("@@ -1,10 +1,10 @@", html);
    }

    [Fact]
    public void EditFile_IdenticalStrings_NoBody()
    {
        var args = """{"path":"a.cs","old_string":"line1\nline2","new_string":"line1\nline2"}""";
        Assert.True(FileToolDiff.TryRender("edit_file", args, out var html));
        Assert.DoesNotContain("file-diff-body", html);
        Assert.Contains(">+0<", html);
    }

    [Fact]
    public void EditFile_PureInsertion_HeaderZeroZero()
    {
        var args = """{"path":"a.cs","old_string":"","new_string":"new1\nnew2"}""";
        Assert.True(FileToolDiff.TryRender("edit_file", args, out var html));
        Assert.Contains("@@ -0,0 +1,2 @@", html);
    }

    [Fact]
    public void EditFile_HugeUnrelatedMiddle_GuardAndDomCap()
    {
        // 2001×2001 > MaxLcsCells — LCS не считаем (середина оптом); 4002
        // операций > MaxRenderedLines — голова+хвост и «пропущено».
        var oldText = string.Join("\n", Enumerable.Range(0, 2001).Select(i => $"old {i}"));
        var newText = string.Join("\n", Enumerable.Range(0, 2001).Select(i => $"new {i}"));
        var args = $$"""{"path":"big.cs","old_string":{{JsonSerializer.Serialize(oldText)}},"new_string":{{JsonSerializer.Serialize(newText)}}}""";
        Assert.True(FileToolDiff.TryRender("edit_file", args, out var html));
        Assert.Contains("fd-omit", html);
        Assert.Contains("пропущено 2502 строк", html);
        // Счётчик — по полному диффу, не по усечённому телу: реальный размер
        // правки +2001 −2001 (усечённое тело показало бы +750 −750).
        Assert.Contains(">+2001<", html);
        Assert.Contains(">−2001<", html);
    }

    [Fact]
    public void WriteFile_RendersContentGreenWithStats()
    {
        var args = """{"path":"b.txt","content":"hello\nworld"}""";
        Assert.True(FileToolDiff.TryRender("write_file", args, out var html));
        Assert.DoesNotContain("file-diff-body", html);
        Assert.Contains("file-diff-new", html);
        Assert.Contains("+ hello", html);
        Assert.Contains("+ world", html);
        Assert.Contains(">+2<", html);
        Assert.DoesNotContain("fd-stat-del", html);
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

        var editArgs = """{"path":"c.cs","old_string":"<i>old</i>","new_string":"<i>new</i>"}""";
        Assert.True(FileToolDiff.TryRender("edit_file", editArgs, out var editHtml));
        Assert.DoesNotContain("<i>", editHtml);
        Assert.Contains("&lt;i&gt;old&lt;/i&gt;", editHtml);
        Assert.Contains("&lt;i&gt;new&lt;/i&gt;", editHtml);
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

    private static int CountOccurrences(string haystack, string needle)
    {
        int count = 0, index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }
}