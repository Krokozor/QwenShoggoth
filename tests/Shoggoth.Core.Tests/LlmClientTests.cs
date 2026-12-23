using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Infrastructure.Llm;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// OpenAiLlmClient: разбор SSE (content/reasoning/tool_calls) и состав payload'а
/// семплера (null-поля не отправляются, chat_template_kwargs сериализуются).
/// </summary>
public class LlmClientTests
{
    [Theory]
    [InlineData("900", 900)]
    [InlineData("0", 0)]
    [InlineData("null", null)]
    [InlineData("-1", null)]
    [InlineData("1001", null)]
    [InlineData("\"unknown\"", null)]
    public async Task Usage_KeepsReportedCacheHitsAndWireSize(string cached, int? expected)
    {
        var handler = new SseHandler($$$"""
            data: {"choices":[],"usage":{"prompt_tokens":1000,"prompt_tokens_details":{"cached_tokens":{{{cached}}}},"completion_tokens":12}}
            data: [DONE]
            """);
        using var client = new OpenAiLlmClient("http://x/v1", handler);
        var tool = new ToolDefinition { Name = "find", Description = "Поиск \"по коду\"" };
        var request = new LlmRequest { Messages = [], Tools = [tool, tool with { Name = "second" }] };
        LlmUsage? usage = null;
        await foreach (var chunk in client.StreamAsync(request))
        {
            usage = chunk.Usage ?? usage;
        }

        Assert.NotNull(usage);
        Assert.Equal(1000, usage.PromptTokens);
        using var body = JsonDocument.Parse(handler.LastBody!);
        var tools = body.RootElement.GetProperty("tools").GetRawText();
        var stored = JsonSerializer.SerializeToNode(usage)!;
        Assert.Equal(Encoding.UTF8.GetByteCount(tools), stored["ToolBytes"]?.GetValue<int>());
        Assert.Equal(expected, stored["CachedTokens"]?.GetValue<int>());
    }

    [Fact]
    public async Task ReasoningContent_ParsedAsReasoningDelta()
    {
        var sse = string.Join("\n",
            """data: {"choices":[{"delta":{"reasoning_content":"думаю..."}}]}""",
            """data: {"choices":[{"delta":{"content":"привет"}}]}""",
            "data: [DONE]");
        var handler = new SseHandler(sse);
        var client = new OpenAiLlmClient("http://x/v1", handler);

        var chunks = new List<LlmChunk>();
        await foreach (var chunk in client.StreamAsync(new LlmRequest { Messages = [] }))
        {
            chunks.Add(chunk);
        }

        Assert.Contains(chunks,
            c => c.Kind == LlmChunkKind.ReasoningDelta && c.Text == "думаю...");
        Assert.Contains(chunks,
            c => c.Kind == LlmChunkKind.ContentDelta && c.Text == "привет");
    }

    [Fact]
    public async Task ReasoningField_AliasParsed()
    {
        // Некоторые серверы шлют размышления в delta.reasoning (без _content).
        var sse = string.Join("\n",
            """data: {"choices":[{"delta":{"reasoning":"alt-размышление"}}]}""",
            "data: [DONE]");
        var handler = new SseHandler(sse);
        var client = new OpenAiLlmClient("http://x/v1", handler);

        var chunks = new List<LlmChunk>();
        await foreach (var chunk in client.StreamAsync(new LlmRequest { Messages = [] }))
        {
            chunks.Add(chunk);
        }

        Assert.Contains(chunks,
            c => c.Kind == LlmChunkKind.ReasoningDelta && c.Text == "alt-размышление");
    }

