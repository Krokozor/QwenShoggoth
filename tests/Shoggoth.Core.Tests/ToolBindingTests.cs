using Shoggoth.Core.Tools;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Строгий биндинг аргументов (TOOL_EXPANSION волна R, порт QP BindParameters):
/// битое значение бросает (не тихий default), required отсутствует — ошибка,
/// голое значение контейнера — коллекция из одного элемента (D-3 обобщение).
/// </summary>
public class ToolBindingTests
{
    private sealed class Args
    {
        [ToolParameter("path", Required = true)]
        public string Path { get; set; } = string.Empty;

        [ToolParameter("count")]
        public int Count { get; set; }

        [ToolParameter("flag")]
        public bool Flag { get; set; }

        [ToolParameter("mode")]
        public TestMode? Mode { get; set; }

        [ToolParameter("paths")]
        public List<string> Paths { get; set; } = [];

        [ToolParameter("Явное wire-имя", Name = "explicit_name")]
        public string? Custom { get; set; }
    }

    // public: параметр публичного [Theory]-метода (CS0051).
    public enum TestMode
    {
        Fast,
        Slow,
    }

    private static Args Bind(string json)
    {
        using var doc = ToolArguments.Parse(json);
        return ToolBinding.Bind<Args>(doc);
    }

    [Fact]
    public void Bind_SnakeCase_Name()
    {
        // Свойство Count → wire-имя count; Path → path (snake_case).
        var args = Bind("""{"path":"a.txt","count":42}""");

        Assert.Equal("a.txt", args.Path);
        Assert.Equal(42, args.Count);
    }

    [Fact]
    public void Bind_ExplicitName_OverridesSnakeCase()
    {
        var args = Bind("""{"path":"a.txt","explicit_name":"x"}""");

        Assert.Equal("x", args.Custom);
    }

    [Fact]
    public void Bind_MissingRequired_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => Bind("""{"count":1}"""));
    }

    [Fact]
    public void Bind_JsonNull_IsMissing()
    {
        // JSON-null = «не задан»: required бросает, optional остаётся default.
        Assert.Throws<InvalidOperationException>(() => Bind("""{"path":null}"""));
        var args = Bind("""{"path":"a","count":null}""");
        Assert.Equal(0, args.Count);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("1", true)]
    [InlineData("0", false)]
    [InlineData("\"TRUE\"", true)] // строка регистронезависима; JSON-bool — только lowercase
    public void Bind_Bool_Valid(string raw, bool expected)
    {
        var args = Bind($$"""{"path":"a","flag":{{raw}}}""");

        Assert.Equal(expected, args.Flag);
    }

    [Theory]
    [InlineData("\"abc\"")]
    [InlineData("\"yes\"")]
    [InlineData("2")]
    public void Bind_Bool_Invalid_Throws(string raw)
    {
        // Тихий default в false — грабля QP: битый bool НЕ становится false.
        Assert.Throws<InvalidOperationException>(() => Bind($$"""{"path":"a","flag":{{raw}}}"""));
    }

    [Fact]
    public void Bind_Int_Valid_FromNumberAndString()
    {
        Assert.Equal(7, Bind("""{"path":"a","count":7}""").Count);
        Assert.Equal(7, Bind("""{"path":"a","count":"7"}""").Count);
    }

    [Theory]
    [InlineData("\"abc\"")]
    [InlineData("1.5")]
    public void Bind_Int_Invalid_Throws(string raw)
    {
        Assert.Throws<InvalidOperationException>(() => Bind($$"""{"path":"a","count":{{raw}}}"""));
    }

    [Theory]
    [InlineData("\"fast\"", TestMode.Fast)]
    [InlineData("\"SLOW\"", TestMode.Slow)]
    public void Bind_Enum_Valid(string raw, TestMode expected)
    {
        var args = Bind($$"""{"path":"a","mode":{{raw}}}""");

        Assert.Equal(expected, args.Mode);
    }

    [Theory]
    [InlineData("\"turbo\"")]
    [InlineData("999")]
    public void Bind_Enum_Invalid_Throws(string raw)
    {
        // Enum.IsDefined отсекает «999» (TryParse числа прошёл бы).
        Assert.Throws<InvalidOperationException>(() => Bind($$"""{"path":"a","mode":{{raw}}}"""));
    }

    [Fact]
    public void Bind_List_FromJsonArray()
    {
        var args = Bind("""{"path":"a","paths":["x","y"]}""");

        Assert.Equal(["x", "y"], args.Paths);
    }

    [Fact]
    public void Bind_List_SingleBareValue_OneElementCollection()
    {
        // D-3 обобщение: модель прислала голое значение без скобок.
        var args = Bind("""{"path":"a","paths":"src/Foo.cs"}""");

        Assert.Equal(["src/Foo.cs"], args.Paths);
    }

    private sealed class IdsArgs
    {
        [ToolParameter("path", Required = true)]
        public string Path { get; set; } = string.Empty;

        [ToolParameter("ids")]
        public int[] Ids { get; set; } = [];
    }

    private static IdsArgs BindIds(string json)
    {
        using var doc = ToolArguments.Parse(json);
        return ToolBinding.Bind<IdsArgs>(doc);
    }

    [Fact]
    public void Bind_IntArray_SingleBareValue()
    {
        // msg_ids: 10 вместо [10] — коллекция из одного элемента (урок QP).
        var args = BindIds("""{"path":"a","ids":10}""");

        Assert.Equal([10], args.Ids);
    }

    [Fact]
    public void Bind_MissingOptional_StaysDefault()
    {
        var args = Bind("""{"path":"a"}""");

        Assert.Equal(0, args.Count);
        Assert.False(args.Flag);
        Assert.Null(args.Mode);
        Assert.Empty(args.Paths);
        Assert.Null(args.Custom);
    }
}