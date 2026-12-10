using Shoggoth.Core.Llm;
using Shoggoth.Core.Testing;
using Xunit;

namespace Shoggoth.Core.Tests;

public class ScriptedLlmClientTests
{
    [Fact]
    public async Task StreamAsync_TextResponse_ChunksThenFinal()
    {
        var client = new ScriptedLlmClient();
        client.EnqueueText("Hello, ", "world!");

        var chunks = await CollectAsync(client);

        Assert.Equal(3, chunks.Count);
        Assert.Equal(LlmChunkKind.ContentDelta, chunks[0].Kind);
        Assert.Equal("Hello, ", chunks[0].Text);
        Assert.Equal(LlmChunkKind.ContentDelta, chunks[1].Kind);
        Assert.Equal("world!", chunks[1].Text);
        Assert.Equal(LlmChunkKind.Final, chunks[2].Kind);
        Assert.Equal("stop", chunks[2].FinishReason);
    }

    [Fact]
    public async Task StreamAsync_ToolCallResponse_StartArgumentsFinal()
    {
        var client = new ScriptedLlmClient();
        client.EnqueueToolCall("read_file", "{\"path\":\"a.txt\"}");

        var chunks = await CollectAsync(client);

        Assert.Equal(LlmChunkKind.ToolCallStart, chunks[0].Kind);
        Assert.Equal("read_file", chunks[0].ToolCallName);
        Assert.NotNull(chunks[0].ToolCallId);

        var arguments = string.Concat(chunks
            .Where(c => c.Kind == LlmChunkKind.ToolCallArguments)
            .Select(c => c.ArgumentsDelta));
        Assert.Equal("{\"path\":\"a.txt\"}", arguments);

        Assert.Equal(LlmChunkKind.Final, chunks[^1].Kind);
        Assert.Equal("tool_calls", chunks[^1].FinishReason);
    }

    [Fact]
    public async Task StreamAsync_EmptyQueue_Throws()
    {
        var client = new ScriptedLlmClient();

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in client.StreamAsync(new LlmRequest { Messages = [] }))
            {
            }
        });
    }

    [Fact]
    public async Task StreamAsync_RecordsRequests()
    {
        var client = new ScriptedLlmClient();
        client.EnqueueText("ok");
        var request = new LlmRequest { Messages = [], Temperature = 0.7 };

        await foreach (var _ in client.StreamAsync(request))
        {
        }

        Assert.Single(client.Requests);
        Assert.Same(request, client.Requests[0]);
    }

    [Fact]
    public async Task StreamAsync_QueuesAreConsumedInOrder()
    {
        var client = new ScriptedLlmClient();
        client.EnqueueText("first");
        client.EnqueueText("second");

        var first = await CollectAsync(client);
        var second = await CollectAsync(client);

        Assert.Equal("first", first[0].Text);
        Assert.Equal("second", second[0].Text);
    }

    private static async Task<List<LlmChunk>> CollectAsync(ILlmClient client)
    {
        var result = new List<LlmChunk>();
        await foreach (var chunk in client.StreamAsync(new LlmRequest { Messages = [] }))
        {
            result.Add(chunk);
        }

        return result;
    }
}