    [Fact]
    public async Task MalformedDeltaTypes_DoesNotKillStream()
    {
        // Аудит 2026-12-23 (раунд 2) #3: GetValue<T>() бросал
        // InvalidOperationException на поле дельты неверного типа (index —
        // строка) — весь стрим умирал. Теперь деградация до дефолтов:
        // index → 0, content/finish_reason неверного типа → пропуск.
        var sse = string.Join("\n",
            """data: {"choices":[{"delta":{"tool_calls":[{"index":"0","id":"c1","function":{"name":"echo","arguments":"{}"}}]}}]}""",
            """data: {"choices":[{"delta":{"content":123},"finish_reason":42}]}""",
            "data: [DONE]");
        var handler = new SseHandler(sse);
        using var client = new OpenAiLlmClient("http://x/v1", handler);

        var chunks = new List<LlmChunk>();
        await foreach (var chunk in client.StreamAsync(new LlmRequest { Messages = [] }))
        {
            chunks.Add(chunk);
        }

        // index «0» → дефолт 0; id/name/arguments (верные типы) разобраны.
        Assert.Contains(chunks, c => c.Kind == LlmChunkKind.ToolCallStart
            && c.ToolCallIndex == 0 && c.ToolCallId == "c1" && c.ToolCallName == "echo");
        Assert.Contains(chunks, c => c.Kind == LlmChunkKind.ToolCallArguments
            && c.ArgumentsDelta == "{}");
        // content — число, finish_reason — число: ни ContentDelta, ни Final.
        Assert.DoesNotContain(chunks, c => c.Kind == LlmChunkKind.ContentDelta);
        Assert.DoesNotContain(chunks, c => c.Kind == LlmChunkKind.Final);
    }

    [Fact]
    public async Task Sampler_FieldsSentOnlyWhenSet()
    {
        var handler = new SseHandler("data: [DONE]");
        var client = new OpenAiLlmClient("http://x/v1", handler);

        await foreach (var _ in client.StreamAsync(new LlmRequest
        {
            Messages = [],
            TopP = 0.95,
            TopK = 40,
            PresencePenalty = 0.1,
            Seed = 7,
            ReasoningEffort = "high",
            ChatTemplateKwargs = new Dictionary<string, object>
            {
                ["enable_thinking"] = true,
                ["preserve_thinking"] = false,
            },
        }))
        {
        }

        var body = handler.LastBody!;
        Assert.Contains("\"top_p\":0.95", body);
        Assert.Contains("\"top_k\":40", body);
        Assert.Contains("\"presence_penalty\":0.1", body);
        Assert.Contains("\"seed\":7", body);
        Assert.Contains("\"reasoning_effort\":\"high\"", body);
        Assert.Contains("\"chat_template_kwargs\":{\"enable_thinking\":true,\"preserve_thinking\":false}", body);
    }

    [Fact]
    public async Task Sampler_FallsBackToCardDefaults()
    {
        // Цепочка «агент → профиль → сервер → дефолт»: когда ничего не задано,
        // payload получает дефолты карточки Qwen4 (SamplingDefaults).
        var handler = new SseHandler("data: [DONE]");
        var client = new OpenAiLlmClient("http://x/v1", handler);

        await foreach (var _ in client.StreamAsync(new LlmRequest { Messages = [] }))
        {
        }

        var body = handler.LastBody!;
        Assert.Contains("\"temperature\":1", body);
        Assert.Contains("\"top_p\":0.95", body);
        Assert.Contains("\"top_k\":20", body);
        Assert.Contains("\"min_p\":0", body);
        Assert.Contains("\"presence_penalty\":0", body);
        Assert.Contains("\"repetition_penalty\":1", body);
        Assert.DoesNotContain("seed", body);
        Assert.DoesNotContain("reasoning_effort", body);
        Assert.DoesNotContain("chat_template_kwargs", body);
    }

    [Fact]
    public async Task Model_SentWhenSet()
    {
        // D-10 (волна 4): имя модели из конфига endpoint'а должно попадать
        // в тело запроса — иначе vLLM/OpenRouter/мульти-модельные серверы
        // отвергают запрос или уводят его на дефолтную модель.
        var handler = new SseHandler("data: [DONE]");
        var client = new OpenAiLlmClient("http://x/v1", handler);

        await foreach (var _ in client.StreamAsync(
                new LlmRequest { Messages = [], Model = "qwen-35b" }))
        {
        }

        Assert.Contains("\"model\":\"qwen-35b\"", handler.LastBody!);
    }

