using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Mcp;
using Shoggoth.Core.Tools;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// MCP волна 2: пререквизиты реестра (TryRegister/UnregisterWhere), менеджер
/// серверов (connect/ленивый реконнект/reload/ServersChanged), регистратор
/// (неймспейсы {server}_{tool}, коллизии с builtin, чистка висящих тулз),
/// mcp_status/mcp_reload. Бэкенд — герметичный C# тест-сервер
/// (tests/Shoggoth.Mcp.TestServer, dll в выходных тестах).
/// </summary>
public class McpServerTests
{
    private static string TestServerDll =>
        Path.Combine(AppContext.BaseDirectory, "Shoggoth.Mcp.TestServer.dll");

    private static McpServerConfig ServerConfig(string name, string mode = "notify") => new()
    {
        Name = name,
        Transport = "stdio",
        Command = "dotnet",
        Args = [TestServerDll, "--mode", mode],
    };

    private static McpServerManager NewManager(params McpServerConfig[] servers)
    {
        var manager = new McpServerManager(new McpOptions { HandshakeTimeoutSeconds = 15 });
        manager.ConfigProvider = () => servers;
        return manager;
    }

    // ── Пререквизиты реестра (§20.5) ────────────────────────────────────────

    [Fact]
    public void Registry_TryRegister_CollisionFalse_RegisterThrows()
    {
        var registry = new InMemoryToolRegistry();
        registry.Register(new FakeTool("alpha"));

        Assert.False(registry.TryRegister(new FakeTool("alpha")));
        Assert.True(registry.TryRegister(new FakeTool("beta")));
        Assert.Throws<InvalidOperationException>(() => registry.Register(new FakeTool("alpha")));
        Assert.Equal(2, registry.Definitions.Count);
    }

    [Fact]
    public void Registry_UnregisterWhere_OnlyMatching()
    {
        var registry = new InMemoryToolRegistry();
        var mcp = new FakeTool("test_echo");
        registry.Register(mcp);
        registry.Register(new FakeTool("read_file"));

        var removed = registry.UnregisterWhere(tool => ReferenceEquals(tool, mcp));

        Assert.Equal(1, removed);
        Assert.Equal(["read_file"], registry.Definitions.Select(d => d.Name).ToList());
    }

    // ── Менеджер серверов ───────────────────────────────────────────────────

    [Fact]
    public async Task Manager_ConnectAll_NamespacedTools()
    {
        await using var manager = NewManager(ServerConfig("alpha"), ServerConfig("beta"));

        await manager.ConnectAllAsync();

        Assert.Equal(2, manager.ConnectedServerNames.Count);
        var tools = manager.GetAllTools();
        Assert.Equal(6, tools.Count); // 3 тулзы × 2 сервера
        Assert.Contains(tools, t => t.NamespacedName == "alpha_echo");
        Assert.Contains(tools, t => t.NamespacedName == "beta_add");
    }

    [Fact]
    public async Task Manager_CallTool_Works()
    {
        await using var manager = NewManager(ServerConfig("test"));
        await manager.ConnectAllAsync();

        var result = await manager.CallToolAsync(
            "test", "echo", new JsonObject { ["text"] = "hi" });
        Assert.Equal("echo: hi", result);
    }

    [Fact]
    public async Task Manager_LazyReconnect_AfterProcessKilled()
    {
        await using var manager = NewManager(ServerConfig("test"));
        await manager.ConnectAllAsync();

        var first = await manager.CallToolAsync(
            "test", "echo", new JsonObject { ["text"] = "one" });
        Assert.Equal("echo: one", first);

        // Сервер «умер»: убиваем процесс и ждём выхода.
        var pid = manager.GetClient("test")!.StdioProcessId!.Value;
        using (var process = Process.GetProcessById(pid))
        {
            process.Kill(entireProcessTree: true);
        }

        await WaitUntilExitedAsync(pid);

        // Следующий вызов — ленивый реконнект (GetOrReconnect): агент не замечает.
        var second = await manager.CallToolAsync(
            "test", "echo", new JsonObject { ["text"] = "two" });
        Assert.Equal("echo: two", second);
    }

