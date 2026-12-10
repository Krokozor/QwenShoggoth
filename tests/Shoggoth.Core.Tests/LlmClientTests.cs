using System.Net;
using System.Text;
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
    public async Task Sampler_Defaults_OmittedFromPayload()
    {
        var handler = new SseHandler("data: [DONE]");
        var client = new OpenAiLlmClient("http://x/v1", handler);

        await foreach (var _ in client.StreamAsync(new LlmRequest { Messages = [] }))
        {
        }

        var body = handler.LastBody!;
        Assert.DoesNotContain("top_p", body);
        Assert.DoesNotContain("top_k", body);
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

    private sealed class SseHandler : HttpMessageHandler
    {
        private readonly string _sse;

        public string? LastBody { get; private set; }

        public SseHandler(string sse) => _sse = sse;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            LastBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_sse, Encoding.UTF8, "text/event-stream"),
            };
        }
    }
}