    [Fact]
    public async Task Model_EmptyOrNull_OmittedFromPayload()
    {
        var handler = new SseHandler("data: [DONE]");
        var client = new OpenAiLlmClient("http://x/v1", handler);

        await foreach (var _ in client.StreamAsync(new LlmRequest { Messages = [], Model = "" }))
        {
        }

        Assert.DoesNotContain("\"model\"", handler.LastBody!);
    }

    [Fact]
    public async Task Sse_DataWithoutSpace_Parsed()
    {
        // Мелочь (волна 4): строгий SSE допускает "data:{...}" без пробела —
        // такие серверы раньше «обрывались» без finish_reason.
        var sse = string.Join("\n",
            """data:{"choices":[{"delta":{"content":"привет"}}]}""",
            "data:[DONE]");
        var handler = new SseHandler(sse);
        var client = new OpenAiLlmClient("http://x/v1", handler);

        var chunks = new List<LlmChunk>();
        await foreach (var chunk in client.StreamAsync(new LlmRequest { Messages = [] }))
        {
            chunks.Add(chunk);
        }

        Assert.Contains(chunks,
            c => c.Kind == LlmChunkKind.ContentDelta && c.Text == "привет");
    }

    // ── MULTIMODAL (волна 1): content-parts и деградация ──────────────────
    //
    // ВАЖНО: System.Text.Json по умолчанию экранирует не-ASCII (\uXXXX), поэтому
    // подстрочный поиск по русскому тексту в теле запроса ненадёжен. Тело парсим
    // через JsonNode (ContentOf) и проверяем структуру; ASCII-подстроки (типы
    // частей, data URL) ищем напрямую.

    /// <summary>content первого сообщения из тела запроса (строка или массив).</summary>
    private static JsonNode ContentOf(string body)
    {
        var root = JsonNode.Parse(body)!;
        return root["messages"]![0]!["content"]!;
    }

    [Fact]
    public async Task NoAttachments_Content_IsString_NotArray()
    {
        // Обратная совместимость: без вложений content остаётся строкой
        // (байт-в-байт старый формат), а не массивом parts.
        var handler = new SseHandler("data: [DONE]");
        var client = new OpenAiLlmClient("http://x/v1", handler);

        await foreach (var _ in client.StreamAsync(new LlmRequest
        {
            Messages = [new ChatMessage { Role = ChatRole.User, Content = "привет" }],
        }))
        {
        }

        Assert.Equal(JsonValueKind.String, ContentOf(handler.LastBody!).GetValueKind());
        Assert.Equal("привет", ContentOf(handler.LastBody!).GetValue<string>());
    }

    [Fact]
    public async Task Attachments_AllowImages_ImageUrlPartWithDataUrl()
    {
        var handler = new SseHandler("data: [DONE]");
        var client = new OpenAiLlmClient(
            "http://x/v1", handler,
            attachmentResolver: _ => Encoding.UTF8.GetBytes("hello"));

        await foreach (var _ in client.StreamAsync(new LlmRequest
        {
            AllowImages = true,
            Messages =
            [
                new ChatMessage
                {
                    Role = ChatRole.User,
                    Content = "смотри",
                    Attachments =
                    [
                        new ChatAttachment
                        {
                            Path = "agents/a/uploads/x.png", Mime = "image/png", SizeBytes = 5,
                        },
                    ],
                },
            ],
        }))
        {
        }

        var parts = ContentOf(handler.LastBody!).AsArray().OfType<JsonObject>().ToList();
        Assert.Equal("text", parts[0]["type"]?.GetValue<string>());
        Assert.Equal("смотри", parts[0]["text"]?.GetValue<string>());
        Assert.Equal("image_url", parts[1]["type"]?.GetValue<string>());
        Assert.Equal(
            "data:image/png;base64,aGVsbG8=",
            parts[1]["image_url"]?["url"]?.GetValue<string>());
    }

