using System.Text.RegularExpressions;

namespace Shoggoth.Core.Mcp;

/// <summary>
/// Конфигурация MCP-сервера (config/mcp.json, порт QP McpServerConfig).
/// Правила валидации — QP SetSettingTool.ValidateMcpServers: имя
/// ^[a-z][a-z0-9_]*$, transport ∈ {stdio, http}, stdio требует Command,
/// http требует Url. Уникальность имён проверяет стор (Load).
/// </summary>
public sealed class McpServerConfig
{
    private static readonly Regex NamePattern = new("^[a-z][a-z0-9_]*$", RegexOptions.Compiled);

    public string Name { get; set; } = "";

    public bool Enabled { get; set; } = true;

    /// <summary>Имена операций сервера без префикса, для которых доступна локальная выборка.</summary>
    public List<string> SelectableTools { get; set; } = [];

    /// <summary>"stdio" | "http" (дефолт — stdio).</summary>
    public string Transport { get; set; } = "stdio";

    /// <summary>
    /// Исполняемый файл (stdio). На Windows npm-shims (.cmd/.ps1) не исполняются
    /// через Process.Start — указывать .exe (урок QP, docs/MCP.md).
    /// </summary>
    public string Command { get; set; } = "";

    public List<string> Args { get; set; } = [];

    public Dictionary<string, string> Env { get; set; } = [];

    /// <summary>URL (http).</summary>
    public string Url { get; set; } = "";

    /// <summary>Описание — для mcp_status и UI настроек.</summary>
    public string Description { get; set; } = "";

    public bool IsStdio => !string.Equals(Transport, "http", StringComparison.OrdinalIgnoreCase);

    /// <summary>Валидность записи: текст ошибки для конфига/UI, null — валидна.</summary>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Name) || !NamePattern.IsMatch(Name))
        {
            return $"имя '{Name}' должно соответствовать ^[a-z][a-z0-9_]*$";
        }

        if (!string.Equals(Transport, "stdio", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(Transport, "http", StringComparison.OrdinalIgnoreCase))
        {
            return $"сервер '{Name}': transport '{Transport}' — только stdio или http";
        }

        if (IsStdio && string.IsNullOrWhiteSpace(Command))
        {
            return $"сервер '{Name}': stdio требует Command";
        }

        if (!IsStdio && string.IsNullOrWhiteSpace(Url))
        {
            return $"сервер '{Name}': http требует Url";
        }

        return null;
    }
}
