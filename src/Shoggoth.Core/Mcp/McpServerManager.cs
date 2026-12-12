namespace Shoggoth.Core.Mcp;

/// <summary>
/// Жизненный цикл MCP-серверов (порт QP McpServerManager, упрощённый — план
/// docs/internal/plans/MCP.md решение 3): БЕЗ фонового авто-реконнект-лупа —
/// ленивый реконнект при вызове (GetOrReconnect) + mcp_reload для конфига.
/// Соединения глобальны на хост; регистрацию тулз в реестры проектов делает
/// McpToolRegistrar по событию <see cref="ServersChanged"/>.
///
/// Конкурентность: ConnectAsync на один сервер сериализован через _connecting
/// (параллельные вызовы делят один in-flight task — урок QP «await СТРОГО
/// вне lock»); IO (handshake/kill) — вне лока.
/// </summary>
public sealed class McpServerManager : IAsyncDisposable
{
    private readonly McpOptions _options;
    private readonly Action<string>? _log;
    private readonly Action<string>? _announce;
    private readonly object _gate = new();
    private readonly Dictionary<string, McpClient> _clients = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task<McpClient?>> _connecting = new(StringComparer.OrdinalIgnoreCase);

    public McpServerManager(
        McpOptions options,
        Action<string>? log = null,
        Action<string>? announce = null)
    {
        _options = options;
        _log = log;
        _announce = announce;
    }

    /// <summary>
    /// Провайдер актуального списка включённых серверов (host wires: чтение
    /// config/mcp.json — reload подхватывает правки файла без рестарта).
    /// </summary>
    public Func<IReadOnlyList<McpServerConfig>> ConfigProvider { get; set; } = () => [];

    /// <summary>
    /// Состав серверов изменился (подключение/отключение/reload/ленивый
    /// реконнект) — host перерегистрирует тулзы во все живые реестры проектов.
    /// </summary>
    public event Action? ServersChanged;

    public IReadOnlyList<string> ConnectedServerNames
    {
        get { lock (_gate) return _clients.Keys.ToList(); }
    }

    public McpClient? GetClient(string serverName)
    {
        lock (_gate)
        {
            return _clients.TryGetValue(serverName, out var client) ? client : null;
        }
    }

    /// <summary>Подключить все включённые серверы из конфига (startup/mcp_reload).</summary>
    public async Task ConnectAllAsync(CancellationToken cancellationToken = default)
    {
        foreach (var config in ConfigProvider())
        {
            await ConnectAsync(config, cancellationToken);
        }
    }

    /// <summary>
    /// Подключить один сервер: живой — сразу; in-flight — дождаться; мёртвый/
    /// отсутствующий — пересоздать. Провал — null (announce + log, хост не роняем).
    /// </summary>
    public async Task<McpClient?> ConnectAsync(McpServerConfig config, CancellationToken cancellationToken = default)
    {
        Task<McpClient?>? connecting;
        McpClient? existing;
        lock (_gate)
        {
            if (_clients.TryGetValue(config.Name, out var found) && found.IsConnected)
            {
                existing = found;
                connecting = null;
            }
            else if (_connecting.TryGetValue(config.Name, out var inflight))
            {
                existing = null;
                connecting = inflight;
            }
            else
            {
                existing = null;
                connecting = ConnectCoreAsync(config, cancellationToken);
                _connecting[config.Name] = connecting;
            }
        }

        if (existing is not null)
        {
            return existing;
        }

        if (connecting is null)
        {
            return null;
        }

        try
        {
            return await connecting;
        }
        finally
        {
            lock (_gate)
            {
                // Удаляем ТОЛЬКО свою задачу: пока await не завершился, другой
                // вызывающий мог уже снять запись и запустить новое подключение
                // (заменив её) — слепой Remove осиротил бы in-flight задачу,
                // и следующий вызывающий стартовал бы дубль-соединение.
                if (_connecting.TryGetValue(config.Name, out var current)
                    && ReferenceEquals(current, connecting))
                {
                    _connecting.Remove(config.Name);
                }
            }
        }
    }

