using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Shoggoth.Infrastructure.Llm;

public sealed record PingResult(bool Success, long LatencyMs, string? Error, string? Model);

/// <summary>
/// Проверка связности endpoint'а (DESIGN.md §5.3): минимальный non-streaming
/// chat/completions, замер латентности, эхо модели. Используется страницей
/// настроек и диагностикой. Таймаут 15с — ping не должен висеть вечно.
/// </summary>
public static class LlmPing
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    public static async Task<PingResult> PingAsync(
        string baseUrl,
        string? model = null,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        var url = baseUrl.TrimEnd('/') + "/chat/completions";

        var payload = new JsonObject
        {
            ["model"] = string.IsNullOrWhiteSpace(model) ? "default" : model,
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "user", ["content"] = "ping" },
            },
            ["max_tokens"] = 1,
            ["stream"] = false,
        };

        var stopwatch = Stopwatch.StartNew();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(
                    payload.ToJsonString(), Encoding.UTF8, "application/json"),
            };

            // Bearer-авторизация (OpenRouter/прокси с токеном) — как в OpenAiLlmClient.
            // Пустой ключ — заголовок не ставим (локальные llama.cpp/vLLM без ключа).
            // HttpRequestMessage, а не DefaultRequestHeaders: HttpClient общий
            // статический, ключ свой у каждого endpoint'а.
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                request.Headers.TryAddWithoutValidation(
                    "Authorization", "Bearer " + apiKey);
            }

            using var response = await Http.SendAsync(request, cancellationToken);
            stopwatch.Stop();

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var snippet = body.Length > 300 ? body[..300] : body;
                return new PingResult(
                    false, stopwatch.ElapsedMilliseconds,
                    $"HTTP {(int)response.StatusCode}: {snippet}", null);
            }

            string? echoedModel = null;
            try
            {
                using var doc = JsonDocument.Parse(body);
                echoedModel = doc.RootElement.TryGetProperty("model", out var m) ? m.GetString() : null;
            }
            catch (JsonException)
            {
                // не-JSON в ответе — ping считаем успешным, модель неизвестна
            }

            return new PingResult(true, stopwatch.ElapsedMilliseconds, null, echoedModel);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return new PingResult(false, stopwatch.ElapsedMilliseconds, ex.Message, null);
        }
    }
}