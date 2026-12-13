using System.Net;
using System.Text;
using System.Text.Json;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Infrastructure.Llm;

namespace Shoggoth.Core.Tests;

public sealed class RequestDiagnosticsTests
{
    private sealed class Transport : HttpMessageHandler
    {
        public int? Cached { get; set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Body = await request.Content!.ReadAsStringAsync(token);
            var usage = new { prompt_tokens = 20, completion_tokens = 1, prompt_tokens_details = new { cached_tokens = Cached } };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + JsonSerializer.Serialize(new { choices = Array.Empty<string>(), usage })
                    + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        }
    }

    [Fact]
    public async Task CompareActualWire_SeparatesServerToolsSystemHistoryAndImageWithoutRetainingText()
    {
        var handler = new Transport();
        byte[] image = [1, 2];
        using var client = new OpenAiLlmClient("http://fixture/v1", handler, attachmentResolver: _ => image);
        var diagnostics = new RequestDiagnostics();
        var system = new ChatMessage { Role = ChatRole.System, Content = "sensitive one" };
        var user = new ChatMessage { Role = ChatRole.User, Content = "test" };
        var a = new ToolDefinition { Name = "first", Description = "tool" };
        var b = a with { Name = "other" };
        var request = new LlmRequest
        {
            Diagnostics = diagnostics, ServerId = "local", Messages = [system, user], Tools = [a, b], AllowImages = true
        };
        async Task Send()
        {
            await foreach (var _ in client.StreamAsync(request)) { }
        }
        await Send();
        Assert.Null(diagnostics.Last);
        diagnostics.Enabled = true;
        await Send();
        Assert.Null(diagnostics.Last!.CachedTokens);
        var bytes = handler.Body!.Length;
        handler.Cached = 0;
        request = request with { Tools = [b, a] };
        await Send();
        Assert.Equal(bytes, handler.Body!.Length);
        Assert.Contains("Инструмент 1", diagnostics.Last!.Difference);
        Assert.Equal(0, diagnostics.Last.CachedTokens);
        system.Content = "sensitive two";
        await Send();
        Assert.Contains("Системное", diagnostics.Last!.Difference);
        request = request with { ServerId = "remote", Messages = [system, user, new ChatMessage { Content = "more" }] };
        handler.Cached = 10;
        await Send();
        Assert.True(diagnostics.Last!.ServerChanged);
        Assert.Contains("Добавлено сообщение 3", diagnostics.Last.Difference);
        Assert.Equal(10, diagnostics.Last.CachedTokens);
        user.Attachments = [new ChatAttachment { Path = "secret.png", Mime = "image/png" }];
        await Send();
        image = [1, 3];
        await Send();
        Assert.Contains("Вложение", diagnostics.Last!.Difference);
        Assert.DoesNotContain("sensitive", JsonSerializer.Serialize(diagnostics));
        Assert.DoesNotContain("secret.png", JsonSerializer.Serialize(diagnostics));
        diagnostics.Enabled = false;
        Assert.Null(diagnostics.Last);
    }
}
