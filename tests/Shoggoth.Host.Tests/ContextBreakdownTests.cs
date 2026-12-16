using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Infrastructure.Llm;

namespace Shoggoth.Host.Tests;

public class ContextBreakdownTests
{
    [Fact]
    public void AutoUsesOnlyAnUnambiguousLeaseAndLabelsActualModelSeparately()
    {
        Assert.Equal("busy", ContextBreakdown.ActiveRoute(null, ["busy"]));
        Assert.Null(ContextBreakdown.ActiveRoute(null, ["a", "b"]));
        Assert.Equal("pin", ContextBreakdown.ActiveRoute("pin", ["busy"]));
        var old = new ChatMessage { Role = ChatRole.Assistant, Model = "before" };
        Assert.Equal("before", ContextBreakdown.Read([old], [], null, 0, false, 1).LastModel);
    }

    [Fact]
    public void LatestResponseDoesNotInheritOlderUsageOrWindow()
    {
        ChatMessage[] history = [
            new() { Role = ChatRole.Assistant, Usage = new(99, 2), ServerId = "old" },
            new() { Role = ChatRole.Assistant, ServerId = "new", Content = "тест" }
        ];
        var report = ContextBreakdown.Read(history, [], null, 0, null, 100);
        Assert.Null(report.Latest);
        Assert.Equal("new", report.LastServer);
        Assert.Null(report.Window);
        Assert.Equal(4, report.AssistantChars);
        Assert.Null(new LlmUsage(0, 0).ReportedPrompt);
    }

    [Fact]
    public void TextToolAndImageEstimatesAreSeparate()
    {
        ChatMessage[] history = [
            new() { Role = ChatRole.User, Content = "привет", Attachments = [new() { Path = "image", Mime = "image/png" }] },
            new() { Role = ChatRole.Assistant, Reasoning = "private", PromptSnapshot = "private", ToolCalls = [new() { Id = "x", Name = "go" }] },
            new() { Role = ChatRole.Tool, Content = "данные" }
        ];
        ToolDefinition[] tools = [new() { Name = "read", Description = "прочитать" }];
        var report = ContextBreakdown.Read(history, tools, "abcd", 8192, false, 100);
        Assert.Equal((6, 4, 6, 4), (report.UserChars, report.CallChars, report.ResultChars, report.ExtraChars));
        Assert.Equal(1, report.Images);
        Assert.Null(report.ImageTokens);
        Assert.Equal(5, report.TextTokens);
        Assert.Equal(OpenAiLlmClient.ToolArrayBytes(tools), report.SchemaBytes);
        var small = ContextBreakdown.Read(history, [], null, 4096, true, 100);
        Assert.Equal(100L, small.ImageTokens);
        Assert.Equal(4096, small.Window);
        Assert.Equal(0, small.SchemaBytes);
    }

    private sealed class Frame(string usage) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("data: {\"choices\":[],\"usage\":" + usage + "}\n\ndata: [DONE]\n\n")
            });
    }

    [Theory]
    [InlineData("{\"prompt_tokens\":0}", 0, null)]
    [InlineData("{\"completion_tokens\":7}", null, 7)]
    [InlineData("{\"prompt_tokens\":-1,\"completion_tokens\":\"bad\"}", null, null)]
    public async Task ServerZeroAndMissingFieldsStayDistinct(string json, int? input, int? output)
    {
        using var client = new OpenAiLlmClient("http://gateway.invalid/v1", new Frame(json));
        LlmUsage? usage = null;
        await foreach (var chunk in client.StreamAsync(new LlmRequest { Messages = [] }))
            usage ??= chunk.Usage;
        Assert.NotNull(usage);
        Assert.Equal(input, usage.ReportedPrompt);
        Assert.Equal(output, usage.ReportedCompletion);
    }
}
