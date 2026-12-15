using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Shoggoth.Core.IO;
using Shoggoth.Core.Security;
using Shoggoth.Core.Slots;

namespace Shoggoth.Host;

public sealed record GatewayProvider(string? Owner, string Summary)
{
    public string Caption => string.Join(" · ", new[] { Owner, Summary }.Where(s => !string.IsNullOrEmpty(s)));
}

public sealed record GatewayModel(string Id, string Model, int Context, int Physical, int Free,
    int QueueLimit, int QueueFree, int Queued, GatewayProvider[]? Providers = null)
{
    public string[]? Servers => Providers?.Select(p => p.Summary).Where(s => s.Length > 0).Distinct().ToArray();
    public string Owners => string.Join(", ", (Providers ?? []).Select(p => p.Owner).OfType<string>().Distinct());
}

public sealed record GatewayStatus(string Url, string Message, IReadOnlyList<GatewayModel> Models);

/// <summary>Один источник динамических моделей на хост. Снимки не попадают в servers.json.</summary>
public sealed class GatewayDiscovery : BackgroundService
{
    private sealed record Source(string Url, string ApiKey);
    private readonly SlotManager _slots;
    private readonly RoutingConfig _routing;
    private readonly string _file;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _sync = new(1, 1);
    private Source? _source;
    private int _failures;

    /// <summary>
    /// Интервал опроса шлюза capacity. Тот же интервал декларируется в статусе
    /// UI — строка берётся из этой константы, чтобы не разойтись.
    /// </summary>
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(5);

    /// <summary>Таймаут одного HTTP-запроса к шлюзу (capacity/servers — лёгкие GET).</summary>
    private static readonly TimeSpan HttpRequestTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Кап буфера ответа capacity/servers (списки моделей невелики).</summary>
    private const int MaxResponseBufferBytes = 1024 * 1024;

    /// <summary>Сколько опросов подряд без ответа — объявить шлюз недоступным.</summary>
    private const int MaxPollFailures = 3;

    /// <summary>
    /// ConfigureAsync/DisconnectAsync сами меняют routing (включают/выключают
    /// способ) — OnRoutingChanged на их Set() не должен запускать лишний
    /// RefreshAsync: снимок уже применён внутри, а двойной прогон тратил бы
    /// счётчик _failures (гейтвей «отваливался» на отказ раньше времени).
    /// </summary>
    private bool _routingSelfChange;
    public GatewayStatus Status { get; private set; } = new("", "Не подключён", []);
    public event Action? Changed;

    public GatewayDiscovery(SlotManager slots, RoutingConfig routing, string file, HttpMessageHandler? handler = null)
    {
        _slots = slots;
        _routing = routing;
        _file = file;
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = HttpRequestTimeout,
            MaxResponseContentBufferSize = MaxResponseBufferBytes,
        };
        routing.Changed += OnRoutingChanged;
        if (!File.Exists(file)) return;
        try
        {
            var stored = JsonSerializer.Deserialize<Source>(File.ReadAllText(file));
            if (stored is null) return;
            _source = Validate(stored.Url, stored.ApiKey);
            Status = new(_source.Url, _routing.GatewayEnabled ? "Получаем список моделей…" : "Опрос приостановлен", []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            Status = new("", "Проверьте config/gateway.json", []);
        }
    }

