using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Storage;
using Shoggoth.Core.Todo;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Todo;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Регрессия: схема тулзы — это ручная JSON-строка, опечатка в ней (пропущенная
/// скобка) роняет КАЖДЫЙ ход: BuildPayload парсит схемы через JsonNode.Parse и
/// бросает JsonException («Expected depth to be zero…») до запроса к серверу.
/// Тест валидирует JSON всех схем, которые попадают в запрос модели.
/// </summary>
public class ToolSchemaTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_schema_" + Guid.NewGuid().ToString("N")[..8]);

    [Fact]
    public void TerminalTools_Schemas_AreValidJson()
    {
        foreach (var definition in TerminalTools.Definitions)
        {
            AssertValidSchema(definition);
        }
    }

    [Fact]
    public void TodoWrite_Schema_IsValidJson()
    {
        var store = new JsonFileStore(_root);
        var tool = new TodoWriteTool(new TodoService(new FileAgentStore(store), new FileEventLog(store)));
        AssertValidSchema(tool.Definition);
    }

    /// <summary>
    /// Схема — валидный JSON-объект с корнем "object" (контракт OpenAI tools).
    /// Плюс структурная проверка, которую JsonDocument.Parse не ловит:
    /// "properties" — объект, значения которого сами схемы (объекты), а
    /// "required" — массив строк имён из "properties" и всегда РОДСТВЕННЫЙ
    /// "properties", а не вложенный в него. Именно такая скобочная ошибка
    /// в todo_write (required внутри properties) роняла каждый ход 500-й
    /// ошибкой LLM-сервера: JSON валиден, а JSON Schema — нет.
    /// </summary>
    private static void AssertValidSchema(ToolDefinition definition)
    {
        using var document = JsonDocument.Parse(definition.ParametersJsonSchema);
        Assert.Equal(JsonValueKind.Object, document.RootElement.ValueKind);
        Assert.Equal("object",
            document.RootElement.GetProperty("type").GetString());
        AssertSchemaShape(document.RootElement, "#");
    }

    private static void AssertSchemaShape(JsonElement element, string path)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                AssertSchemaShape(item, path);
            }

            return;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (element.TryGetProperty("properties", out var properties))
        {
            Assert.True(properties.ValueKind == JsonValueKind.Object, path + "/properties");
            foreach (var property in properties.EnumerateObject())
            {
                Assert.True(property.Value.ValueKind == JsonValueKind.Object,
                    $"{path}/properties/{property.Name}");
            }
        }

        if (element.TryGetProperty("required", out var required))
        {
            Assert.True(required.ValueKind == JsonValueKind.Array, path + "/required");
            foreach (var entry in required.EnumerateArray())
            {
                Assert.True(entry.ValueKind == JsonValueKind.String, path + "/required");
                if (element.TryGetProperty("properties", out var props) &&
                    props.ValueKind == JsonValueKind.Object)
                {
                    Assert.True(props.TryGetProperty(entry.GetString()!, out _),
                        $"{path}/required: '{entry.GetString()}' нет в properties");
                }
            }
        }

        foreach (var property in element.EnumerateObject())
        {
            AssertSchemaShape(property.Value, path + "/" + property.Name);
        }
    }

    // ── TOOL_EXPANSION волна R: схема из атрибутов ([Tool] + [ToolParameter]) ──

    [Tool("sample_tool", "Пример тулзы для теста схемы")]
    public sealed class SampleTool
    {
        public sealed class Args
        {
            [ToolParameter("Путь к файлу", Required = true)]
            public string Path { get; set; } = string.Empty;

            [ToolParameter("Максимум строк")]
            public int? Limit { get; set; }

            [ToolParameter("Флаг отладки")]
            public bool Debug { get; set; }

            [ToolParameter("Режим")]
            public SampleMode Mode { get; set; }

            [ToolParameter("Пути")]
            public List<string> Paths { get; set; } = [];

            [ToolParameter("Явное имя", Name = "custom_name")]
            public string? Custom { get; set; }
        }
    }

    public enum SampleMode
    {
        Fast,
        Slow,
    }

    [Fact]
    public void From_ToolAttribute_BuildsValidSchema()
    {
        var definition = ToolSchema.From<SampleTool>();

        Assert.Equal("sample_tool", definition.Name);
        Assert.Equal("Пример тулзы для теста схемы", definition.Description);
        AssertValidSchema(definition);

        using var document = JsonDocument.Parse(definition.ParametersJsonSchema);
        var properties = document.RootElement.GetProperty("properties");

        // snake_case от имён свойств + явное Name перекрывает его.
        Assert.Equal("string", properties.GetProperty("path").GetProperty("type").GetString());
        Assert.Equal("integer", properties.GetProperty("limit").GetProperty("type").GetString());
        Assert.Equal("boolean", properties.GetProperty("debug").GetProperty("type").GetString());
        Assert.Equal("string", properties.GetProperty("mode").GetProperty("type").GetString());
        Assert.Equal("array", properties.GetProperty("paths").GetProperty("type").GetString());
        Assert.True(properties.TryGetProperty("custom_name", out _));

        var required = document.RootElement.GetProperty("required");
        Assert.Equal(1, required.GetArrayLength());
        Assert.Equal("path", required[0].GetString());
    }

    [Fact]
    public void From_MissingToolAttribute_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => ToolSchema.From<NoAttributeTool>());
    }

    [Fact]
    public void From_MissingArgsClass_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => ToolSchema.From<NoArgsTool>());
    }

    // ── [Tool(Order=N)]: порядок тулз в списке запроса (порт QP ToolRegistry) ──

    [Tool("ordered_tool", "Тулза с явным порядком", Order = 5)]
    public sealed class OrderedTool
    {
        public sealed class Args
        {
        }
    }

    [Fact]
    public void From_ToolAttribute_OrderPickedUp()
    {
        Assert.Equal(5, ToolSchema.From<OrderedTool>().Order);

        // Не задан — null («хвост», порядок регистрации).
        Assert.Null(ToolSchema.From<SampleTool>().Order);
    }

    [Fact]
    public void Registry_Definitions_SortedByOrder_NullsKeepRegistrationOrder()
    {
        var registry = new InMemoryToolRegistry();
        registry.Register(new FakeTool("alpha"));
        registry.Register(new FakeTool("beta", order: 2));
        registry.Register(new FakeTool("gamma", order: 1));
        registry.Register(new FakeTool("delta"));

        var names = registry.Definitions.Select(d => d.Name).ToList();

        // Order — вперёд по возрастанию; null — хвост в порядке регистрации
        // (стабильная сортировка: alpha раньше delta).
        Assert.Equal(["gamma", "beta", "alpha", "delta"], names);
    }

    [Fact]
    public void Registry_Definitions_ManyTools_RegistrationOrderPreserved()
    {
        // Регрессия: обход ConcurrentDictionary НЕ сохраняет порядок вставки —
        // «хвост» Order=null держится на явном списке регистрации, иначе порядок
        // тулз в промпте модели недетерминирован (bucket-layout). 40 тулз —
        // за любым порогом роста ёмкости, пересортировка была бы видна.
        var registry = new InMemoryToolRegistry();
        var expected = new List<string>();
        for (var i = 0; i < 40; i++)
        {
            var name = $"tool_{i:D2}";
            expected.Add(name);
            registry.Register(new FakeTool(name));
        }

        Assert.Equal(expected, registry.Definitions.Select(d => d.Name).ToList());
    }

    [Fact]
    public void Registry_UnregisterWhere_RegistrationOrderStaysConsistent()
    {
        // Снятие тулз не должно ломать порядок оставшихся (список регистрации
        // чистится синхронно с dictionary).
        var registry = new InMemoryToolRegistry();
        for (var i = 0; i < 20; i++)
        {
            registry.Register(new FakeTool($"tool_{i:D2}"));
        }

        var removed = registry.UnregisterWhere(t => t.Definition.Name == "tool_05");

        Assert.Equal(1, removed);
        var names = registry.Definitions.Select(d => d.Name).ToList();
        Assert.DoesNotContain("tool_05", names);
        Assert.Equal(
            Enumerable.Range(0, 20).Where(i => i != 5).Select(i => $"tool_{i:D2}"),
            names);
    }

    // ── ROLE_TOOL_ACCESS §4: runtime-порядок (OrderOverrides) ──────────────

    [Fact]
    public void Registry_Definitions_OrderOverrides_TakePrecedenceOverCompileTime()
    {
        var registry = new InMemoryToolRegistry();
        registry.Register(new FakeTool("alpha", order: 1));
        registry.Register(new FakeTool("beta", order: 2));
        // Override переворачивает: beta (override 0) раньше alpha (compile-time 1).
        registry.OrderOverrides["beta"] = 0;

        var names = registry.Definitions.Select(d => d.Name).ToList();

        Assert.Equal(["beta", "alpha"], names);
    }

    [Fact]
    public void Registry_Definitions_OrderOverrides_PlaceNullsByOverride()
    {
        var registry = new InMemoryToolRegistry();
        registry.Register(new FakeTool("alpha")); // без Order → хвост
        registry.Register(new FakeTool("beta"));  // без Order → хвост
        registry.OrderOverrides["beta"] = 5;      // beta → раньше хвоста

        var names = registry.Definitions.Select(d => d.Name).ToList();

        Assert.Equal(["beta", "alpha"], names);
    }

    [Fact]
    public void Registry_Definitions_NoOverrides_RegistrationOrderForNulls()
    {
        var registry = new InMemoryToolRegistry();
        registry.Register(new FakeTool("alpha"));
        registry.Register(new FakeTool("beta"));

        // Пустые overrides — стабильный порядок регистрации (страховка регрессии).
        Assert.Equal(["alpha", "beta"], registry.Definitions.Select(d => d.Name).ToList());
    }

    private sealed class FakeTool : ITool
    {
        public FakeTool(string name, int? order = null) =>
            Definition = new ToolDefinition { Name = name, Description = name, Order = order };

        public ToolDefinition Definition { get; }

        public Task<string> ExecuteAsync(
            string argumentsJson,
            ToolContext context,
            CancellationToken cancellationToken = default) =>
            Task.FromResult("ok");
    }

    [Tool("no_args", "Тулза без Args")]
    public sealed class NoArgsTool
    {
    }

    public sealed class NoAttributeTool
    {
        public sealed class Args
        {
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }
}