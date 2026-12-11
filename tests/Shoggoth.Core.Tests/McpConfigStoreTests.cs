using Shoggoth.Core.Mcp;
using Shoggoth.Infrastructure.Config;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Стор config/mcp.json (паттерн ToolLimitsStore: отсутствующий/битый файл →
/// дефолты + предупреждение, хост не падает) + валидация записей серверов
/// (правила QP SetSettingTool.ValidateMcpServers).
/// </summary>
public class McpConfigStoreTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_mcp_cfg_" + Guid.NewGuid().ToString("N")[..8]);

    private string Path_(string name = "mcp.json") => Path.Combine(_root, name);

    [Fact]
    public void Load_MissingFile_Defaults()
    {
        var warnings = new List<string>();
        var config = McpConfigStore.Load(Path_(), warnings.Add);

        Assert.Empty(config.Servers);
        Assert.Equal(15, config.Options.HandshakeTimeoutSeconds);
        Assert.Empty(warnings);
    }

    [Fact]
    public void Load_CorruptFile_DefaultsWithWarning()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path_(), "{ это не json");

        var warnings = new List<string>();
        var config = McpConfigStore.Load(Path_(), warnings.Add);

        Assert.Empty(config.Servers);
        Assert.Contains("mcp.json", warnings.Single());
    }

    [Fact]
    public void Load_ValidFile_ParsesAndSanitizes()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path_(), """
        {
          "servers": [
            { "name": "test", "enabled": true, "transport": "stdio",
              "command": "python", "args": ["server.py"], "description": "тест" }
          ],
          "options": { "handshakeTimeoutSeconds": -5, "callTimeoutSeconds": 0 }
        }
        """);

        var config = McpConfigStore.Load(Path_());

        var server = Assert.Single(config.Servers);
        Assert.Equal("test", server.Name);
        Assert.Equal("python", server.Command);
        Assert.Equal(["server.py"], server.Args);
        // Неположительные значения → дефолты (Sanitize).
        Assert.Equal(15, config.Options.HandshakeTimeoutSeconds);
        Assert.Equal(300, config.Options.CallTimeoutSeconds);
    }

    [Fact]
    public void Load_InvalidAndDuplicateServers_SkippedWithWarnings()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path_(), """
        {
          "servers": [
            { "name": "good_1", "transport": "stdio", "command": "dotnet" },
            { "name": "Bad Name", "transport": "stdio", "command": "dotnet" },
            { "name": "no_command", "transport": "stdio" },
            { "name": "http_no_url", "transport": "http" },
            { "name": "good_1", "transport": "stdio", "command": "dup" },
            { "name": "ok", "transport": "http", "url": "http://x/mcp" }
          ]
        }
        """);

        var warnings = new List<string>();
        var config = McpConfigStore.Load(Path_(), warnings.Add);

        // Выжили: good_1 (первый) и ok. Дубликат good_1 — пропуск (второй не выиграл).
        Assert.Equal(["good_1", "ok"], config.Servers.Select(s => s.Name));
        Assert.Equal(4, warnings.Count); // Bad Name + no_command + http_no_url + дубликат
    }

    [Fact]
    public void Save_Load_RoundTrip()
    {
        Directory.CreateDirectory(_root);
        var path = Path_();
        var config = new McpConfig
        {
            Servers =
            [
                new McpServerConfig
                {
                    Name = "blender",
                    Enabled = false,
                    Transport = "stdio",
                    Command = "python",
                    Args = ["-m", "blmcp"],
                    Env = { ["BLENDER_MCP_PORT"] = "10064" },
                    Description = "Blender",
                },
            ],
            Options = new McpOptions { CallTimeoutSeconds = 42 },
        };

        McpConfigStore.Save(path, config);
        var loaded = McpConfigStore.Load(path);

        var server = Assert.Single(loaded.Servers);
        Assert.Equal("blender", server.Name);
        Assert.False(server.Enabled);
        Assert.Equal(["-m", "blmcp"], server.Args);
        Assert.Equal("10064", server.Env["BLENDER_MCP_PORT"]);
        Assert.Equal(42, loaded.Options.CallTimeoutSeconds);
    }

    [Theory]
    [InlineData("", "имя")]
    [InlineData("Bad Name", "имя")]
    [InlineData("1abc", "имя")]
    public void Validate_BadNames_Error(string name, string _)
    {
        var config = new McpServerConfig { Name = name, Command = "x" };
        Assert.NotNull(config.Validate());
    }

    [Theory]
    [InlineData("blender")]
    [InlineData("test_2")]
    [InlineData("hf")]
    public void Validate_GoodNames_Ok(string name)
    {
        var config = new McpServerConfig { Name = name, Command = "x" };
        Assert.Null(config.Validate());
    }

    [Fact]
    public void Validate_TransportRules()
    {
        Assert.NotNull(new McpServerConfig
            { Name = "x", Transport = "grpc", Command = "y" }.Validate());
        Assert.NotNull(new McpServerConfig
            { Name = "x", Transport = "stdio", Command = "" }.Validate());
        Assert.NotNull(new McpServerConfig
            { Name = "x", Transport = "http", Url = "" }.Validate());
        Assert.Null(new McpServerConfig
            { Name = "x", Transport = "http", Url = "http://a/mcp" }.Validate());
        Assert.Null(new McpServerConfig
            { Name = "x", Transport = "stdio", Command = "dotnet" }.Validate());
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }
}
