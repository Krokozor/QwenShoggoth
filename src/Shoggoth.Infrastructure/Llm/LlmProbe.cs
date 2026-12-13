using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Shoggoth.Infrastructure.Llm;

/// <summary>
/// Результат авто-определения возможностей endpoint'а (страница настроек,
/// кнопка «определить лимиты»). Null в поле = определить не удалось: сервер
/// не ответил либо не отдал данные — вызывающий код оставляет текущее значение.
/// </summary>
public sealed record ProbeResult
{
    /// <summary>Лимит контекста модели в токенах (llama.cpp /props → n_ctx).</summary>
    public int? ContextTokens { get; init; }

    /// <summary>Параллельных слотов (/props → total_slots / n_parallel).</summary>
    public int? ParallelSlots { get; init; }

    /// <summary>Имя модели (/v1/models → data[0].id; фолбэк /props → model_path).</summary>
    public string? ModelName { get; init; }

    /// <summary>Зрение: true/false — сервер ответил на пробу картинкой; null — не определено.</summary>
    public bool? Vision { get; init; }

    /// <summary>Человекочитаемый журнал проб (что запрашивали и что нашлось).</summary>
    public List<string> Notes { get; init; } = [];
}

/// <summary>
/// Авто-определение возможностей endpoint'а (страница настроек, «определить
/// лимиты»). Три независимых пробы, отказ одной не останавливает остальные:
/// 1) GET /props — нативный llama.cpp: n_ctx (контекст), total_slots/n_parallel
///    (слоты), model_path (модель). Ищем и в корне сервера, и под /v1;
/// 2) GET /models — OpenAI-совместимый список моделей (vLLM/прокси/llama.cpp);
/// 3) проба зрения — chat/completions с картинкой 1x1 и max_tokens=1:
///    200 → зрение есть; ошибка про image/multimodal/vision → зрения нет;
///    любая другая ошибка → не определено (честно, без догадок).
/// Таймаут запроса 15с — как у LlmPing: опрос не должен висеть вечно.
/// </summary>
public static class LlmProbe
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    public static async Task<ProbeResult> ProbeAsync(
        string baseUrl,
        string? model = null,
        string? apiKey = null,
        HttpMessageHandler? handler = null,
        CancellationToken cancellationToken = default)
    {
        var notes = new List<string>();
        var root = baseUrl.Trim().TrimEnd('/');

        // 1) llama.cpp /props: контекст + слоты + модель из пути к файлу.
        var (context, slots, propsModel) =
            await ProbePropsAsync(root, apiKey, handler, notes, cancellationToken);

        // 2) OpenAI /models: имя модели, если /props его не дал.
        var modelName = propsModel;
        if (string.IsNullOrWhiteSpace(modelName))
        {
            modelName = await ProbeModelsAsync(root, apiKey, handler, notes, cancellationToken);
        }

        // 3) Зрение: проба картинкой (дешёвая — max_tokens=1).
        var vision = await ProbeVisionAsync(
            root, model, apiKey, handler, notes, cancellationToken);

        return new ProbeResult
        {
            ContextTokens = context,
            ParallelSlots = slots,
            ModelName = string.IsNullOrWhiteSpace(modelName) ? null : modelName.Trim(),
            Vision = vision,
            Notes = notes,
        };
    }

    // ── /props (llama.cpp) ──────────────────────────────────────────────────

    private static async Task<(int? Context, int? Slots, string? Model)> ProbePropsAsync(
        string root, string? apiKey, HttpMessageHandler? handler,
        List<string> notes, CancellationToken ct)
    {
        foreach (var url in PropsCandidates(root))
        {
            using var doc = await TryGetJsonAsync(url, apiKey, handler, notes, ct);
            if (doc is null)
            {
                continue;
            }

            var ctx = ReadPositiveInt(doc.RootElement, "n_ctx")
                      ?? ReadNestedPositiveInt(doc.RootElement, "default_generation_settings", "n_ctx");
            var slots = ReadPositiveInt(doc.RootElement, "total_slots")
                        ?? ReadNestedPositiveInt(doc.RootElement, "default_generation_settings", "n_parallel");
            var model = ModelNameFromPath(ReadString(doc.RootElement, "model_path"));

            notes.Add($"/props: ctx={ctx?.ToString() ?? "?"}, слоты={slots?.ToString() ?? "?"}");
            return (ctx, slots, model);
        }

        notes.Add("/props недоступен — не llama.cpp (или закрыт прокси); контекст/слоты — вручную.");
        return (null, null, null);
    }

    /// <summary>
    /// Кандидаты на /props: llama.cpp держит его в корне сервера, но baseUrl
    /// обычно заканчивается на /v1 — пробуем и под ним, и в корне.
    /// </summary>
    private static IEnumerable<string> PropsCandidates(string root)
    {
        yield return root + "/props";
        if (root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            yield return root[..^3].TrimEnd('/') + "/props";
        }
    }

    // ── /models (OpenAI-совместимый список) ─────────────────────────────────

    private static async Task<string?> ProbeModelsAsync(
        string root, string? apiKey, HttpMessageHandler? handler,
        List<string> notes, CancellationToken ct)
    {
        try
        {
            using var http = CreateClient(handler);
            using var request = new HttpRequestMessage(HttpMethod.Get, root + "/models");
            AddAuth(request, apiKey);
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                notes.Add($"GET /models → HTTP {(int)response.StatusCode}");
                return null;
            }

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("data", out var data)
                && data.ValueKind == JsonValueKind.Array
                && data.GetArrayLength() > 0
                && data[0].TryGetProperty("id", out var id))
            {
                var name = id.GetString();
                if (!string.IsNullOrWhiteSpace(name))
                {
                    notes.Add($"/models: модель «{name}»");
                    return name;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            notes.Add($"GET /models → {ex.Message}");
        }

        return null;
    }

    // ── проба зрения (картинка 1x1, max_tokens=1) ───────────────────────────

    private static async Task<bool?> ProbeVisionAsync(
        string root, string? model, string? apiKey, HttpMessageHandler? handler,
        List<string> notes, CancellationToken ct)
    {
        try
        {
            var payload = new JsonObject
            {
                ["model"] = string.IsNullOrWhiteSpace(model) ? "default" : model,
                ["messages"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["role"] = "user",
                        ["content"] = new JsonArray
                        {
                            new JsonObject { ["type"] = "text", ["text"] = "ping" },
                            new JsonObject
                            {
                                ["type"] = "image_url",
                                ["image_url"] = new JsonObject
                                {
                                    ["url"] = "data:image/png;base64,"
                                              + Convert.ToBase64String(TinyPng.Create()),
                                },
                            },
                        },
                    },
                },
                ["max_tokens"] = 1,
                ["stream"] = false,
            };

            using var http = CreateClient(handler);
            using var request = new HttpRequestMessage(HttpMethod.Post, root + "/chat/completions")
            {
                Content = new StringContent(
                    payload.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            AddAuth(request, apiKey);
            using var response = await http.SendAsync(request, ct);

            if (response.IsSuccessStatusCode)
            {
                notes.Add("проба картинки: изображение принято → зрение есть");
                return true;
            }

            var body = await response.Content.ReadAsStringAsync(ct);
            var snippet = body.Length > 200 ? body[..200] : body;
            if (Regex.IsMatch(snippet, @"image|multimodal|vision|mmproj|visual",
                    RegexOptions.IgnoreCase))
            {
                notes.Add($"проба картинки: отказ («{snippet}») → зрения нет");
                return false;
            }

            notes.Add($"проба картинки: HTTP {(int)response.StatusCode} («{snippet}») → не определено");
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            notes.Add($"проба картинки: {ex.Message} → не определено");
            return null;
        }
    }

    // ── helpers ─────────────────────────────────────────────────────────────

    private static HttpClient CreateClient(HttpMessageHandler? handler) =>
        handler is null
            ? new HttpClient { Timeout = RequestTimeout }
            : new HttpClient(handler);

    private static void AddAuth(HttpRequestMessage request, string? apiKey)
    {
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + apiKey);
        }
    }

    /// <summary>GET + парсинг JSON; null при 4xx/5xx, не-JSON или сетевой ошибке.</summary>
    private static async Task<JsonDocument?> TryGetJsonAsync(
        string url, string? apiKey, HttpMessageHandler? handler,
        List<string> notes, CancellationToken ct)
    {
        try
        {
            using var http = CreateClient(handler);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            AddAuth(request, apiKey);
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                notes.Add($"GET {url} → HTTP {(int)response.StatusCode}");
                return null;
            }

            return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            notes.Add($"GET {url} → {ex.Message}");
            return null;
        }
    }

    private static int? ReadPositiveInt(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value)
        && value.TryGetInt32(out var parsed)
        && parsed > 0
            ? parsed
            : null;

    private static int? ReadNestedPositiveInt(JsonElement element, string nested, string property) =>
        element.TryGetProperty(nested, out var child) && child.ValueKind == JsonValueKind.Object
            ? ReadPositiveInt(child, property)
            : null;

    private static string? ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>Имя модели из пути к файлу: последний сегмент без расширения.</summary>
    private static string? ModelNameFromPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var name = path.Replace('\\', '/').Split('/').Last();
        foreach (var extension in new[] { ".gguf", ".safetensors", ".bin", ".ckpt" })
        {
            if (name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                name = name[..^extension.Length];
                break;
            }
        }

        return name.Length > 0 ? name : null;
    }
}