    [Fact]
    public async Task Manager_Reload_SwapsServers()
    {
        var servers = new List<McpServerConfig> { ServerConfig("alpha") };
        await using var manager = new McpServerManager(new McpOptions { HandshakeTimeoutSeconds = 15 });
        manager.ConfigProvider = () => servers;

        await manager.ConnectAllAsync();
        Assert.Single(manager.ConnectedServerNames);

        // Конфиг сменился: alpha → beta.
        servers.Clear();
        servers.Add(ServerConfig("beta"));
        var (connected, failed) = await manager.ReloadAsync();

        Assert.Equal(1, connected);
        Assert.Empty(failed);
        Assert.Equal(["beta"], manager.ConnectedServerNames);
    }

    [Fact]
    public async Task Manager_Disconnect_FiresServersChanged()
    {
        await using var manager = NewManager(ServerConfig("alpha"));
        var changes = 0;
        manager.ServersChanged += () => changes++;

        await manager.ConnectAllAsync();
        Assert.Equal(1, changes);

        await manager.DisconnectAsync("alpha");
        Assert.Empty(manager.ConnectedServerNames);
        Assert.Equal(2, changes);
    }

    // ── Регистратор + тулзы ─────────────────────────────────────────────────

    [Fact]
    public async Task Registrar_OrdersMcpNamesStably_WithoutOverridingToolPriorities()
    {
        await using var manager = NewManager(ServerConfig("z"), ServerConfig("a"));
        await manager.ConnectAllAsync();
        var registry = new InMemoryToolRegistry();
        registry.Register(new FakeTool("native"));
        registry.OrderOverrides["z_fail"] = 1;
        McpToolRegistrar.RegisterAll(registry, manager);
        Assert.Equal(["z_fail", "native", "a_add", "a_echo", "a_fail", "z_add", "z_echo"],
            registry.Definitions.Select(t => t.Name));
    }

    [Fact]
    public async Task Search_OnlyAllowedMcpTools_AreDiscoveredAndExecuted()
    {
        await using var manager = NewManager(ServerConfig("lab_ci"));
        await manager.ConnectAllAsync();
        var registry = new InMemoryToolRegistry();
        registry.Register(new FakeTool("native"));
        McpToolRegistrar.RegisterAll(registry, manager);
        var profile = JsonSerializer.Deserialize<AgentProfile>("""
            {"Id":"tester","McpSearchThreshold":2,"DeniedTools":["lab_ci_fail"]}
            """)!;
        var llm = new ScriptedLlmClient();
        llm.EnqueueToolCall("mcp_tool_search", """{"query":"сумма"}""");
        llm.EnqueueToolCall("mcp_tool_use", """{"name":"lab_ci_add","arguments":{"a":4,"b":7}}""");
        llm.EnqueueToolCall("mcp_tool_use", """{"name":"lab_ci_fail","arguments":{}}""");
        llm.EnqueueToolCall("mcp_tool_use", """{"name":"native","arguments":{}}""");
        llm.EnqueueText("готово");
        var request = new AgentLoopRequest
        {
            Profile = profile, ToolRegistry = registry, Llm = llm, Conversation = [], Context = NewContext(),
            Tools = registry.Definitions.Where(d => ToolPolicy.IsRegistryAllowed(profile, d.Name)).ToList(),
        };

        await foreach (var _ in new AgentLoop().RunAsync(request)) { }

        Assert.All(llm.Requests, r =>
        {
            Assert.Equal(["native", "mcp_tool_search", "mcp_tool_use"], r.Tools.Select(t => t.Name));
            Assert.DoesNotContain("lab_ci_fail", r.Tools[1].Description);
        });
        var replies = request.Conversation.Where(m => m.Role == ChatRole.Tool).Select(m => m.Content).ToList();
        Assert.Contains("lab_ci_add", replies[0]);
        Assert.Contains("properties", replies[0]);
        Assert.Equal("sum: 11", replies[1]);
        Assert.StartsWith("Error:", replies[2]);
        Assert.StartsWith("Error:", replies[3]);
    }

