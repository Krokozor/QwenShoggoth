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
    /// Перерегистрировать MCP-тулзы: снять ВСЕ MCP-тулзы (включая сервера,
    /// которые отключились/выключены из конфига — висящих тулз не оставляем),
    /// затем зарегистрировать тулзы подключённых серверов. Builtin'ы не
    /// трогаются (проверка типа). Идемпотентна: вызывается при создании
    /// контейнера, на ServersChanged и после reload.
    /// </summary>
    public static (int Registered, List<string> Warnings) RegisterAll(
        IToolRegistry registry,
        McpServerManager manager)
    {
        var warnings = new List<string>();
        var registered = 0;

        registry.UnregisterWhere(tool => tool is McpTool);

        // Порядок подключения серверов не должен менять префикс запроса.
        // Реестр применит OrderOverrides поверх этого порядка регистрации.
        foreach (var (namespacedName, tool, serverName) in manager.GetAllTools()
                     .OrderBy(t => t.NamespacedName, StringComparer.Ordinal))
        {
            var mcpTool = new McpTool(namespacedName, tool, serverName, manager);
            if (registry.TryRegister(mcpTool))
            {
                registered++;
            }
            else
            {
                warnings.Add(
                    $"MCP-тулз '{namespacedName}' (сервер '{serverName}') пропущен: имя " +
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
    private readonly McpServerManager _manager;
    private readonly string _serverName;
    private readonly string _toolName;

    public McpTool(
        string namespacedName,
        McpToolInfo tool,
        string serverName,
        McpServerManager manager)
    {
        _manager = manager;
        _serverName = serverName;
        _toolName = tool.Name;
        Definition = new ToolDefinition
        {
            Name = namespacedName,
            Description = tool.Description,
            // Схема MCP — как есть (QP: verbatim pass-through); дефолт — пустой объект.
            ParametersJsonSchema = tool.InputSchema?.ToJsonString() ?? "{\"type\":\"object\"}",
        };
    }

    public ToolDefinition Definition { get; }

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
            return await _manager.CallToolAsync(_serverName, _toolName, arguments, cancellationToken);
        }
        catch (McpException ex)
        {
            return $"MCP error [{ex.Code}]: {ex.Message}";
        }
    }
}
