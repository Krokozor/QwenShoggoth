using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Tools;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Разбор аргументов тулз. Два слоя регрессий:
/// 1) D-3 (аудит волны 4): GetStringArray принимает и строку — как массив
///    из одного элемента. Раньше строка давала null → «пути не заданы» → git add -A.
/// 2) Строгость (урок QP, 2026-12-09): параметр ПРИСУТСТВУЕТ, но значение не
///    разбирается → исключение (реестр → "Error: ..." — модель видит и исправляет
///    вызов). Тихий fallback на мусоре скрывал ошибку от модели: max_bytes='abc'
///    означало unbounded, detach='yes' — синхронный shell. Отсутствующий параметр
///    (или JSON-null) → fallback/false — как раньше.
/// </summary>
public class ToolArgumentsTests
{
    private static JsonDocument Doc(string json) => JsonDocument.Parse(json);

    // ── GetStringArray (регрессия D-3) ──────────────────────────────────────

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

    // ── GetInt: строгость ────────────────────────────────────────────────────

    [Theory]
    [InlineData("{}", 7)]                    // отсутствует → fallback
    [InlineData("{\"count\": null}", 7)]     // null = «не задан» → fallback
    [InlineData("{\"count\": 42}", 42)]
    [InlineData("{\"count\": \"42\"}", 42)]  // модель кавычит число — принимаем
    [InlineData("{\"count\": -3}", -3)]
    public void GetInt_ValidOrMissing_Fallback(string json, int expected)
    {
        using var doc = Doc(json);
        Assert.Equal(expected, ToolArguments.GetInt(doc, "count", 7));
    }

    [Theory]
    [InlineData("{\"count\": \"abc\"}")]
    [InlineData("{\"count\": 10.5}")]
    [InlineData("{\"count\": true}")]
    [InlineData("{\"count\": [1]}")]
    [InlineData("{\"count\": {}}")]
    public void GetInt_Garbage_Throws(string json)
    {
        using var doc = Doc(json);
        var ex = Assert.Throws<InvalidOperationException>(
            () => ToolArguments.GetInt(doc, "count", 7));
        Assert.Contains("count", ex.Message);
    }

    // ── GetBool: строгость ───────────────────────────────────────────────────

    [Theory]
    [InlineData("{}", false)]
    [InlineData("{\"detach\": null}", false)]
    [InlineData("{\"detach\": true}", true)]
    [InlineData("{\"detach\": false}", false)]
    [InlineData("{\"detach\": \"true\"}", true)]
    [InlineData("{\"detach\": \"FALSE\"}", false)]
    [InlineData("{\"detach\": \"1\"}", true)]
    [InlineData("{\"detach\": \"0\"}", false)]
    [InlineData("{\"detach\": 1}", true)]
    [InlineData("{\"detach\": 0}", false)]
    public void GetBool_ValidOrMissing_Fallback(string json, bool expected)
    {
        using var doc = Doc(json);
        Assert.Equal(expected, ToolArguments.GetBool(doc, "detach", false));
    }

    [Theory]
    [InlineData("{\"detach\": \"yes\"}")]   // грабля QP: «да» — не true
    [InlineData("{\"detach\": \"on\"}")]
    [InlineData("{\"detach\": 2}")]
    [InlineData("{\"detach\": \"maybe\"}")]
    public void GetBool_Garbage_Throws(string json)
    {
        using var doc = Doc(json);
        var ex = Assert.Throws<InvalidOperationException>(
            () => ToolArguments.GetBool(doc, "detach", false));
        Assert.Contains("detach", ex.Message);
    }

    // ── TryGetInt: присутствие ≠ валидность (shell timeout: -1 = без таймаута) ──

    [Fact]
    public void TryGetInt_Missing_FalseWithoutThrow()
    {
        using var doc = Doc("{\"command\":\"echo hi\"}");
        Assert.False(ToolArguments.TryGetInt(doc, "timeout_seconds", out _));
    }

    [Fact]
    public void TryGetInt_Present_ReturnsTrueWithValue()
    {
        using var doc = Doc("{\"timeout_seconds\":-1}");
        Assert.True(ToolArguments.TryGetInt(doc, "timeout_seconds", out var value));
        Assert.Equal(-1, value);
    }

    [Fact]
    public void TryGetInt_Null_FallsBack()
    {
        // JSON-null = «не задан» (как в ToolBinding) — не «явный параметр».
        using var doc = Doc("{\"timeout_seconds\":null}");
        Assert.False(ToolArguments.TryGetInt(doc, "timeout_seconds", out _));
    }

    [Fact]
    public void TryGetInt_NumericString_Accepts()
    {
        // Строка-число — намерение модели («таймаут 5»); принимаем, как GetInt
        // и ToolBinding. Раньше (тихий fallback) это означало дефолт из настроек.
        using var doc = Doc("{\"timeout_seconds\":\"5\"}");
        Assert.True(ToolArguments.TryGetInt(doc, "timeout_seconds", out var value));
        Assert.Equal(5, value);
    }

    [Fact]
    public void TryGetInt_Fraction_Throws()
    {
        // Дробное — не целое: исключение говорит модели исправить вызов.
        // Раньше (тихий fallback) 1.5 молча означало дефолт из настроек.
        using var doc = Doc("{\"timeout_seconds\":1.5}");
        Assert.Throws<InvalidOperationException>(
            () => ToolArguments.TryGetInt(doc, "timeout_seconds", out _));
    }

    [Fact]
    public void TryGetInt_Garbage_Throws()
    {
        using var doc = Doc("{\"timeout_seconds\":\"abc\"}");
        var ex = Assert.Throws<InvalidOperationException>(
            () => ToolArguments.TryGetInt(doc, "timeout_seconds", out _));
        Assert.Contains("timeout_seconds", ex.Message);
    }

    // ── Конец-в-конец: реестр превращает исключение в "Error: ..." ──────────

    [Fact]
    public async Task Registry_GarbageArgument_ErrorTextWithParameterName()
    {
        var registry = new InMemoryToolRegistry();
        registry.Register(new CountingTool());

        var result = await registry.ExecuteAsync("counting", "{\"times\": \"много\"}", NewContext());

        Assert.StartsWith("Error: ", result);
        Assert.Contains("times", result);
    }

    private static ToolContext NewContext() => new() { AgentId = AgentId.New() };

    private sealed class CountingTool : ITool
    {
        public ToolDefinition Definition { get; } = new()
        {
            Name = "counting",
            Description = "Тест: строгое число times.",
        };

        public Task<string> ExecuteAsync(
            string argumentsJson,
            ToolContext context,
            CancellationToken cancellationToken = default)
        {
            using var doc = ToolArguments.Parse(argumentsJson);
            var times = ToolArguments.GetInt(doc, "times", 1);
            return Task.FromResult($"times={times}");
        }
    }
}
