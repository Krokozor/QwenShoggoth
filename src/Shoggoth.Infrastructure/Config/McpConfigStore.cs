using System.Text.Json;
using Shoggoth.Core.IO;
using Shoggoth.Core.Mcp;
using Shoggoth.Core.Serialization;
using Shoggoth.Infrastructure.Storage;

namespace Shoggoth.Infrastructure.Config;

/// <summary>
/// Хранилище MCP-конфига (config/mcp.json). Битый файл → дефолты с
/// предупреждением (та же политика, что у ToolLimitsStore: конфиг пользователя
/// не затирается молча, но и не роняет хост). Невалидные записи серверов
/// пропускаются с предупреждением; дубликаты имён — первый выигрывает.
/// </summary>
public static class McpConfigStore
{
    /// <summary>Загрузить конфиг; отсутствующий/битый файл → дефолты McpConfig.</summary>
    public static McpConfig Load(string path, Action<string>? warning = null)
    {
        if (!File.Exists(path))
        {
            return new McpConfig();
        }

        try
        {
            var config = JsonSerializer.Deserialize<McpConfig>(
                File.ReadAllText(path), DomainJson.Options) ?? new McpConfig();
            config.Options.Sanitize();
            ValidateServers(config, warning);
            return config;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            var reason = ex is JsonException
                ? "битый JSON"
                : $"сбой чтения ({ex.GetType().Name})";
            warning?.Invoke($"mcp.json: {reason} — дефолтный MCP-конфиг ({ex.Message})");
            return new McpConfig();
        }
    }

    /// <summary>Сохранить (читаемый вид: отступы — файл правят и люди, и UI).</summary>
    public static void Save(string path, McpConfig config) =>
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(config, JsonFileStore.Options));

    /// <summary>
    /// Валидация записей: невалидные → пропуск с предупреждением (хост не падает
    /// из-за опечатки в конфиге), дубликаты имён → первый выигрывает.
    /// </summary>
    private static void ValidateServers(McpConfig config, Action<string>? warning)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var valid = new List<McpServerConfig>();
        foreach (var server in config.Servers)
        {
            var error = server.Validate();
            if (error is not null)
            {
                warning?.Invoke($"mcp.json: сервер пропущен — {error}");
                continue;
            }

            if (!seen.Add(server.Name))
            {
                warning?.Invoke($"mcp.json: сервер '{server.Name}' — дубликат, пропущен");
                continue;
            }

            valid.Add(server);
        }

        config.Servers = valid;
    }
}
