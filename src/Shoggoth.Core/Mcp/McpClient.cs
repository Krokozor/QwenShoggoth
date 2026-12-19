using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Shoggoth.Core.Mcp;

/// <summary>Тула MCP (элемент tools/list).</summary>
public sealed record McpToolInfo(string Name, string Description, JsonNode? InputSchema);

/// <summary>Идентичность сервера (initialize → serverInfo).</summary>
public sealed record McpServerInfo(string Name, string Version);

/// <summary>
/// Ошибка MCP-протокола (транспорт/протокол/сервер). Code — JSON-RPC код ошибки
/// или HTTP-статус; -1 — локальная (таймаут, пустой ответ, обрыв).
/// </summary>
public sealed class McpException : Exception
{
    public McpException(int code, string message) : base(message) => Code = code;

    public int Code { get; }
}

/// <summary>
/// MCP-клиент на один сервер (порт QP McpClient, hand-rolled JSON-RPC 2.0
/// построчный — без SDK). Транспорт: stdio (дочерний процесс) или http
/// (Streamable HTTP, упрощённый: один запрос/ответ, без стриминг-соединения).
///
/// Уроки QP, зашитые в реализацию (research/qwenplayground/mcp-inventory.md §6):
/// - stderr-pump обязателен: без draining-потока сервер, пишущий >~4 КБ в stderr,
///   блокируется на write и вешает handshake навсегда;
/// - dispose: await pump с капом 2 с (неограниченный await вешал dispose → тесты);
/// - сироты: kill-дерево на ЛЮБОМ пути отказа после старта процесса;
/// - shutdown: у MCP нет shutdown-запроса — закрыть stdin → WaitExit(3 с) → tree-kill;
/// - 202/пустое тело (http-уведомления) не парсить (JsonNode.Parse("") падал);
/// - tools/list_changed: флаг + рефетч после текущего запроса (не отдельный read-цикл);
/// - stdio-канал сериальный: один незавершённый запрос на сервер (gate-семафор);
/// - OCE вызывающего пробрасывается, таймаут OUR-CTS → McpException с диагностикой.
/// </summary>
public sealed class McpClient : IAsyncDisposable
{
    private const string ProtocolVersion = "2024-11-05";

