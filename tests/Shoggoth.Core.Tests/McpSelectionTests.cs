using System.Text.Json;
using System.Text.Json.Nodes;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Mcp;
using Shoggoth.Core.Tools;
using Xunit;

namespace Shoggoth.Core.Tests;

public class McpSelectionTests
{
    private static McpServerManager Server(bool enabled = true)
    {
        var config = JsonSerializer.Deserialize<McpServerConfig>(
            enabled ? """{"SelectableTools":["echo","fail"]}""" : "{}")!;
        config.Name = "ci";
        config.Command = "dotnet";
        config.Args = [Path.Combine(AppContext.BaseDirectory, "Shoggoth.Mcp.TestServer.dll"), "--mode", "structured"];
        return new McpServerManager(new McpOptions { HandshakeTimeoutSeconds = 15 }) { ConfigProvider = () => [config] };
    }

    [Fact]
    public async Task Selection_FiltersBeforeLimit_AndKeepsOriginal()
    {
        await using var manager = Server();
        await manager.ConnectAllAsync();
        var registry = new InMemoryToolRegistry();
        McpToolRegistrar.RegisterAll(registry, manager);
        string? saved = null;
        var context = new ToolContext
        {
            AgentId = AgentId.New(),
            SaveAttachment = raw => { saved = raw; return "result.json"; },
        };
        var answer = await registry.ExecuteAsync("ci_echo", """
            {"text":"build","_shoggoth_select":{"array":"tests","where":{"ok":false},"fields":["name","log"],"limit":1}}
            """, context);

        Assert.Contains("_shoggoth_select", registry.Definitions.Single(d => d.Name == "ci_echo").ParametersJsonSchema);
        Assert.DoesNotContain("_shoggoth_select", registry.Definitions.Single(d => d.Name == "ci_add").ParametersJsonSchema);
        var result = JsonNode.Parse(answer)!;
        Assert.Equal(2, result["matched"]!.GetValue<int>());
        Assert.True(result["truncated"]!.GetValue<bool>());
        var row = Assert.Single(result["rows"]!.AsArray());
        Assert.Equal("network", row!["name"]!.GetValue<string>());
        Assert.Null(row["ok"]);
        Assert.Equal("result.json", result["attachment"]!.GetValue<string>());
        Assert.Contains("storage", saved);
        Assert.DoesNotContain("storage", answer);
    }

    [Theory]
    [InlineData("ci_echo", """{"text":"build","_shoggoth_select":{"array":"tests","group_by":"suite"}}""", "\"core\":2")]
    [InlineData("ci_echo", """{"text":"build","_shoggoth_select":{"array":"tests","fields":["log"]}}""", "Error:")]
    [InlineData("ci_echo", """{"text":"build","_shoggoth_select":{"array":"tests","fields":["log"],"limit":1}}""", "Error:")]
    [InlineData("ci_echo", """{"text":"build","_shoggoth_select":{"array":"tests","limit":0}}""", "Error:")]
    [InlineData("ci_echo", """{"text":"build","_shoggoth_select":{"array":"jobs"}}""", "Error:")]
    [InlineData("ci_echo", """{"text":"build"}""", "echo: build")]
    [InlineData("ci_fail", """{"message":"server","_shoggoth_select":{"array":"tests"}}""", "Error: fail: server")]
    public async Task Selection_ReportsIncompleteRowsAndPreservesServerErrors(string name, string json, string expected)
    {
        await using var manager = Server();
        await manager.ConnectAllAsync();
        var registry = new InMemoryToolRegistry();
        McpToolRegistrar.RegisterAll(registry, manager);
        var result = await registry.ExecuteAsync(name, json, new ToolContext { AgentId = AgentId.New() });
        Assert.DoesNotContain("native argument", result);
        Assert.Contains(expected, result);
    }

    [Fact]
    public async Task Selection_NameCollision_PreservesNativeParameter()
    {
        await using var manager = Server();
        await manager.ConnectAllAsync();
        var schema = JsonNode.Parse("""{"type":"object","properties":{"_shoggoth_select":{"type":"string"}}}""")!;
        var tool = new McpTool("ci_echo", new McpToolInfo("echo", "Native", schema), "ci", manager);
        Assert.Equal(schema.ToJsonString(), tool.Definition.ParametersJsonSchema);
        var result = await tool.ExecuteAsync("""{"_shoggoth_select":"native"}""",
            new ToolContext { AgentId = AgentId.New() });
        Assert.Equal("Error: native argument", result);
    }

    [Fact]
    public async Task Selection_StructuredOnly_PreservesDataWithoutSelector()
    {
        await using var manager = Server(enabled: false);
        await manager.ConnectAllAsync();
        var result = await manager.CallToolAsync("ci", "echo", new JsonObject { ["text"] = "only" });
        Assert.Equal(3, JsonNode.Parse(result)!["tests"]!.AsArray().Count);
    }

    [Fact]
    public async Task Selection_Off_PreservesNativeSchemaAndArguments()
    {
        await using var manager = Server(enabled: false);
        await manager.ConnectAllAsync();
        var registry = new InMemoryToolRegistry();
        McpToolRegistrar.RegisterAll(registry, manager);
        Assert.DoesNotContain("_shoggoth_select", registry.Definitions.Single(d => d.Name == "ci_echo").ParametersJsonSchema);
        var result = await registry.ExecuteAsync("ci_echo", """{"_shoggoth_select":"native"}""",
            new ToolContext { AgentId = AgentId.New() });
        Assert.Equal("Error: native argument", result);
    }
}