    [Theory]
    [InlineData("connect")]
    [InlineData("disconnect")]
    [InlineData("refresh-projects")]
    public async Task Search_UnrelatedRegistration_PreservesExistingCallsAndSearch(string change)
    {
        await using var manager = NewManager(ServerConfig("ci"));
        var registry = new InMemoryToolRegistry();
        manager.ServersChanged += () => McpToolRegistrar.RegisterAll(registry, manager);
        await manager.ConnectAllAsync();
        if (change == "disconnect") await manager.ConnectAsync(ServerConfig("aux"));

        var original = manager.GetClient("ci");
        Assert.NotNull(original);
        var llm = new ScriptedLlmClient();
        llm.EnqueueToolCall("mcp_tool_search", """{"query":"ci_add"}""");
        llm.EnqueueToolCall("mcp_tool_use", """{"name":"ci_add","arguments":{"a":4,"b":7}}""");
        llm.EnqueueToolCall("mcp_tool_search", """{"query":"ci_add"}""");
        llm.EnqueueToolCall("mcp_tool_search", """{"query":"aux_add"}""");
        llm.EnqueueText("готово");
        var request = new AgentLoopRequest
        {
            Profile = new AgentProfile { Id = "tester", McpSearchThreshold = 2 },
            ToolRegistry = registry, Llm = llm, Tools = registry.Definitions, Conversation = [], Context = NewContext(),
        };

        var changed = false;
        await foreach (var ev in new AgentLoop().RunAsync(request))
        {
            if (changed || ev is not ToolCallFinishedEvent { Name: "mcp_tool_search" }) continue;
            changed = true;
            if (change == "connect")
                Assert.NotNull(await manager.ConnectAsync(ServerConfig("aux")));
            else if (change == "disconnect")
                await manager.DisconnectAsync("aux");
            else
                McpToolRegistrar.RegisterAll(registry, manager);
        }

        Assert.Same(original, manager.GetClient("ci"));
        var replies = request.Conversation.Where(m => m.Role == ChatRole.Tool).Select(m => m.Content).ToList();
        Assert.Contains("ci_add", replies[0]);
        Assert.Equal("sum: 11", replies[1]);
        Assert.Equal(replies[0], replies[2]);
        Assert.Equal("[]", replies[3]);
        Assert.Equal(change == "connect", registry.Definitions.Any(d => d.Name == "aux_add"));
        Assert.Equal(registry.Definitions.Select(d => d.Name).Order(StringComparer.Ordinal),
            registry.Definitions.Select(d => d.Name));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(3, false)]
    [InlineData(2, true)]
    [InlineData(2, true, "deny")]
    [InlineData(2, true, "reload")]
    [InlineData(2, true, "refresh-schema")]
    public async Task Search_KeepsPinsDirectAndRejectsStaleTargets(
        int threshold, bool enabled, string change = "remove")
    {
        await using var manager = NewManager(ServerConfig("ci"));
        await manager.ConnectAllAsync();
        var registry = new InMemoryToolRegistry();
        McpToolRegistrar.RegisterAll(registry, manager);
        var profile = JsonSerializer.Deserialize<AgentProfile>($$"""
            {"Id":"tester","McpSearchThreshold":{{threshold}},"DirectMcpTools":["ci_echo"]}
            """)!;
        var llm = new ScriptedLlmClient();
        llm.EnqueueToolCall("mcp_tool_search", """{"query":"ci_add"}""");
        llm.EnqueueToolCall("mcp_tool_use", """{"name":"ci_add","arguments":{"a":4,"b":7}}""");
        llm.EnqueueText("готово");
        var request = new AgentLoopRequest
        {
            Profile = profile, ToolRegistry = registry, Llm = llm, Tools = registry.Definitions,
            Conversation = [], Context = NewContext(),
        };
        await foreach (var ev in new AgentLoop().RunAsync(request))
        {
            if (ev is ToolCallFinishedEvent { Name: "mcp_tool_search" })
            {
                if (change == "deny")
                    profile.DeniedTools.Add("ci_add");
                else if (change is "reload" or "refresh-schema")
                {
                    var before = manager.GetClient("ci")!;
                    if (change == "reload")
                    {
                        await manager.ReloadAsync();
                        Assert.NotSame(before, manager.GetClient("ci"));
                    }
                    else
                    {
                        await before.RefreshToolsAsync();
                    }

                    McpToolRegistrar.RegisterAll(registry, manager);
                }
                else
                    registry.UnregisterWhere(t => t is McpTool);
            }
        }

        Assert.All(llm.Requests, r =>
        {
            Assert.Contains(r.Tools, t => t.Name == "ci_echo");
            Assert.Equal(enabled, r.Tools.Any(t => t.Name == "mcp_tool_search"));
            Assert.Equal(!enabled, r.Tools.Any(t => t.Name == "ci_add"));
        });
        Assert.StartsWith("Error:", request.Conversation[3].Content);
    }