/// <summary>
/// Минимальный PNG 1x1 (красный пиксель, RGB) — payload пробы зрения.
/// Собирается на лету (сигнатура + IHDR + IDAT(zlib) + IEND), чтобы не носить
/// в коде base64-болванку, чью валидность никто не проверял.
/// </summary>
public static class TinyPng
{
    public static byte[] Create()
    {
        using var stream = new MemoryStream();
        stream.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        // IHDR: 1x1, 8 бит/канал, цвет 2 (RGB), без сжатия/интерлейса.
        WriteChunk(stream, "IHDR", [0, 0, 0, 1, 0, 0, 0, 1, 8, 2, 0, 0, 0]);

        using (var idat = new MemoryStream())
        {
            using (var zlib = new ZLibStream(idat, CompressionLevel.Optimal, leaveOpen: true))
            {
                // Сканлайн: фильтр=0 + красный пиксель.
                zlib.Write([0x00, 0xFF, 0x00, 0x00]);
            }

            WriteChunk(stream, "IDAT", idat.ToArray());
        }

        WriteChunk(stream, "IEND", []);
        return stream.ToArray();
    }

    private static void WriteChunk(Stream stream, string type, byte[] data)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        stream.Write(length);

        var typeBytes = Encoding.ASCII.GetBytes(type);
        stream.Write(typeBytes);
        stream.Write(data);

        Span<byte> crc = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32(typeBytes, data));
        stream.Write(crc);
    }

    private static readonly uint[] Table = BuildTable();

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[i] = c;
        }

        return table;
    }

    private static uint Crc32(params byte[][] parts)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var part in parts)
        {
            foreach (var b in part)
            {
                crc = (crc >> 8) ^ Table[(crc ^ b) & 0xFF];
            }
        }

        return crc ^ 0xFFFFFFFFu;
    }
}