    [Fact]
    public async Task Attachments_NoVision_PlaceholderAndResolverNotCalled()
    {
        // Endpoint без зрения: image-части нет, заглушка текстом, файл НЕ
        // открываем (resolver не дёргаем) — запрос не падает.
        var handler = new SseHandler("data: [DONE]");
        var resolverCalled = false;
        var client = new OpenAiLlmClient(
            "http://x/v1", handler,
            attachmentResolver: _ => { resolverCalled = true; return new byte[] { 1 }; });

        await foreach (var _ in client.StreamAsync(new LlmRequest
        {
            AllowImages = false,
            Messages =
            [
                new ChatMessage
                {
                    Role = ChatRole.User,
                    Content = "x",
                    Attachments =
                    [
                        new ChatAttachment { Path = "p", Mime = "image/png", SizeBytes = 1 },
                    ],
                },
            ],
        }))
        {
        }

        var parts = ContentOf(handler.LastBody!).AsArray().OfType<JsonObject>().ToList();
        Assert.DoesNotContain(parts, p => p["type"]?.GetValue<string>() is "image_url");
        Assert.Contains(parts, p => p["type"]?.GetValue<string>() is "text"
            && p["text"]?.GetValue<string>() is string t
            && t.Contains("изображение недоступно"));
        Assert.False(resolverCalled);
    }

    [Fact]
    public async Task Attachments_NoResolver_Placeholder()
    {
        var handler = new SseHandler("data: [DONE]");
        var client = new OpenAiLlmClient("http://x/v1", handler); // resolver'а нет

        await foreach (var _ in client.StreamAsync(new LlmRequest
        {
            AllowImages = true,
            Messages =
            [
                new ChatMessage
                {
                    Role = ChatRole.User,
                    Content = "x",
                    Attachments =
                    [
                        new ChatAttachment { Path = "p", Mime = "image/png", SizeBytes = 1 },
                    ],
                },
            ],
        }))
        {
        }

        var parts = ContentOf(handler.LastBody!).AsArray().OfType<JsonObject>().ToList();
        Assert.DoesNotContain(parts, p => p["type"]?.GetValue<string>() is "image_url");
        Assert.Contains(parts, p => p["text"]?.GetValue<string>() is string t
            && t.Contains("изображение недоступно"));
    }

    [Fact]
    public async Task Attachments_ResolverReturnsNull_Placeholder()
    {
        var handler = new SseHandler("data: [DONE]");
        var client = new OpenAiLlmClient("http://x/v1", handler, attachmentResolver: _ => null);

        await foreach (var _ in client.StreamAsync(new LlmRequest
        {
            AllowImages = true,
            Messages =
            [
                new ChatMessage
                {
                    Role = ChatRole.User,
                    Content = "x",
                    Attachments =
                    [
                        new ChatAttachment { Path = "p", Mime = "image/png", SizeBytes = 1 },
                    ],
                },
            ],
        }))
        {
        }

        var parts = ContentOf(handler.LastBody!).AsArray().OfType<JsonObject>().ToList();
        Assert.DoesNotContain(parts, p => p["type"]?.GetValue<string>() is "image_url");
        Assert.Contains(parts, p => p["text"]?.GetValue<string>() is string t
            && t.Contains("изображение недоступно"));
    }

    [Fact]
    public async Task Attachments_EmptyContent_OnlyImagePart_NoTextPart()
    {
        var handler = new SseHandler("data: [DONE]");
        var client = new OpenAiLlmClient(
            "http://x/v1", handler,
            attachmentResolver: _ => Encoding.UTF8.GetBytes("hi"));

        await foreach (var _ in client.StreamAsync(new LlmRequest
        {
            AllowImages = true,
            Messages =
            [
                new ChatMessage
                {
                    Role = ChatRole.User,
                    Content = "",
                    Attachments =
                    [
                        new ChatAttachment { Path = "p", Mime = "image/png", SizeBytes = 2 },
                    ],
                },
            ],
        }))
        {
        }

        var parts = ContentOf(handler.LastBody!).AsArray().OfType<JsonObject>().ToList();
        Assert.DoesNotContain(parts, p => p["type"]?.GetValue<string>() == "text");
        Assert.Equal("image_url", parts[0]["type"]?.GetValue<string>());
        Assert.Equal(
            "data:image/png;base64,aGk=",
            parts[0]["image_url"]?["url"]?.GetValue<string>());
    }