    private static Source Validate(string url, string key)
    {
        if (!Uri.TryCreate(url?.Trim().TrimEnd('/'), UriKind.Absolute, out var uri)
            || (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback))
            || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0
            || !uri.AbsolutePath.EndsWith("/v1", StringComparison.Ordinal))
            throw new ArgumentException("Нужен HTTPS-адрес шлюза с окончанием /v1.");
        if (string.IsNullOrWhiteSpace(key) || key.Any(char.IsWhiteSpace))
            throw new ArgumentException("Нужен ключ харнеса без Bearer.");
        SecretRedactor.Register(key);
        return new Source(uri.AbsoluteUri, key);
    }

    public async Task ConfigureAsync(string url, string key, CancellationToken ct = default)
    {
        await _sync.WaitAsync(ct);
        _routingSelfChange = true;
        try
        {
            var source = Validate(url, key.Trim());
            var models = await FetchAsync(source, ct);
            AtomicFile.WriteAllText(_file, JsonSerializer.Serialize(source));
            _source = source;
            // Подключение — явное намерение пользоваться шлюзом: включаем способ.
            if (!_routing.GatewayEnabled) _routing.Set(_routing.DirectEnabled, true);
            if (_routing.GatewayEnabled) Apply(source, models);
            else Status = new(source.Url, "Проверено. Опрос приостановлен", []);
        }
        finally
        {
            _routingSelfChange = false;
            _sync.Release();
        }
        Changed?.Invoke();
    }

    public async Task DisconnectAsync()
    {
        await _sync.WaitAsync();
        _routingSelfChange = true;
        try
        {
            File.Delete(_file);
            _source = null;
            // Отключение шлюза не должно оставлять хоста без источников:
            // прямые остаются включёнными.
            _routing.Set(true, false);
            _slots.SyncGateway([]);
            Status = new("", "Не подключён", []);
        }
        finally
        {
            _routingSelfChange = false;
            _sync.Release();
        }
        Changed?.Invoke();
    }

    /// <summary>Реакция на переключение способов: выключенный шлюз гасит снимок, включённый — переподхватывает.</summary>
    private void OnRoutingChanged()
    {
        // Собственные переключения Configure/Disconnect уже обслуживаются там
        // (см. _routingSelfChange) — лишний опрос не нужен.
        if (_routingSelfChange) return;
        if (_routing.GatewayEnabled) _ = RefreshAsync(default);
        else
        {
            _slots.SyncGateway([]);
            Status = _source is { } source
                ? new(source.Url, "Опрос приостановлен (способ выключен)", [])
                : Status;
        }
        Changed?.Invoke();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(RefreshInterval);
        do { await RefreshAsync(stoppingToken); }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task RefreshAsync(CancellationToken ct)
    {
        await _sync.WaitAsync(ct);
        try
        {
            if (_source is not { } source || !_routing.GatewayEnabled) return;
            try { Apply(source, await FetchAsync(source, ct)); }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is
                HttpRequestException or TaskCanceledException or JsonException or InvalidDataException)
            {
                bool denied = ex is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden };
                if (denied || ++_failures >= MaxPollFailures)
                {
                    _slots.SyncGateway([]);
                    Status = new(source.Url, denied ? "Проверьте ключ шлюза" : "Шлюз недоступен. Повторяем подключение", []);
                }
                else Status = Status with { Message = "Нет связи. Показаны последние данные" };
            }
        }
        finally { _sync.Release(); }
        Changed?.Invoke();
    }

    private static int Count(JsonElement item, string name, int min = 0, int max = 4096)
    {
        if (!item.TryGetProperty(name, out var field) || field.ValueKind != JsonValueKind.Number ||
            !field.TryGetInt32(out int n) || n < min || n > max) throw new InvalidDataException("Неверная ёмкость");
        return n;
    }

    // Large, optional diagnostics must not delay the periodic capacity updates.
    public async Task<string> GetServersAsync(CancellationToken ct = default)
    {
        var source = _source;
        if (source is null || !_routing.GatewayEnabled)
            throw new InvalidOperationException("Шлюз отключён или выключен");
        using var request = new HttpRequestMessage(HttpMethod.Get, source.Url + "/servers");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", source.ApiKey);
        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        using var payload = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
        if (source != _source || !payload.RootElement.TryGetProperty("servers", out var servers)
            || servers.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Сведения о серверах недоступны");
        return JsonSerializer.Serialize(servers, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All)
        });
    }

    private async Task<List<GatewayModel>> FetchAsync(Source source, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, source.Url + "/capacity");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", source.ApiKey);
        using var res = await _http.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await res.Content.ReadAsByteArrayAsync(ct));
        if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("models", out var rows)
            || rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 256)
            throw new InvalidDataException("Не получен список моделей");
        var summaries = ServerSummaries(json.RootElement);
        var models = new List<GatewayModel>();
        var seen = new HashSet<string>();
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("id", out var id)
                || id.ValueKind != JsonValueKind.String || id.GetString() is not { Length: > 0 and <= 160 } model
                || model.Any(char.IsControl) || !seen.Add(model))
                throw new InvalidDataException("Неизвестный идентификатор модели");
            int physical = Count(row, "total_slots", 1);
            int waiting = Count(row, "phantom_slots");
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(source.Url + "\n" + model));
            var label = new string(model.Where(c => char.IsAsciiLetterOrDigit(c) || c == '-').Take(32).ToArray());
            string endpointId = "gw-" + label + "-" + Convert.ToHexStringLower(hash)[..10];
            models.Add(new(endpointId, model, Count(row, "n_ctx", 512, 4194304), physical,
                Count(row, "free_slots", 0, physical), waiting, Count(row, "free_phantom_slots", 0, waiting),
                Count(row, "queued"), summaries.GetValueOrDefault(model)?.ToArray()));
        }
        return models;
    }

    // Ignore unsupported slot metadata from older gateways. Routing depends only on the model rows.
    private static Dictionary<string, List<GatewayProvider>> ServerSummaries(JsonElement capacity)
    {
        var result = new Dictionary<string, List<GatewayProvider>>(StringComparer.Ordinal);
        if (!capacity.TryGetProperty("slots", out var slots) || slots.ValueKind != JsonValueKind.Array) return result;
        static string? Field(JsonElement node, string key) =>
            node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out var value)
            && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 200 } s
            && !s.Any(char.IsControl) ? s : null;
        foreach (var slot in slots.EnumerateArray())
        {
            if (Field(slot, "model") is not { } primary) continue;
            // Older gateways do not report owners. Only an explicit null means an unlinked device.
            string? owner = null;
            if (slot.TryGetProperty("owner", out var account) && account.ValueKind == JsonValueKind.Null)
                owner = "Без привязки";
            else if (Field(slot, "owner") is { Length: >= 3 and <= 32 } name
                && char.IsAsciiLetterOrDigit(name[0]) && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
                owner = "@" + name;

            var engine = Field(slot, "engine") ?? Field(slot, "protocol");
            var description = Field(slot, "description");
            void Include(string id, string? note)
            {
                var summary = string.Join(" · ", new[] { engine, description, note }.Where(s => s != null));
                if (owner == null && summary.Length == 0) return;
                var provider = new GatewayProvider(owner, summary);
                if (!result.TryGetValue(id, out var entries)) result[id] = entries = [];
                if (entries.Count < 32 && !entries.Contains(provider)) entries.Add(provider);
            }
            if (slot.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array)
            {
                foreach (var model in models.EnumerateArray().Take(16))
                    if (Field(model, "id") is { } id) Include(id, Field(model, "description"));
            }
            else Include(primary, null);
        }
        return result;
    }

    private void Apply(Source source, List<GatewayModel> models)
    {
        // Ответ удалённого сервера не может перенаправить Bearer на произвольный URL.
        var root = source.Url[..^3];
        _slots.SyncGateway(models.Select(m =>
        {
            string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(m.Model))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            return (new ServerEndpoint
            {
                GatewayManaged = true,
                GatewayHints = m.Servers ?? [],
                Id = m.Id,
                BaseUrl = $"{root}/p/{encoded}/v1",
                Model = m.Model,
                MaxParallel = m.Physical + m.QueueLimit,
                ContextLimit = m.Context,
                ApiKey = source.ApiKey
            }, m.Free + m.QueueFree);
        }).ToArray());
        _failures = 0;
        Status = new(source.Url, $"Обновлено в {DateTime.Now:HH:mm:ss} · каждые {RefreshInterval.TotalSeconds:F0} с", models);
    }

    public override void Dispose()
    {
        _routing.Changed -= OnRoutingChanged;
        _http.Dispose();
        base.Dispose();
    }
}
