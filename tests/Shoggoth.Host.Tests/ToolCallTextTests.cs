using Shoggoth.Host;

namespace Shoggoth.Host.Tests;

/// <summary>
/// Читаемый показ аргументов tool-вызовов (паттерн QP
/// MessageViewModel.UnescapeJsonForDisplay): эскейпы JSON-строк превращаются
/// в нормальный текст, литеральные «\\»-последовательности не ломаются.
/// </summary>
public class ToolCallTextTests
{
    [Theory]
    [InlineData("\\n", "\n")]
    [InlineData("\\t", "\t")]
    [InlineData("\\r", "\r")]
    [InlineData("\\\"", "\"")]
    [InlineData("\\\\", "\\")]
    [InlineData("\\/", "/")]
    [InlineData("\\b", "\b")]
    [InlineData("\\f", "\f")]
    public void StringEscapes_Unescaped(string escape, string expected)
    {
        // Обёртка в кавычки: эскейп работает только внутри JSON-строки.
        var result = ToolCallText.UnescapeForDisplay($"\"a{escape}b\"");
        Assert.Equal("\"a" + expected + "b\"", result);
    }

    [Fact]
    public void LiteralBackslashN_StaysLiteral()
    {
        // JSON «"a\\nb"» (литеральный бэкшлэш + n) НЕ становится переносом:
        // состояние in-string отслеживается, пара «\\\\» съедается целиком.
        var result = ToolCallText.UnescapeForDisplay("\"a\\\\nb\"");
        Assert.Equal("\"a\\nb\"", result);
        Assert.DoesNotContain("\n", result);
    }

    [Fact]
    public void UnicodeEscape_BecomesChar()
    {
        var result = ToolCallText.UnescapeForDisplay("\"\\u041F\\u0440\\u0438\\u0432\\u0435\\u0442\"");
        Assert.Equal("\"Привет\"", result);
    }

    [Fact]
    public void BrokenUnicodeEscape_StaysAsIs()
    {
        var result = ToolCallText.UnescapeForDisplay("\"\\uZZZZ\"");
        Assert.Equal("\"\\uZZZZ\"", result);
    }

    [Fact]
    public void UnknownEscape_KeepsBackslashAndChar()
    {
        var result = ToolCallText.UnescapeForDisplay("\"a\\xb\"");
        Assert.Equal("\"a\\xb\"", result);
    }

    [Fact]
    public void OutsideString_BackslashUntouched()
    {
        // Вне кавычки эскейпы не обрабатываются (структура JSON не ломается).
        var result = ToolCallText.UnescapeForDisplay("a\\b");
        Assert.Equal("a\\b", result);
    }

    [Fact]
    public void RawCyrillic_PassesThrough()
    {
        var result = ToolCallText.UnescapeForDisplay("\"Привет, мир\"");
        Assert.Equal("\"Привет, мир\"", result);
    }

    [Fact]
    public void RealisticPayload_AllPartsReadable()
    {
        // Типичные аргументы тулза: путь с «\\\\», код с переносами, кавычка.
        var json = "{\"path\": \"C:\\\\work\\\\a.txt\", \"text\": \"первая\\nвторая\", \"quote\": \"он сказал \\\"hi\\\"\"}";
        var result = ToolCallText.UnescapeForDisplay(json);

        Assert.Contains(@"C:\work\a.txt", result);
        Assert.Contains("первая\nвторая", result);
        Assert.Contains("он сказал \"hi\"", result);
    }

    [Fact]
    public void EmptyAndNull_ReturnAsIs()
    {
        Assert.Equal("", ToolCallText.UnescapeForDisplay(""));
        Assert.Null(ToolCallText.UnescapeForDisplay(null!));
    }
}
