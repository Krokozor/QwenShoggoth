using Shoggoth.Core.Tools;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Регрессия D-3 (аудит волны 4): GetStringArray принимает и строку — как массив
/// из одного элемента. Раньше строка давала null → «пути не заданы» → git add -A.
/// </summary>
public class ToolArgumentsTests
{
    [Fact]
    public void GetStringArray_SingleString_BecomesOneElementArray()
    {
        using var doc = ToolArguments.Parse("{\"paths\":\"src/Foo.cs\"}");

        var paths = ToolArguments.GetStringArray(doc, "paths");

        Assert.NotNull(paths);
        Assert.Equal(["src/Foo.cs"], paths);
    }

    [Fact]
    public void GetStringArray_Array_PassesThrough()
    {
        using var doc = ToolArguments.Parse("{\"paths\":[\"a\",\"b\"]}");

        Assert.Equal(["a", "b"], ToolArguments.GetStringArray(doc, "paths"));
    }

    [Fact]
    public void GetStringArray_Missing_Null()
    {
        using var doc = ToolArguments.Parse("{\"message\":\"x\"}");

        Assert.Null(ToolArguments.GetStringArray(doc, "paths"));
    }

    [Theory]
    [InlineData("{\"paths\":\"\"}")]
    [InlineData("{\"paths\":\"   \"}")]
    public void GetStringArray_WhitespaceString_Null(string json)
    {
        // Пустая строка — то же, что «пути не заданы» (null), а не массив с мусором.
        using var doc = ToolArguments.Parse(json);

        Assert.Null(ToolArguments.GetStringArray(doc, "paths"));
    }

    [Fact]
    public void GetStringArray_NonStringNonArray_Null()
    {
        using var doc = ToolArguments.Parse("{\"paths\":42}");

        Assert.Null(ToolArguments.GetStringArray(doc, "paths"));
    }
}
