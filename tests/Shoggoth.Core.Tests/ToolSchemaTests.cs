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
    /// </summary>
    private static void AssertValidSchema(ToolDefinition definition)
    {
        using var document = JsonDocument.Parse(definition.ParametersJsonSchema);
        Assert.Equal(JsonValueKind.Object, document.RootElement.ValueKind);
        Assert.Equal("object",
            document.RootElement.GetProperty("type").GetString());
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }
}