    /// <summary>
    /// Таймаут HTTP-клиента (transport=http): один запрос JSON-RPC целиком.
    /// Не совпадает с CallTimeoutSeconds (бюджет tools/call в McpOptions) —
    /// это сетевой страховочный потолок клиента, а не протокольный таймаут.
    /// </summary>
    private static readonly TimeSpan HttpTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Shutdown stdio: сколько живём после закрытия stdin (сервер видит EOF и
    /// должен выйти сам), прежде чем добивать tree-kill (урок QP №5).
    /// </summary>
    private static readonly TimeSpan StdinCloseGrace = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Dispose: кап ожидания stderr-пампа. Неограниченный await вешал dispose
    /// (урок QP №4) — после капа идём дальше, поток добьётся сам.
    /// </summary>
    private static readonly TimeSpan StderrPumpDrainCap = TimeSpan.FromSeconds(2);

    private readonly McpServerConfig _config;
    private readonly McpOptions _options;
    private readonly Action<string>? _log;
    private readonly Action<string>? _announce;

    /// <summary>Сериальность stdio-канала: запись+чтение одного запроса целиком.</summary>
    private readonly SemaphoreSlim _stdioGate = new(1, 1);

    private Process? _process;
    private StreamWriter? _stdin;
    private HttpClient? _http;
    private string? _sessionId;
    private int _nextId;
    private Task? _stderrPump;
    private readonly object _tailGate = new();
    private readonly StringBuilder _stderrTail = new();
    private int _stderrLines;
    private int _toolsChangedPending; // Volatile/Interlocked: volatile-поле + Interlocked = CS0420
    private int _skippedAnnounced;
    private volatile bool _disposing;
    private bool _initialized;
    private bool _declaresTools;

    public string Name => _config.Name;

    internal bool AllowsSelection(string name) => _config.SelectableTools.Contains(name, StringComparer.Ordinal);

    public string Transport => _config.Transport;

    public IReadOnlyList<McpToolInfo> Tools { get; private set; } = [];

    public McpServerInfo? ServerInfo { get; private set; }

    /// <summary>stdio: процесс жив; http: handshake прошёл (соединения нет — запрос/ответ).</summary>
    public bool IsConnected => _config.Transport == "http"
        ? _initialized
        : _process is { HasExited: false };

    /// <summary>Handshake завершён (тулзы сняты, клиент готов к вызовам).</summary>
    public bool Initialized => _initialized;

    /// <summary>PID дочернего процесса (stdio) — для тестов «нет сирот» и диагностики.</summary>
    public int? StdioProcessId => _process?.Id;

    public int StderrLineCount => Volatile.Read(ref _stderrLines);

    public string? StderrLogPath { get; private set; }

    /// <summary>Процесс завершился посреди сессии (не при Dispose): текст для уведомления.</summary>
    public event Action<string>? ProcessExited;

    /// <summary>tools/list_changed: тулзы пересняты — пора перерегистрировать в реестре.</summary>
    public event Action? ToolsChanged;

    public McpClient(
        McpServerConfig config,
        McpOptions options,
        Action<string>? log = null,
        Action<string>? announce = null)
    {
        _config = config;
        _options = options;
        _log = log;
        _announce = announce;
    }

    // ── Инициализация ────────────────────────────────────────────────────────

    /// <summary>
    /// Handshake: initialize → notifications/initialized → tools/list под общим
    /// бюджетом HandshakeTimeoutSeconds. Провал → kill-дерево (нет сирот).
    /// </summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized)
        {
            return;
        }

        if (_config.IsStdio)
        {
            StartProcess();
        }
        else
        {
            // Повторный InitializeAsync после провала: старый клиент диспоузим
            // (иначе утечка при каждом ретрае).
            _http?.Dispose();
            _http = new HttpClient { Timeout = HttpTimeout };
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(_options.HandshakeTimeoutSeconds));
        try
        {
            var response = await SendRequestAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = NextId(),
                ["method"] = "initialize",
                ["params"] = new JsonObject
                {
                    ["protocolVersion"] = ProtocolVersion,
                    ["capabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject { ["name"] = "Shoggoth", ["version"] = "1.0" },
                },
            }, cts.Token);

            if (response?["result"] is JsonObject result)
            {
                _declaresTools = result["capabilities"]?["tools"] is JsonObject;
                if (result["serverInfo"] is JsonObject info)
                {
                    ServerInfo = new McpServerInfo(
                        info["name"]?.GetValue<string>() ?? "?",
                        info["version"]?.GetValue<string>() ?? "?");
                }
            }
            else
            {
                throw new McpException(-1,
                    $"initialize '{Name}': неожиданный ответ: {Truncate(response?.ToJsonString())}");
            }

            // Уведомление — ответа не ждём (stdio: только запись; http: 202/пусто).
            await SendNotificationAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "notifications/initialized",
            }, cts.Token);

            await RefreshToolsCoreAsync(cts.Token);
            _initialized = true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Таймаут НАШ (linked CTS), не вызывающего: честная ошибка + диагностика
            // (урок QP: «MCP handshake timeout (15s). {ProcessDiagnostics()}»).
            throw new McpException(-1,
                $"MCP handshake timeout ({_options.HandshakeTimeoutSeconds}s). {ProcessDiagnostics()}");
        }
        finally
        {
            if (!_initialized)
            {
                KillProcess();
            }
        }
    }

    // ── Вызовы и тулзы ───────────────────────────────────────────────────────

    /// <summary>
    /// tools/call. Аргументы форвардим как есть (JsonNode модели — типы сохраняются;
    /// грабля QP «всё строками» к нам не применима: OpenAI-путь не стрингифицирует).
    /// isError → "Error: …"; текст — склейка text-блоков; image-блоки v1 игнорируются.
    /// </summary>
    public async Task<string> CallToolAsync(
        string toolName,
        JsonObject? arguments,
        CancellationToken cancellationToken = default)
        => await CallToolAsync(toolName, arguments, null, cancellationToken);

    internal async Task<string> CallToolAsync(
        string toolName,
        JsonObject? arguments,
        Func<JsonObject, string>? formatSuccess,
        CancellationToken cancellationToken)
    {
        if (!_initialized)
        {
            throw new McpException(-1, $"MCP-клиент '{Name}' не инициализирован");
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(_options.CallTimeoutSeconds));
        try
        {
            var response = await SendRequestAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = NextId(),
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = toolName,
                    ["arguments"] = arguments ?? new JsonObject(),
                },
            }, cts.Token);

            MaybeRefreshTools();

            if (response is null)
            {
                return "Error: сервер вернул пустой ответ";
            }

            if (response["error"] is JsonObject error)
            {
                var code = error["code"] is { } codeNode
                    && codeNode.GetValueKind() == JsonValueKind.Number
                        ? codeNode.GetValue<int>()
                        : -1;
                return $"MCP error [{code}]: {error["message"]?.GetValue<string>() ?? "?"}";
            }

            if (response["result"] is not JsonObject result)
            {
                return "Error: пустой result в ответе";
            }

            if (result["isError"]?.GetValue<bool>() == true) return "Error: " + ExtractText(result);
            return formatSuccess is null ? ExtractText(result) : formatSuccess(result);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new McpException(-1,
                $"tools/call '{toolName}' на '{Name}' не ответил за {_options.CallTimeoutSeconds}s " +
                "(сервер мог зависнуть)");
        }
    }

    /// <summary>Переснять tools/list (публичный — для mcp_reload).</summary>
    public async Task RefreshToolsAsync(CancellationToken cancellationToken = default)
    {
        if (!_initialized)
        {
            throw new McpException(-1, $"MCP-клиент '{Name}' не инициализирован");
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(_options.CallTimeoutSeconds));
        try
        {
            await RefreshToolsCoreAsync(cts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new McpException(-1, $"tools/list на '{Name}' превысил {_options.CallTimeoutSeconds}s");
        }
        ToolsChanged?.Invoke();
    }

    private async Task RefreshToolsCoreAsync(CancellationToken cancellationToken)
    {
        // Публикуем каталог целиком. Ошибка на любой странице оставляет старую версию.
        var list = new List<McpToolInfo>();
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            var request = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = NextId(),
                ["method"] = "tools/list",
            };
            if (cursor is not null) request["params"] = new JsonObject { ["cursor"] = cursor };

            var response = await SendRequestAsync(request, cancellationToken);
            if (response?["error"] is JsonObject error)
            {
                var code = error["code"]?.GetValue<int>() ?? -1;
                // Некоторые серверы отвечают на tools/list без объявления tools.
                // Только явный Method not found без этой capability означает пустой каталог.
                if (code == -32601 && !_declaresTools && cursor is null && !_initialized)
                {
                    Tools = [];
                    return;
                }
                throw new McpException(code, $"tools/list на '{Name}': {error["message"]}");
            }

            if (response?["result"] is not JsonObject result || result["tools"] is not JsonArray tools)
            {
                throw new McpException(-1, $"Некорректный ответ tools/list на '{Name}'");
            }

            foreach (var item in tools)
            {
                if (item is not JsonObject tool || tool["name"] is not JsonValue value
                    || !value.TryGetValue<string>(out var name) || string.IsNullOrWhiteSpace(name))
                {
                    throw new McpException(-1, $"Некорректное имя инструмента на '{Name}'");
                }

                list.Add(new McpToolInfo(name, tool["description"]?.GetValue<string>() ?? "", tool["inputSchema"]));
            }

            cursor = result["nextCursor"]?.GetValue<string>();
            if (cursor is not null && !cursors.Add(cursor))
            {
                throw new McpException(-1, $"Повторный nextCursor в tools/list на '{Name}'");
            }
        } while (cursor is not null);

        Tools = list;
    }

    /// <summary>
    /// tools/list_changed: флаг ставится read-циклом, рефетч — fire-and-forget
    /// после текущего запроса (урок QP №11: отдельный read-цикл — рискованный путь).
    /// </summary>
    private void MaybeRefreshTools()
    {
        if (Interlocked.Exchange(ref _toolsChangedPending, 0) == 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await RefreshToolsAsync();
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[{Name}] refresh после tools/list_changed не удался: {ex.Message}");
            }
        });
    }

    // ── Отправка: stdio ──────────────────────────────────────────────────────

    private async Task<JsonObject?> SendRequestAsync(JsonObject request, CancellationToken cancellationToken) =>
        _config.IsStdio
            ? await SendStdioAsync(request, cancellationToken)
            : await SendHttpAsync(request, cancellationToken);

    private async Task<JsonObject?> SendStdioAsync(JsonObject request, CancellationToken cancellationToken)
    {
        await _stdioGate.WaitAsync(cancellationToken);
        try
        {
            var id = request["id"] is { } idNode && idNode.GetValueKind() == JsonValueKind.Number
                ? idNode.GetValue<int>()
                : (int?)null;

            await Task.Run(() =>
            {
                _stdin!.WriteLine(request.ToJsonString());
                _stdin.Flush();
            }, cancellationToken);

            if (id is null)
            {
                return null; // уведомление — ответа не ждём
            }

            while (true)
            {
                var line = await _process!.StandardOutput.ReadLineAsync(cancellationToken);
                if (line is null)
                {
                    throw new McpException(-1,
                        $"MCP-сервер '{Name}' закрыл stdout (процесс завершился)");
                }

                JsonObject? obj;
                try
                {
                    obj = JsonNode.Parse(line) as JsonObject;
                }
                catch (JsonException)
                {
                    obj = null;
                }

                if (obj is null)
                {
                    LogSkipped("не-JSON строка в stdout");
                    continue;
                }

                if (obj["id"] is null)
                {
                    HandleServerMessage(obj);
                    continue;
                }

                var responseId = obj["id"] is { } rid && rid.GetValueKind() == JsonValueKind.Number
                    ? rid.GetValue<int>()
                    : int.MinValue;
                if (responseId != id.Value)
                {
                    LogSkipped($"ответ с чужим id {responseId}");
                    continue;
                }

                return obj;
            }
        }
        finally
        {
            _stdioGate.Release();
        }
    }

    private async Task SendNotificationAsync(JsonObject notification, CancellationToken cancellationToken)
    {
        if (!_config.IsStdio)
        {
            // http: POST, ответ игнорируем (202/пусто — ack; не-2xx бросит SendHttpAsync).
            await SendHttpAsync(notification, cancellationToken);
            return;
        }

        // Запись под тем же gate: StreamWriter не атомарен, параллельные WriteLine
        // могли бы перепутать строки.
        await _stdioGate.WaitAsync(cancellationToken);
        try
        {
            await Task.Run(() =>
            {
                _stdin!.WriteLine(notification.ToJsonString());
                _stdin.Flush();
            }, cancellationToken);
        }
        finally
        {
            _stdioGate.Release();
        }
    }

    private void HandleServerMessage(JsonObject message)
    {
        var method = message["method"]?.GetValue<string>();
        if (method is "tools/list_changed" or "notifications/tools/list_changed")
        {
            Interlocked.Exchange(ref _toolsChangedPending, 1);
            return;
        }

        // Server→client запросы (sampling, roots и пр.) — v1 не поддерживаем:
        // логируем и игнорируем (урок QP: молча глотать нельзя).
        LogSkipped($"сообщение сервера '{method ?? "?"}' без id — игнорируется");
    }

    private void LogSkipped(string reason)
    {
        _log?.Invoke($"[{Name}] stdout: {reason}");
        if (Interlocked.Exchange(ref _skippedAnnounced, 1) == 0)
        {
            _announce?.Invoke(
                $"MCP-сервер '{Name}': неожиданный трафик в stdout ({reason}) — " +
                "далее логируется молча");
        }
    }

    // ── Отправка: http ───────────────────────────────────────────────────────

    private async Task<JsonObject?> SendHttpAsync(JsonObject request, CancellationToken cancellationToken)
    {
        using var payload = new StringContent(request.ToJsonString(), Encoding.UTF8, "application/json");
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, _config.Url.TrimEnd('/'))
        {
            Content = payload,
        };
        httpRequest.Headers.Accept.ParseAdd("application/json");
        httpRequest.Headers.Accept.ParseAdd("text/event-stream");
        if (_sessionId is not null)
        {
            httpRequest.Headers.TryAddWithoutValidation("Mcp-Session-Id", _sessionId);
        }

        using var response = await _http!.SendAsync(httpRequest, cancellationToken);

        if (response.Headers.TryGetValues("Mcp-Session-Id", out var sessionValues))
        {
            _sessionId = sessionValues.FirstOrDefault();
        }

        if (!response.IsSuccessStatusCode)
        {
            var body = await SafeReadBodyAsync(response, cancellationToken);
            throw new McpException((int)response.StatusCode,
                $"HTTP {(int)response.StatusCode}: {Truncate(body, 200)}");
        }

        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(text))
        {
            // 202/пустое тело — ack уведомления. НЕ парсить: JsonNode.Parse("") падал (урок QP №6).
            return null;
        }

        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
        {
            foreach (var line in text.Split('\n'))
            {
                var trimmed = line.Trim();
                if (!trimmed.StartsWith("data:", StringComparison.Ordinal))
                {
                    continue;
                }

                var data = trimmed["data:".Length..].Trim();
                if (data.Length == 0)
                {
                    continue;
                }

                try
                {
                    if (JsonNode.Parse(data) is JsonObject obj)
                    {
                        return obj;
                    }
                }
                catch (JsonException)
                {
                    // не JSON — следующая строка потока
                }
            }

            return null;
        }

        return JsonNode.Parse(text) as JsonObject;
    }

    private static async Task<string> SafeReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            return $"(тело не прочитано: {ex.Message})";
        }
    }

    // ── stdio: процесс, stderr-pump, убийство ────────────────────────────────

    private void StartProcess()
    {
        var psi = new ProcessStartInfo
        {
            FileName = _config.Command,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            // MCP stdio frames are UTF-8 even when Windows uses an OEM console code page.
            StandardOutputEncoding = Encoding.UTF8,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in _config.Args)
        {
            psi.ArgumentList.Add(arg);
        }

        foreach (var (key, value) in _config.Env)
        {
            psi.Environment[key] = value;
        }

        _process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _process.Exited += OnProcessExited;
        _process.Start();

        // Кодировки не задаём намеренно (поведение QP): MCP-серверы пишут UTF-8,
        // дефолты StreamReader/StreamWriter — UTF-8.
        _stdin = new StreamWriter(_process.StandardInput.BaseStream, new UTF8Encoding(false))
        {
            AutoFlush = true,
        };

        if (!string.IsNullOrWhiteSpace(_options.StderrLogDirectory))
        {
            try
            {
                Directory.CreateDirectory(_options.StderrLogDirectory);
                StderrLogPath = Path.Combine(
                    _options.StderrLogDirectory, $"{SanitizeFileName(_config.Name)}.stderr.log");
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[{Name}] каталог stderr-лога не создан: {ex.Message}");
            }
        }

        _stderrPump = Task.Run(() => PumpStderrAsync(CancellationToken.None));
    }

    /// <summary>
    /// Дренаж stderr до EOF. ОБЯЗАТЕЛЕН (урок QP №3): без него сервер, пишущий
    /// >~4 КБ в stderr, блокируется на write и вешает handshake навсегда.
    /// </summary>
    private async Task PumpStderrAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await _process!.StandardError.ReadLineAsync(cancellationToken) is { } line)
            {
                Interlocked.Increment(ref _stderrLines);
                AppendStderrTail(line);
                WriteStderrLogLine(line);
            }
        }
        catch (OperationCanceledException)
        {
            // shutdown
        }
        catch (IOException)
        {
            // процесс убит — stderr закрылся
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void AppendStderrTail(string line)
    {
        lock (_tailGate)
        {
            _stderrTail.Append(line).Append('\n');
            var budget = Math.Max(1024, _options.StderrTailBytes);
            if (_stderrTail.Length > budget * 2)
            {
                _stderrTail.Remove(0, _stderrTail.Length - budget);
            }
        }
    }

    /// <summary>Хвост stderr (для диагностики таймаутов; QP StderrTail).</summary>
    public string StderrTail(int maxChars = 500)
    {
        lock (_tailGate)
        {
            var text = _stderrTail.ToString();
            return text.Length <= maxChars ? text : text[^maxChars..];
        }
    }

    private void WriteStderrLogLine(string line)
    {
        if (StderrLogPath is null)
        {
            return;
        }

        try
        {
            // Ротация: файл переполнен → .1 (старый затирается), порог — StderrLogMaxBytes.
            var info = new FileInfo(StderrLogPath);
            if (info.Exists && info.Length >= _options.StderrLogMaxBytes)
            {
                var rotated = StderrLogPath + ".1";
                File.Delete(rotated);
                File.Move(StderrLogPath, rotated);
            }

            File.AppendAllText(StderrLogPath, line + Environment.NewLine);
        }
        catch (IOException)
        {
            // сбой записи лога не роняет pump
        }
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        if (_disposing)
        {
            return; // штатный shutdown — не инцидент
        }

        var message = $"MCP-сервер '{Name}' завершился (код {SafeExitCode()})";
        if (StderrLogPath is not null)
        {
            message += $"; stderr-лог: {StderrLogPath}";
        }

        _announce?.Invoke(message);
        ProcessExited?.Invoke(message);
    }

    private int SafeExitCode()
    {
        try
        {
            return _process is { HasExited: true } process ? process.ExitCode : -1;
        }
        catch (Exception)
        {
            return -1;
        }
    }

    /// <summary>Idempotent kill-дерево: сироты не оставляем ни на одном пути отказа.</summary>
    private void KillProcess()
    {
        var process = _process;
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[{Name}] не удалось убить процесс: {ex.Message}");
        }
    }

    private string ProcessDiagnostics()
    {
        var parts = new List<string>();
        if (_process is { } process)
        {
            parts.Add(process.HasExited
                ? $"процесс завершился (код {SafeExitCode()})"
                : $"процесс жив (pid {process.Id})");
        }

        var tail = StderrTail(300);
        if (!string.IsNullOrWhiteSpace(tail))
        {
            parts.Add($"stderr-хвост: {tail.Trim()}");
        }

        if (StderrLogPath is not null)
        {
            parts.Add($"stderr-лог: {StderrLogPath}");
        }

        return parts.Count > 0 ? string.Join("; ", parts) : "диагностики нет";
    }

    // ── Dispose ──────────────────────────────────────────────────────────────

    public async ValueTask DisposeAsync()
    {
        _disposing = true;

        if (_config.IsStdio && _process is { } process)
        {
            try
            {
                // У MCP НЕТ shutdown-запроса; notifications/cancelled с пустыми
                // параметрами — нарушение протокола. Правильно (урок QP №5):
                // закрыть stdin (сервер видит EOF) → ждать StdinCloseGrace → tree-kill.
                _stdin?.Dispose();
                _stdin = null;

                using var waitCts = new CancellationTokenSource(StdinCloseGrace);
                try
                {
                    await process.WaitForExitAsync(waitCts.Token);
                }
                catch (OperationCanceledException)
                {
                    // не вышел за StdinCloseGrace — убиваем ниже
                }

                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[{Name}] ошибка shutdown: {ex.Message}");
            }

            // Await pump с капом StderrPumpDrainCap: неограниченный await вешал
            // dispose → тесты → rebuild-гейт (урок QP №4).
            if (_stderrPump is not null)
            {
                await Task.WhenAny(_stderrPump, Task.Delay(StderrPumpDrainCap));
            }
        }

        _http?.Dispose();
        _http = null;
        _stdioGate.Dispose();
    }

    // ── Хелперы ──────────────────────────────────────────────────────────────

    private static string ExtractText(JsonObject result)
    {
        if (result["content"] is JsonArray content)
        {
            // Только text-блоки; image/embedded resources v1 игнорируются (поведение QP;
            // стейджинг в мультимодальность — v2, механизм ToolContext.StageImage готов).
            var texts = content.OfType<JsonObject>()
                .Where(block => block["type"]?.GetValue<string>() == "text")
                .Select(block => block["text"]?.GetValue<string>() ?? "");
            var text = string.Join("\n", texts);
            if (text.Length > 0 || result["structuredContent"] is null) return text;
            return result["structuredContent"]!.ToJsonString();
        }

        // Нет массива content — весь result-узел компактным JSON (QP ExtractText).
        return result.ToJsonString();
    }

    private int NextId() => Interlocked.Increment(ref _nextId);

    private static string Truncate(string? text, int max = 200) =>
        string.IsNullOrEmpty(text) || text.Length <= max ? text ?? "" : text[..max] + "…";

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sanitized = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return string.IsNullOrWhiteSpace(sanitized) ? "mcp" : sanitized;
    }
}