    [Fact]
    public async Task Registrar_NamespacesAndExecutes()
    {
        await using var manager = NewManager(ServerConfig("test"));
        await manager.ConnectAllAsync();
        var registry = new InMemoryToolRegistry();

        var (registered, warnings) = McpToolRegistrar.RegisterAll(registry, manager);

        Assert.Equal(3, registered);
        Assert.Empty(warnings);
        Assert.Contains(registry.Definitions, d => d.Name == "test_echo");

        var definition = registry.Definitions.First(d => d.Name == "test_echo");
        Assert.Contains("Эхо текста", definition.Description);

        var result = await registry.ExecuteAsync("test_echo", """{"text":"привет"}""", NewContext());
        Assert.Equal("echo: привет", result);
    }

    [Fact]
    public async Task Registrar_BuiltinCollision_WarnsAndKeepsBuiltin()
    {
        await using var manager = NewManager(ServerConfig("test"));
        await manager.ConnectAllAsync();
        var registry = new InMemoryToolRegistry();
        registry.Register(new FakeTool("test_echo", "builtin"));

        var (registered, warnings) = McpToolRegistrar.RegisterAll(registry, manager);

        // echo сконфликтовал → warn+skip; add/fail зарегистрированы; builtin
        // выжил (очистка type-aware, префиксная не съела бы его молча).
        Assert.Equal(2, registered);
        Assert.Single(warnings);
        Assert.Contains("test_echo", warnings[0]);

        var result = await registry.ExecuteAsync("test_echo", "{}", NewContext());
        Assert.Equal("builtin", result);
    }

    [Fact]
    public async Task Registrar_StaleToolsRemoved_WhenServerGone()
    {
        await using var manager = NewManager(ServerConfig("test"));
        await manager.ConnectAllAsync();
        var registry = new InMemoryToolRegistry();
        McpToolRegistrar.RegisterAll(registry, manager);
        Assert.Contains(registry.Definitions, d => d.Name == "test_echo");

        // Сервер отключён (выключен из конфига) — перерегистрация чистит висящие тулзы.
        await manager.DisconnectAsync("test");
        McpToolRegistrar.RegisterAll(registry, manager);

        Assert.DoesNotContain(registry.Definitions, d => d.Name.StartsWith("test_", StringComparison.Ordinal));
    }

    [Fact]
    public async Task McpTool_BadJson_ErrorText()
    {
        await using var manager = NewManager(ServerConfig("test"));
        await manager.ConnectAllAsync();
        var registry = new InMemoryToolRegistry();
        McpToolRegistrar.RegisterAll(registry, manager);

        var result = await registry.ExecuteAsync("test_echo", "{ это не json", NewContext());
        Assert.Equal("Error: аргументы — невалидный JSON", result);
    }

    [Fact]
    public async Task McpStatusTool_ListsServers()
    {
        await using var manager = NewManager(ServerConfig("test"));
        var status = new McpStatusTool(manager);

        var empty = await status.ExecuteAsync("{}", NewContext());
        Assert.Contains("не подключены", empty);

        await manager.ConnectAllAsync();
        var filled = await status.ExecuteAsync("{}", NewContext());
        Assert.Contains("test", filled);
        Assert.Contains("3 тулз", filled);
    }

    [Fact]
    public async Task McpReloadTool_Reconnects()
    {
        await using var manager = NewManager(ServerConfig("test"));
        var reload = new McpReloadTool(manager);

        var result = await reload.ExecuteAsync("{}", NewContext());
        Assert.Contains("подключено 1", result);
        Assert.Contains("test", result);
    }

    private static ToolContext NewContext() => new() { AgentId = AgentId.New() };

    private static async Task WaitUntilExitedAsync(int pid, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.HasExited)
                {
                    return;
                }
            }
            catch (ArgumentException)
            {
                return; // процесса уже нет
            }

            await Task.Delay(50);
        }
    }

    private sealed class FakeTool : ITool
    {
        private readonly string _result;

        public FakeTool(string name, string result = "ok")
        {
            _result = result;
            Definition = new ToolDefinition { Name = name, Description = name };
        }

        public ToolDefinition Definition { get; }

        public Task<string> ExecuteAsync(
            string argumentsJson,
            ToolContext context,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_result);
    }
}
