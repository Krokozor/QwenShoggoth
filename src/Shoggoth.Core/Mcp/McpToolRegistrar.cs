using System.Text.Json;
using System.Text.Json.Nodes;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Mcp;

/// <summary>
/// Регистрация MCP-тулз в реестре проекта (порт QP McpToolRegistrar): имена
/// {server}_{tool}, замыкание захватывает пару (server, tool) — сплита имён нет
/// вовсе (графля QP №2: сплит по первому '_' ломает сервера с '_' в имени).
/// Коллизия с builtin → warn+skip (урок QP №13: builtin'ы Register'ят с throw,
/// MCP — TryRegister; тихий last-wins скрыл бы возможность).
/// </summary>
public static class McpToolRegistrar
{
    /// <summary>
    /// Обновить MCP-каталог в порядке имён. Неизменные операции сохраняют
    /// идентичность для уже начатых ходов, даже если изменился соседний сервер.
    /// </summary>
    public static (int Registered, List<string> Warnings) RegisterAll(
        IToolRegistry registry,
        McpServerManager manager)
    {
        if (registry is InMemoryToolRegistry memory)
        {
            // Снимок для запроса и поиск по имени не должны видеть частичную перерегистрацию.
            lock (memory.RegistrationGate)
            {
                return Refresh(registry, manager);
            }
        }

        return Refresh(registry, manager);
    }

    private static (int Registered, List<string> Warnings) Refresh(
        IToolRegistry registry, McpServerManager manager)
    {
        var warnings = new List<string>();
        var registered = 0;
        var tools = new List<(McpTool Tool, string Server)>();
        foreach (var (name, info, server) in manager.GetAllTools()
                     .OrderBy(t => t.NamespacedName, StringComparer.Ordinal))
        {
            var next = new McpTool(name, info, server, manager);
            if (registry is InMemoryToolRegistry memory && memory.Find(name) is McpTool previous
                && previous.SameOperation(next))
            {
                next = previous;
            }

            tools.Add((next, server));
        }

        registry.UnregisterWhere(tool => tool is McpTool);
        foreach (var (mcpTool, serverName) in tools)
        {
            if (registry.TryRegister(mcpTool))
            {
                registered++;
            }
            else
            {
                warnings.Add(
                    $"MCP-тулз '{mcpTool.Definition.Name}' (сервер '{serverName}') пропущен: имя " +
                    "конфликтует с builtin-тулзой. Переименуйте MCP-сервер или тулзу на сервере.");
            }
        }

        return (registered, warnings);
    }
}

/// <summary>
/// Тулза-обёртка MCP-вызова: ExecuteAsync парсит аргументы (JSON-строка модели —
/// типы сохраняются, OpenAI-путь не стрингифицирует) и зовёт менеджер парой
/// (server, tool). Ошибки — текст (агент восстановим); OCE пробрасывается
/// (правило реестра §16.6: отмена хода ≠ ошибка тулзы).
/// </summary>
public sealed class McpTool : ITool
{
    private readonly McpToolInfo _source;
    private readonly McpServerManager _manager;
    private readonly string _serverName;
    private readonly string _toolName;
    private readonly bool _canSelect;

    public McpTool(
        string namespacedName,
        McpToolInfo tool,
        string serverName,
        McpServerManager manager)
    {
        _source = tool;
        _manager = manager;
        _serverName = serverName;
        _toolName = tool.Name;
        var extended = manager.GetClient(serverName)?.AllowsSelection(tool.Name) == true
            ? McpSelection.ExtendSchema(tool.InputSchema) : null;
        _canSelect = extended is not null;
        Definition = new ToolDefinition
        {
            Name = namespacedName,
            Description = tool.Description,
            ParametersJsonSchema = (extended ?? tool.InputSchema)?.ToJsonString() ?? "{\"type\":\"object\"}",
        };
    }

    public ToolDefinition Definition { get; }

    // Один tools/list создаёт свой набор McpToolInfo. При реконнекте или
    // обновлении списка даже одноимённая операция получает новый экземпляр.
    internal bool SameOperation(McpTool other) =>
        ReferenceEquals(_manager, other._manager) && ReferenceEquals(_source, other._source)
        && _serverName == other._serverName && Definition == other.Definition;

    public async Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        JsonObject? arguments = null;
        if (!string.IsNullOrWhiteSpace(argumentsJson))
        {
            try
            {
                arguments = JsonNode.Parse(argumentsJson) as JsonObject;
            }
            catch (JsonException)
            {
                return "Error: аргументы — невалидный JSON";
            }
        }

        try
        {
            if (_canSelect && arguments is not null && arguments.Remove(McpSelection.Argument, out var query))
            {
                McpSelection selection;
                try
                {
                    selection = McpSelection.Parse(query);
                }
                catch (JsonException ex)
                {
                    return $"Error: некорректная выборка до вызова MCP: {ex.Message}";
                }

                return await _manager.CallSelectedAsync(
                    _serverName, _toolName, arguments, selection, context.SaveAttachment, cancellationToken);
            }

            return await _manager.CallToolAsync(_serverName, _toolName, arguments, cancellationToken);
        }
        catch (McpException ex)
        {
            return $"MCP error [{ex.Code}]: {ex.Message}";
        }
    }
}