    private async Task<McpClient?> ConnectCoreAsync(McpServerConfig config, CancellationToken cancellationToken)
    {
        McpClient? stale;
        McpClient client;
        lock (_gate)
        {
            stale = _clients.TryGetValue(config.Name, out var existing) && !existing.IsConnected
                ? existing
                : null;
            if (stale is not null)
            {
                _clients.Remove(config.Name);
            }

            client = new McpClient(config, _options, _log, _announce);
            _clients[config.Name] = client;
        }

        if (stale is not null)
        {
            await stale.DisposeAsync();
        }

        try
        {
            await client.InitializeAsync(cancellationToken);
            // Префикс «[mcp]» навешивает host-колбэк логирования — здесь не дублируем.
            _log?.Invoke($"'{config.Name}' подключён: {client.Tools.Count} тулз");
            ServersChanged?.Invoke();
            return client;
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                if (ReferenceEquals(_clients.GetValueOrDefault(config.Name), client))
                {
                    _clients.Remove(config.Name);
                }
            }

            await client.DisposeAsync();
            // Честность провалов (урок QP №9): агент не должен «молча работать
            // без части способностей» — announce в консоль/события хоста.
            _announce?.Invoke($"MCP-сервер '{config.Name}' не подключился: {ex.Message}");
            _log?.Invoke($"'{config.Name}' ошибка подключения: {ex}");
            return null;
        }
    }

    public async Task DisconnectAsync(string serverName, CancellationToken cancellationToken = default)
    {
        McpClient? client;
        lock (_gate)
        {
            if (!_clients.TryGetValue(serverName, out client))
            {
                return;
            }

            _clients.Remove(serverName);
        }

        await client.DisposeAsync();
        _log?.Invoke($"'{serverName}' отключён");
        ServersChanged?.Invoke();
    }

    public async Task DisconnectAllAsync(CancellationToken cancellationToken = default)
    {
        List<McpClient> clients;
        lock (_gate)
        {
            clients = _clients.Values.ToList();
            _clients.Clear();
        }

        foreach (var client in clients)
        {
            await client.DisposeAsync();
        }

        if (clients.Count > 0)
        {
            _log?.Invoke($"отключено серверов: {clients.Count}");
            ServersChanged?.Invoke();
        }
    }

    /// <summary>
    /// mcp_reload: перечитать конфиг (ConfigProvider) → отключить ВСЕ → подключить
    /// включённые. QP-семантика: «config may have changed» — полный цикл.
    /// </summary>
    public async Task<(int Connected, List<string> Failed)> ReloadAsync(CancellationToken cancellationToken = default)
    {
        await DisconnectAllAsync(cancellationToken);

        var connected = 0;
        var failed = new List<string>();
        foreach (var config in ConfigProvider())
        {
            var client = await ConnectAsync(config, cancellationToken);
            if (client is not null)
            {
                connected++;
            }
            else
            {
                failed.Add(config.Name);
            }
        }

        return (connected, failed);
    }

    /// <summary>Тулзы всех подключённых серверов: (имя в реестре {server}_{tool}, тулза, сервер).</summary>
    public IReadOnlyList<(string NamespacedName, McpToolInfo Tool, string ServerName)> GetAllTools()
    {
        lock (_gate)
        {
            return _clients.Values
                .Where(client => client.IsConnected)
                .SelectMany(client => client.Tools.Select(tool =>
                    ($"{client.Name}_{tool.Name}", tool, client.Name)))
                .ToList();
        }
    }

    /// <summary>
    /// Вызов тулзы с ленивым реконнектом (QP GetOrReconnectAsync): живой клиент —
    /// сразу; мёртвый/отсутствующий — переподключение из конфига (enabled).
    /// Сплита {server}_{tool} ЗДЕСЬ НЕТ: вызывающий передаёт пару (QP-графля №2).
    /// </summary>
    public async Task<string> CallToolAsync(
        string serverName,
        string toolName,
        System.Text.Json.Nodes.JsonObject? arguments,
        CancellationToken cancellationToken = default)
    {
        var client = await GetOrReconnectAsync(serverName, cancellationToken);
        return await client.CallToolAsync(toolName, arguments, cancellationToken);
    }

    internal async Task<string> CallSelectedAsync(
        string serverName, string toolName, System.Text.Json.Nodes.JsonObject arguments,
        McpSelection selection, Func<string, string>? save, CancellationToken cancellationToken)
    {
        var client = await GetOrReconnectAsync(serverName, cancellationToken);
        if (!client.AllowsSelection(toolName)) return "Error: выборка для этой операции отключена";
        return await client.CallToolAsync(toolName, arguments, result => selection.Format(result, save), cancellationToken);
    }

    private async Task<McpClient> GetOrReconnectAsync(string serverName, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_clients.TryGetValue(serverName, out var client) && client.IsConnected)
            {
                return client;
            }
        }

        var config = ConfigProvider().FirstOrDefault(c =>
            string.Equals(c.Name, serverName, StringComparison.OrdinalIgnoreCase));
        if (config is null)
        {
            throw new McpException(-1,
                $"MCP-сервера '{serverName}' нет в конфиге (или он выключен)");
        }

        var connected = await ConnectAsync(config, cancellationToken);
        if (connected is null)
        {
            throw new McpException(-1, $"не удалось переподключить MCP-сервер '{serverName}'");
        }

        return connected;
    }

    public async ValueTask DisposeAsync() => await DisconnectAllAsync();
}