    [Fact]
    public async Task ApiKey_Set_AuthorizationBearerHeaderSent()
    {
        // Аудит: эндпоинты с авторизацией (OpenRouter/прокси) требуют Bearer-ключ.
        var handler = new SseHandler("data: [DONE]");
        var client = new OpenAiLlmClient("http://x/v1", handler, apiKey: "tok-123");

        await foreach (var _ in client.StreamAsync(new LlmRequest { Messages = [] }))
        {
        }

        Assert.Equal("Bearer tok-123", handler.LastAuthorization);
    }

    [Fact]
    public async Task ApiKey_Null_NoAuthorizationHeader()
    {
        var handler = new SseHandler("data: [DONE]");
        var client = new OpenAiLlmClient("http://x/v1", handler);

        await foreach (var _ in client.StreamAsync(new LlmRequest { Messages = [] }))
        {
        }

        Assert.Null(handler.LastAuthorization);
    }

    private sealed class SseHandler : HttpMessageHandler
    {
        private readonly string _sse;

        public string? LastBody { get; private set; }

        public string? LastAuthorization { get; private set; }

        public SseHandler(string sse) => _sse = sse;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            LastBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            LastAuthorization = request.Headers.TryGetValues("Authorization", out var values)
                ? string.Join(", ", values)
                : null;

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_sse, Encoding.UTF8, "text/event-stream"),
            };
        }
    }

    // ── /tokenize (ITokenCounter) — точный бюджет компакции ────────────────

    [Fact]
    public async Task CountTokens_ReturnsServerArrayLength()
    {
        var handler = new JsonHandler("""{"tokens":[1,2,3,4,5]}""");
        var client = new OpenAiLlmClient("http://x/v1", handler);

        var count = await client.CountTokensAsync("привет мир");

        Assert.Equal(5, count);
        // /tokenize живёт в КОРНЕ сервера (llama.cpp/vLLM), не под /v1-алиасом:
        // путь «/v1/tokenize» давал бы 404 и молчаливый фолбэк на chars/4.
        Assert.Equal("/tokenize", handler.LastPath);
        // Тело — JSON с полем content (не-ASCII сериализатор экранирует в \uXXXX).
        Assert.Contains("\"content\"", handler.LastBody ?? "");
    }

    [Fact]
    public async Task CountTokens_NotFound_ReturnsNull()
    {
        // Сервер без /tokenize (404) — гвард деградирует до chars/4.
        var handler = new JsonHandler("{}", HttpStatusCode.NotFound);
        var client = new OpenAiLlmClient("http://x/v1", handler);

        Assert.Null(await client.CountTokensAsync("привет"));
    }

    [Fact]
    public async Task CountTokens_UnexpectedFormat_ReturnsNull()
    {
        var handler = new JsonHandler("""{"error":"nope"}""");
        var client = new OpenAiLlmClient("http://x/v1", handler);

        Assert.Null(await client.CountTokensAsync("привет"));
    }

    private sealed class JsonHandler : HttpMessageHandler
    {
        private readonly string _body;
        private readonly HttpStatusCode _status;

        public string? LastBody { get; private set; }

        public string? LastPath { get; private set; }

        public JsonHandler(string body, HttpStatusCode status = HttpStatusCode.OK)
        {
            _body = body;
            _status = status;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            LastBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            LastPath = request.RequestUri?.AbsolutePath;
            return new HttpResponseMessage(_status)
            {
                Content = new StringContent(_body, Encoding.UTF8, "application/json"),
            };
        }
    }
}
