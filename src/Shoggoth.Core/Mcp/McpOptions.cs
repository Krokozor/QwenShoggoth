namespace Shoggoth.Core.Mcp;

/// <summary>
/// Лимиты MCP-подсистемы (config/mcp.json → options; дефолты — константы QP:
/// handshake 15 с, stderr-лог 1 МБ, хвост 8 КБ). CallTimeoutSeconds у QP — 1860 с
/// под их relay worst case (120+1800); у нас relay нет — 300 с.
/// </summary>
public sealed class McpOptions
{
    /// <summary>Бюджет handshake + tools/list (сек).</summary>
    public int HandshakeTimeoutSeconds { get; set; } = 15;

    /// <summary>Таймаут tools/call (сек). Сериальный канал: висящий вызов
    /// блокирует последующие вызовы этого сервера до таймаута (урок QP №7).</summary>
    public int CallTimeoutSeconds { get; set; } = 300;

    /// <summary>Порог ротации stderr-лога (байты): переполнение → .1 (старый затирается).</summary>
    public long StderrLogMaxBytes { get; set; } = 1_000_000;

    /// <summary>Бюджет in-memory хвоста stderr (байты) — для диагностики таймаутов.</summary>
    public int StderrTailBytes { get; set; } = 8192;

    /// <summary>Каталог stderr-логов (host wires: logs/mcp). Пусто — файлового лога нет.</summary>
    public string? StderrLogDirectory { get; set; }

    /// <summary>Неположительные значения → дефолты (паттерн ToolLimitsOptions.Sanitize).</summary>
    public void Sanitize()
    {
        // Дефолты — из инициализаторов класса (единый источник, не дубль чисел).
        var defaults = new McpOptions();
        if (HandshakeTimeoutSeconds <= 0)
        {
            HandshakeTimeoutSeconds = defaults.HandshakeTimeoutSeconds;
        }

        if (CallTimeoutSeconds <= 0)
        {
            CallTimeoutSeconds = defaults.CallTimeoutSeconds;
        }

        if (StderrLogMaxBytes <= 0)
        {
            StderrLogMaxBytes = defaults.StderrLogMaxBytes;
        }

        if (StderrTailBytes <= 0)
        {
            StderrTailBytes = defaults.StderrTailBytes;
        }
    }
}

/// <summary>Содержимое config/mcp.json: серверы + опции.</summary>
public sealed class McpConfig
{
    public List<McpServerConfig> Servers { get; set; } = [];

    public McpOptions Options { get; set; } = new();
}
