using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Автокаппинг tool-вывода в AgentLoop (DESIGN.md §18, паттерн QP CapToolOutput):
/// крупный вывод → attachment + превью + тег; read_file не каппится; выключенный
/// каппинг не трогает вывод; сбой сохранения не ломает ход.
/// </summary>
public class ToolOutputCapsTests
{
    [Fact]
    public async Task BigOutput_CappedToAttachmentWithPreview()
    {
        var client = new ScriptedLlmClient();
        client.EnqueueToolCall("big", "{}");
        client.EnqueueText("ok");

        var registry = new InMemoryToolRegistry();
        registry.Register(new FixedOutputTool("big", new string('x', 20_000)));

        string? savedContent = null;
        var conversation = new List<ChatMessage>();
        await RunAsync(conversation, client, registry, new ToolContext
        {
            AgentId = AgentId.New(),
            SaveAttachment = content =>
            {
                savedContent = content;
                return @"C:\fake\att_1.txt";
            },
        }, caps: new AutoCapLimits { Enabled = true, ThresholdChars = 8_192, PreviewChars = 2_048 });

        var toolMessage = Assert.Single(conversation, m => m.Role == ChatRole.Tool);
        Assert.Contains("[Вывод обрезан", toolMessage.Content);
        Assert.Contains(@"<attachment path=""C:\fake\att_1.txt"">", toolMessage.Content);
        Assert.True(toolMessage.Content.Length < 8_192);
        Assert.Equal(20_000, savedContent!.Length);
    }

    [Fact]
    public async Task ReadFileOutput_NeverCapped()
    {
        var client = new ScriptedLlmClient();
        client.EnqueueToolCall("read_file", "{}");
        client.EnqueueText("ok");

        var registry = new InMemoryToolRegistry();
        registry.Register(new FixedOutputTool("read_file", new string('x', 20_000)));

        var conversation = new List<ChatMessage>();
        await RunAsync(conversation, client, registry, new ToolContext { AgentId = AgentId.New() },
            caps: new AutoCapLimits { Enabled = true, ThresholdChars = 100, PreviewChars = 50 });

        var toolMessage = Assert.Single(conversation, m => m.Role == ChatRole.Tool);
        Assert.DoesNotContain("[Вывод обрезан", toolMessage.Content);
        Assert.Equal(20_000, toolMessage.Content.Length);
    }

    [Fact]
    public async Task CapsDisabled_OutputUntouched()
    {
        var client = new ScriptedLlmClient();
        client.EnqueueToolCall("big", "{}");
        client.EnqueueText("ok");

        var registry = new InMemoryToolRegistry();
        registry.Register(new FixedOutputTool("big", new string('x', 20_000)));

        var conversation = new List<ChatMessage>();
        await RunAsync(conversation, client, registry, new ToolContext { AgentId = AgentId.New() },
            caps: null);

        var toolMessage = Assert.Single(conversation, m => m.Role == ChatRole.Tool);
        Assert.Equal(20_000, toolMessage.Content.Length);
    }

    [Fact]
    public async Task AttachmentSaveFails_TurnSurvives()
    {
        var client = new ScriptedLlmClient();
        client.EnqueueToolCall("big", "{}");
        client.EnqueueText("ok");

        var registry = new InMemoryToolRegistry();
        registry.Register(new FixedOutputTool("big", new string('x', 20_000)));

        var conversation = new List<ChatMessage>();
        await RunAsync(conversation, client, registry, new ToolContext
        {
            AgentId = AgentId.New(),
            SaveAttachment = _ => throw new IOException("диск кончился"),
        }, caps: new AutoCapLimits { Enabled = true, ThresholdChars = 100, PreviewChars = 50 });

        // Сбой каппинга не ломает ход: вывод остаётся полным.
        var toolMessage = Assert.Single(conversation, m => m.Role == ChatRole.Tool);
        Assert.Equal(20_000, toolMessage.Content.Length);
        Assert.Equal(ChatRole.Assistant, conversation[^1].Role); // ход завершился текстом
    }

    private static async Task RunAsync(
        List<ChatMessage> conversation,
        ScriptedLlmClient client,
        IToolRegistry registry,
        ToolContext context,
        AutoCapLimits? caps)
    {
        var request = new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = client,
            ToolRegistry = registry,
            Tools = registry.Definitions,
            Context = context,
            ToolOutputCaps = caps,
        };

        await foreach (var _ in new AgentLoop().RunAsync(request))
        {
            // события не важны — проверяем разговор
        }
    }

    private sealed class FixedOutputTool : ITool
    {
        private readonly string _output;

        public FixedOutputTool(string name, string output)
        {
            _output = output;
            Definition = new ToolDefinition { Name = name, Description = "тест" };
        }

        public ToolDefinition Definition { get; }

        public Task<string> ExecuteAsync(
            string argumentsJson,
            ToolContext context,
            CancellationToken cancellationToken = default) => Task.FromResult(_output);
    }
}