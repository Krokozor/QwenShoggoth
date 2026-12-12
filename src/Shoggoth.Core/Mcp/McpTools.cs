using Shoggoth.Core.Llm;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Mcp;

/// <summary>
/// mcp_status — состояние MCP-серверов (порт QP McpTools): имя, идентичность,
/// транспорт, число тулз, stderr-диагностика. Честность провалов: «нет
/// подключённых серверов» — явный ответ, а не пустота (урок QP №9).
/// </summary>
[Tool(ToolNames.McpStatus,
    "MCP server status: name, version, transport, tool count, stderr diagnostics. " +
    "Tools of connected servers are available as {server}_{tool}.")]
public sealed class McpStatusTool : ITool
{
    /// <summary>Параметров нет.</summary>
    public sealed class Args
    {
    }

    private readonly McpServerManager _manager;

    public McpStatusTool(McpServerManager manager) => _manager = manager;

    public ToolDefinition Definition { get; } = ToolSchema.From<McpStatusTool>();

    public Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        var names = _manager.ConnectedServerNames;
        if (names.Count == 0)
        {
            return Task.FromResult(
                "MCP-серверы не подключены. Проверь config/mcp.json и выполни mcp_reload.");
        }

        var lines = new List<string>();
        foreach (var name in names)
        {
            var client = _manager.GetClient(name);
            if (client is null)
            {
                continue;
            }

            var identity = client.ServerInfo is { } info
                ? $"{info.Name} v{info.Version}"
                : "идентичность неизвестна";
            var state = client.Initialized ? "подключён" : "handshake не завершён";
            lines.Add($"🔌 {name} ({identity}) — {client.Tools.Count} тулз, " +
                      $"транспорт: {client.Transport}, {state}");
            if (client.StderrLineCount > 0)
            {
                lines.Add($"   stderr: {client.StderrLineCount} строк" +
                          (client.StderrLogPath is null ? "" : $" ({client.StderrLogPath})"));
            }
        }

        return Task.FromResult(string.Join("\n", lines));
    }
}

/// <summary>
/// mcp_reload — перечитать конфиг и переподключить всё (порт QP McpReloadTool):
/// disconnect ALL → connect enabled → отчёт. После reload тулзы перерегистрируются
/// автоматически (ServersChanged → host-обработчик).
/// </summary>
[Tool(ToolNames.McpReload,
    "Reload the MCP config (config/mcp.json): disconnect all servers, connect the " +
    "enabled ones, re-register tools. Apply after config edits or when a server " +
    "died / stopped responding.")]
public sealed class McpReloadTool : ITool
{
    /// <summary>Параметров нет.</summary>
    public sealed class Args
    {
    }

    private readonly McpServerManager _manager;

    public McpReloadTool(McpServerManager manager) => _manager = manager;

    public ToolDefinition Definition { get; } = ToolSchema.From<McpReloadTool>();

    public async Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        var (connected, failed) = await _manager.ReloadAsync(cancellationToken);

        var lines = new List<string> { $"MCP reload: подключено {connected}" };
        foreach (var name in _manager.ConnectedServerNames)
        {
            var client = _manager.GetClient(name);
            lines.Add($"  🔌 {name}: {client?.Tools.Count ?? 0} тулз");
        }

        foreach (var name in failed)
        {
            lines.Add($"  ✗ {name}: не подключился (см. mcp_status и stderr-логи)");
        }

        return string.Join("\n", lines);
    }
}
