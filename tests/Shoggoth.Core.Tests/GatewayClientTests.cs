using System.Net;
using System.Text.Json;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Security;
using Shoggoth.Infrastructure.Llm;

namespace Shoggoth.Core.Tests;

// Зависит от глобального реестра SecretRedactor — в одной коллекции с
// SecretRedactorTests, чтобы тот не стирал зарегистрированные секреты
// параллельно (иначе проверка редации падает флаки-гонкой).
[Collection("SecretRedactor")]
public sealed class GatewayClientTests
{
    private const string Url = "https://gateway.invalid/gpu/v1";

    private sealed class Capture : HttpMessageHandler
    {
        public string Body = "";
        public string? Authorization;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Authorization = req.Headers.Authorization?.ToString();
            Body = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("data: [DONE]\n\n") };
        }
    }

    [Fact]
    public async Task OnlyGatewayRedactsBeforeSendingAndSkipsRemoteTokenCounting()
    {
        var capture = new Capture();
        const string known = "test-registered-secret-v4";
        SecretRedactor.Register(known);
        var text = "keep me " + known + " password=sensitive123 Bearer private-token12345";
        var request = new LlmRequest
        {
            Model = "test",
            Messages = [new ChatMessage { Role = ChatRole.User, Content = text }],
            Tools = [new ToolDefinition { Name = "check", Description = known, ParametersJsonSchema = """{"type":"object"}""" }]
        };
        using var gateway = new OpenAiLlmClient(Url, handler: capture, gateway: true);
        Assert.Null(await gateway.CountTokensAsync(text));
        Assert.Empty(capture.Body);
        await foreach (var _ in gateway.StreamAsync(request)) { }
        Assert.Contains("keep me", capture.Body);
        Assert.DoesNotContain(known, capture.Body);
        Assert.DoesNotContain("private-token12345", capture.Body);
        Assert.DoesNotContain("sensitive123", capture.Body);
        using var direct = new OpenAiLlmClient(Url, handler: capture);
        await foreach (var _ in direct.StreamAsync(request)) { }
        Assert.Contains(text, capture.Body);
    }

    [Fact]
    public async Task RedactionPreservesAuthenticationAndOriginalToolSchema()
    {
        var capture = new Capture();
        const string key = "test-gateway-authentication";
        SecretRedactor.Register(key);
        var request = new LlmRequest
        {
            Model = "test",
            Messages = [new ChatMessage
            {
                Role = ChatRole.Assistant,
                Content = "check",
                ToolCalls = [new ToolCall
                {
                    Id = "call_1",
                    Name = "check",
                    ArgumentsJson = """{"password":"argument-secret"}"""
                }]
            }],
            Tools = [new ToolDefinition
            {
                Name = "check",
                Description = "Check configuration",
                ParametersJsonSchema = """{"type":"object","properties":{"name":{"type":"string","description":"password=schema-secret"}}}"""
            }],
            ChatTemplateKwargs = new Dictionary<string, object> { ["hint"] = key, ["enable_thinking"] = true }
        };

        using var gateway = new OpenAiLlmClient(Url, handler: capture, apiKey: key, gateway: true);
        await foreach (var _ in gateway.StreamAsync(request)) { }
        Assert.Equal("Bearer " + key, capture.Authorization);
        Assert.DoesNotContain(key, capture.Body);
        Assert.DoesNotContain("argument-secret", capture.Body);
        Assert.DoesNotContain("schema-secret", capture.Body);
        using var json = JsonDocument.Parse(capture.Body);
        var kwargs = json.RootElement.GetProperty("chat_template_kwargs");
        Assert.Equal(SecretRedactor.Placeholder, kwargs.GetProperty("hint").GetString());
        Assert.True(kwargs.GetProperty("enable_thinking").GetBoolean());
        var call = json.RootElement.GetProperty("messages")[0].GetProperty("tool_calls")[0];
        using var args = JsonDocument.Parse(call.GetProperty("function").GetProperty("arguments").GetString()!);
        Assert.Equal(SecretRedactor.Placeholder, args.RootElement.GetProperty("password").GetString());

        using var direct = new OpenAiLlmClient(Url, handler: capture);
        await foreach (var _ in direct.StreamAsync(request)) { }
        Assert.Contains("argument-secret", capture.Body);
        Assert.Contains("schema-secret", capture.Body);
        Assert.Contains(key, capture.Body);
    }
}
